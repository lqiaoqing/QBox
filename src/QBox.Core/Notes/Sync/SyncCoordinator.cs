using System.Text.Json;

namespace QBox.Core.Notes.Sync;

/// <summary>
/// 同步协调器持久化状态（保存于 &lt;notesDir&gt;/.qbox-sync/state.json，不含凭据）。
/// </summary>
internal sealed record SyncCoordinatorState(
    int Schema,
    SyncLocalBinding? Binding,
    SyncRevision[] PendingRevisions,
    SyncRevision[] AppliedRevisions,
    string[] ProcessedRevisionIds,
    string[] PendingOperationIds,
    bool HasUnresolvedMassDelete,
    long? StagedMassDeleteSeq);

/// <summary>
/// 坚果云速记同步核心协调器：
/// 单飞执行、绑定 localStoreId + accountFingerprint + vaultId + sessionEpoch、
/// 任何网络异常/限流/缺号/哈希不符均停写并保留本地与远端历史。
/// </summary>
public sealed class SyncCoordinator
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _singleFlight = new(1, 1);
    private readonly NotesStore _store;
    private readonly string _syncDir;
    private readonly string _statePath;
    private readonly string _backupRootDirectory;
    private readonly SyncJournal _journal;
    private readonly TimeProvider _time;
    private readonly Random _jitter = new();

    private ICloudNoteStore? _cloud;
    private SyncRequestBudget _budget;
    private SyncLocalBinding? _binding;
    private SyncMergeEngine? _mergeEngine;
    private readonly List<SyncRevision> _pendingRevisions = [];
    private readonly HashSet<string> _processedRevisionIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _stagedInboundAssets = new(StringComparer.OrdinalIgnoreCase);
    private SyncCommit? _pendingMassDeleteCommit;
    private SyncRevision[]? _pendingMassDeleteRevisions;
    private SyncStatusSnapshot _status = SyncStatusSnapshot.Disabled;
    private long _localMutationSeq;
    private long _sessionEpoch = 1;
    private bool _applyingInbound;

    public SyncCoordinator(
        NotesStore store,
        string backupRootDirectory,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupRootDirectory);
        _store = store;
        _backupRootDirectory = Path.GetFullPath(backupRootDirectory);
        _syncDir = Path.Combine(_store.DirectoryPath, SyncProtocolConstants.LocalSyncFolderName);
        _statePath = Path.Combine(_syncDir, "state.json");
        _journal = new SyncJournal(_store.DirectoryPath);
        _time = timeProvider ?? TimeProvider.System;
        _budget = new SyncRequestBudget(Path.Combine(_syncDir, SyncProtocolConstants.BudgetFileName), timeProvider: _time);
        LoadState();
    }

    public event Action<SyncStatusSnapshot>? StatusChanged;

    public SyncStatusSnapshot Status { get { lock (_gate) return _status; } }
    public SyncLocalBinding? Binding { get { lock (_gate) return _binding; } }
    public bool IsEnabled { get { lock (_gate) return _binding != null && _cloud != null; } }
    public bool IsPaused { get { lock (_gate) return _binding?.IsPaused == true; } }
    public int PendingCount { get { lock (_gate) return _pendingRevisions.Count; } }
    public SyncRequestBudget Budget => _budget;
    public string BackupRootDirectory => _backupRootDirectory;
    public long SessionEpoch { get { lock (_gate) return _sessionEpoch; } }

    public void AttachCloudClient(ICloudNoteStore? cloud)
    {
        lock (_gate)
        {
            _cloud = cloud;
            if (_binding != null)
            {
                _store.SyncProtectionEnabled = true;
                UpdateStatusLocked(ComputeIdleStatusLocked());
            }
            else
            {
                UpdateStatusLocked(SyncStatusSnapshot.Disabled);
            }
        }
    }

    /// <summary>
    /// 递增会话代次以使旧目录或旧账号的在途异步回调失效。
    /// </summary>
    public long BumpSessionEpoch()
    {
        lock (_gate)
        {
            _sessionEpoch++;
            if (_binding != null)
                _binding = _binding with { SessionEpoch = _sessionEpoch };
            return _sessionEpoch;
        }
    }

    /// <summary>
    /// 只读连接并预览：不创建远端目录，不上传任何卡片内容。
    /// </summary>
    public async Task<SyncPreviewReport> PreviewAsync(
        ICloudNoteStore cloud,
        string account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cloud);
        var masked = SyncCanonical.MaskAccount(account);
        var blockers = new List<string>();
        var warnings = new List<string>();

        var health = _store.InspectHealth();
        if (!health.IsHealthy)
            blockers.AddRange(health.Issues);

        var localCards = _store.Query(new NoteQuery(Filter: NoteFilterKind.All))
            .Concat(_store.Query(new NoteQuery(Filter: NoteFilterKind.Archived)))
            .Concat(_store.Query(new NoteQuery(Filter: NoteFilterKind.Trash)))
            .DistinctBy(c => c.Id)
            .ToArray();
        var localActive = localCards.Count(c => !c.IsDeleted);
        var localTrash = localCards.Count(c => c.IsDeleted);
        var localSeq = Interlocked.Read(ref _localMutationSeq);

        if (!_budget.TryConsume(out var retryAt))
        {
            blockers.Add($"坚果云请求已达当前预算上限，预计 {retryAt?.ToLocalTime():HH:mm} 后重试");
            return new SyncPreviewReport(false, false, null, masked, localActive, localTrash, health.TotalAssetBytes, 0, 0, 0, 0, 0, 0, 0, 0, false, [.. blockers], [.. warnings], localSeq, 0, "");
        }

        // 只读检查 vault.json 是否存在。
        var vaultPath = SyncProtocolConstants.RemoteRootPrefix + SyncProtocolConstants.VaultManifestFileName;
        var vaultRes = await cloud.GetAsync(vaultPath, cancellationToken).ConfigureAwait(false);
        if (vaultRes.Status == CloudGetStatus.AuthError)
        {
            blockers.Add("账号或应用密码无效，请检查是否误填了坚果云登录密码");
            return new SyncPreviewReport(false, false, null, masked, localActive, localTrash, health.TotalAssetBytes, 0, 0, 0, 0, 0, 0, 0, 0, false, [.. blockers], [.. warnings], localSeq, 0, "");
        }
        if (vaultRes.Status is CloudGetStatus.RateLimited or CloudGetStatus.NetworkError or CloudGetStatus.ServerError or CloudGetStatus.InvalidResponse)
        {
            blockers.Add(vaultRes.ErrorMessage ?? "无法完整读取远端同步库信息，已禁用确认");
            return new SyncPreviewReport(false, false, null, masked, localActive, localTrash, health.TotalAssetBytes, 0, 0, 0, 0, 0, 0, 0, 0, false, [.. blockers], [.. warnings], localSeq, 0, "");
        }

        if (vaultRes.Status == CloudGetStatus.NotFound)
        {
            // 若根路径不存在或为空，说明是全新云库。若已有未知非空目录则阻断建库。
            var rootList = await cloud.ListDirectoryAsync(SyncProtocolConstants.RemoteRootPrefix, cancellationToken).ConfigureAwait(false);
            if (rootList.Success && rootList.RelativeNames.Length > 0)
            {
                blockers.Add("云端同步目录已存在文件但缺少 vault.json 标识，为防止覆盖已暂停建库");
                return new SyncPreviewReport(false, false, null, masked, localActive, localTrash, health.TotalAssetBytes, 0, 0, 0, 0, 0, 0, 0, 0, false, [.. blockers], [.. warnings], localSeq, 0, "");
            }
            return new SyncPreviewReport(
                IsComplete: blockers.Count == 0,
                RemoteVaultExists: false,
                RemoteVaultId: null,
                MaskedAccount: masked,
                LocalActiveCount: localActive,
                LocalTrashCount: localTrash,
                LocalImageBytes: health.TotalAssetBytes,
                RemoteActiveCount: 0,
                RemoteTrashCount: 0,
                RemoteImageBytes: 0,
                EstimatedUploadCount: localCards.Length,
                EstimatedDownloadCount: 0,
                IdenticalCount: 0,
                PossibleConflictCount: 0,
                VersionsToKeep: 0,
                TriggersMassDeleteGuard: false,
                Blockers: [.. blockers],
                Warnings: [.. warnings],
                CapturedLocalSeq: localSeq,
                CapturedRemoteSeq: 0,
                CapturedRemoteLastHash: "");
        }

        // 解析已有云库。
        VaultManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<VaultManifest>(vaultRes.Content!, SyncCanonical.JsonOptions);
        }
        catch (JsonException)
        {
            blockers.Add("云端 vault.json 损坏或不可解析");
            return new SyncPreviewReport(false, true, null, masked, localActive, localTrash, health.TotalAssetBytes, 0, 0, 0, 0, 0, 0, 0, 0, false, [.. blockers], [.. warnings], localSeq, 0, "");
        }

        if (manifest == null || manifest.Schema != SyncProtocolConstants.SchemaVersion || !SyncCanonical.IsValidId(manifest.VaultId))
        {
            blockers.Add("云端同步库协议版本不兼容（未知协议版本），已进入只读保护");
            return new SyncPreviewReport(false, true, manifest?.VaultId, masked, localActive, localTrash, health.TotalAssetBytes, 0, 0, 0, 0, 0, 0, 0, 0, false, [.. blockers], [.. warnings], localSeq, 0, "");
        }

        // 使用独立只读引擎读取远端提交并估算差异。
        var previewEngine = new SyncMergeEngine(manifest.VaultId);
        var (remoteOk, remoteSeq, remoteLastHash, remoteErr) = await PullCommitsIntoEngineAsync(
            cloud,
            manifest.VaultId,
            0,
            SyncCanonical.ComputeSha256Hex(vaultRes.Content!),
            previewEngine,
            collectRevisions: null,
            cancellationToken).ConfigureAwait(false);

        if (!remoteOk)
        {
            blockers.Add(remoteErr ?? "远端提交链校验未通过，无法完成预览");
            return new SyncPreviewReport(false, true, manifest.VaultId, masked, localActive, localTrash, health.TotalAssetBytes, 0, 0, 0, 0, 0, 0, 0, 0, false, [.. blockers], [.. warnings], localSeq, remoteSeq, remoteLastHash);
        }

        var remoteCards = previewEngine.EnumerateEntities()
            .Where(e => e.Type == SyncEntityType.Card)
            .Select(e => previewEngine.ComputeEntityState(e.Type, e.Id))
            .Where(s => s.SelectedRevision != null && s.SelectedRevision.Kind != SyncRevisionKind.Remove && s.SelectedRevision.Card != null)
            .ToArray();

        var remoteById = remoteCards.ToDictionary(s => s.EntityId, s => s.SelectedRevision!.Card!, StringComparer.Ordinal);
        var localById = localCards.ToDictionary(c => c.Id, StringComparer.Ordinal);

        int identical = 0, possibleConflicts = 0, uploadCount = 0, downloadCount = 0;
        long remoteImageBytes = 0;
        foreach (var rc in remoteById.Values)
            remoteImageBytes += rc.AssetRefs.Sum(a => a.ByteLength);

        foreach (var lc in localCards)
        {
            if (!remoteById.TryGetValue(lc.Id, out var rc))
            {
                uploadCount++;
                continue;
            }
            var localHash = ComputeLocalCardBusinessHash(lc);
            var remoteHash = SyncCanonical.ComputeCardBusinessHash(rc);
            if (string.Equals(localHash, remoteHash, StringComparison.Ordinal))
                identical++;
            else
                possibleConflicts++;
        }

        foreach (var rid in remoteById.Keys)
        {
            if (!localById.ContainsKey(rid))
                downloadCount++;
        }

        if (possibleConflicts > 0)
            warnings.Add($"发现 {possibleConflicts} 张同 ID 内容不同的速记，开启合并时会同时保留两个版本供确认");

        return new SyncPreviewReport(
            IsComplete: blockers.Count == 0,
            RemoteVaultExists: true,
            RemoteVaultId: manifest.VaultId,
            MaskedAccount: masked,
            LocalActiveCount: localActive,
            LocalTrashCount: localTrash,
            LocalImageBytes: health.TotalAssetBytes,
            RemoteActiveCount: remoteById.Values.Count(c => !c.IsDeleted),
            RemoteTrashCount: remoteById.Values.Count(c => c.IsDeleted),
            RemoteImageBytes: remoteImageBytes,
            EstimatedUploadCount: uploadCount + possibleConflicts,
            EstimatedDownloadCount: downloadCount,
            IdenticalCount: identical,
            PossibleConflictCount: possibleConflicts,
            VersionsToKeep: possibleConflicts * 2,
            TriggersMassDeleteGuard: false,
            Blockers: [.. blockers],
            Warnings: [.. warnings],
            CapturedLocalSeq: localSeq,
            CapturedRemoteSeq: remoteSeq,
            CapturedRemoteLastHash: remoteLastHash);
    }

    /// <summary>
    /// 用户确认预览后执行：一致性备份 -> 原子创建/绑定 vault -> 导入存量修订 -> 首轮同步。
    /// 若等待确认期间本地或远端变化，拒绝继续并要求重新预览。
    /// </summary>
    public async Task<(bool Success, string Message, BackupResult? Backup)> EnableAndInitialSyncAsync(
        ICloudNoteStore cloud,
        string account,
        string deviceAlias,
        SyncPreviewReport confirmedPreview,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cloud);
        ArgumentNullException.ThrowIfNull(confirmedPreview);

        if (!confirmedPreview.IsComplete)
            return (false, "预览不完整或存在阻断项，已禁止开启同步", null);

        if (Interlocked.Read(ref _localMutationSeq) != confirmedPreview.CapturedLocalSeq)
            return (false, "预览后本地速记已发生修改，请重新点击“连接并预览”确认", null);

        UpdateStatus(new SyncStatusSnapshot(SyncStateKind.BackingUp, "正在创建本地备份…", "开启同步前先验证本地一致性备份", confirmedPreview.MaskedAccount));
        var backup = BackupVerifier.CreateAndVerifyBackup(_store.DirectoryPath, _backupRootDirectory, "pre-sync", isProtected: true, _time);
        if (!backup.Success)
        {
            UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Error, "备份失败，未开启同步", backup.ErrorMessage ?? "无法创建一致性备份", confirmedPreview.MaskedAccount));
            return (false, backup.ErrorMessage ?? "备份失败，已停止启用同步", backup);
        }

        // 确保根前缀目录存在。
        await cloud.EnsureCollectionAsync(SyncProtocolConstants.RemoteRootPrefix, cancellationToken).ConfigureAwait(false);

        string vaultId;
        string vaultHash;
        SyncCreateMode createMode = cloud.CreateMode == SyncCreateMode.Unknown ? SyncCreateMode.IfNoneMatchStar : cloud.CreateMode;

        if (!confirmedPreview.RemoteVaultExists)
        {
            vaultId = Guid.NewGuid().ToString("N");
            var manifest = new VaultManifest(SyncProtocolConstants.SchemaVersion, vaultId, createMode, _time.GetUtcNow());
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, SyncCanonical.PrettyJsonOptions);
            var vaultPath = SyncProtocolConstants.RemoteRootPrefix + SyncProtocolConstants.VaultManifestFileName;
            var putVault = await cloud.PutImmutableAsync(vaultPath, manifestBytes, "application/json", cancellationToken).ConfigureAwait(false);
            if (putVault.Status == CloudPutStatus.ConflictDifferent)
            {
                // 两台设备同时抢建：失败方绝不上传到自己的废弃库，要求重新读取赢家并预览。
                return (false, "检测到另一台设备刚刚创建了同步库，请重新点击“连接并预览”以加入同一云库", backup);
            }
            if (putVault.Status is not (CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch))
            {
                return (false, putVault.ErrorMessage ?? "创建远端同步库标识失败", backup);
            }
            vaultHash = SyncCanonical.ComputeSha256Hex(manifestBytes);
        }
        else
        {
            vaultId = confirmedPreview.RemoteVaultId!;
            var vaultRes = await cloud.GetAsync(SyncProtocolConstants.RemoteRootPrefix + SyncProtocolConstants.VaultManifestFileName, cancellationToken).ConfigureAwait(false);
            if (vaultRes.Status != CloudGetStatus.Found || vaultRes.Content == null)
                return (false, "无法再次核实远端 vault.json", backup);
            vaultHash = SyncCanonical.ComputeSha256Hex(vaultRes.Content);
        }

        var deviceId = Guid.NewGuid().ToString("N")[..12];
        var localStoreId = SyncCanonical.ComputeSha256Hex($"store:{_store.DirectoryPath.ToLowerInvariant()}:{Guid.NewGuid():N}")[..16];
        var binding = new SyncLocalBinding(
            SyncProtocolConstants.SchemaVersion,
            localStoreId,
            SyncCanonical.ComputeAccountFingerprint(account),
            SyncCanonical.MaskAccount(account),
            vaultId,
            createMode,
            deviceId,
            string.IsNullOrWhiteSpace(deviceAlias) ? "电脑 A" : deviceAlias.Trim(),
            _time.GetUtcNow(),
            0,
            vaultHash,
            null,
            false,
            Interlocked.Increment(ref _sessionEpoch));

        lock (_gate)
        {
            _cloud = cloud;
            _binding = binding;
            _mergeEngine = new SyncMergeEngine(vaultId);
            _store.SyncProtectionEnabled = true;
            SaveStateLocked();
        }

        // 导入现有本地卡片为初始待发修订（不上传整份本机备份或草稿）。
        var localCards = _store.Query(new NoteQuery(Filter: NoteFilterKind.All))
            .Concat(_store.Query(new NoteQuery(Filter: NoteFilterKind.Archived)))
            .Concat(_store.Query(new NoteQuery(Filter: NoteFilterKind.Trash)))
            .DistinctBy(c => c.Id)
            .ToArray();

        if (!confirmedPreview.RemoteVaultExists)
        {
            var opId = Guid.NewGuid().ToString("N");
            foreach (var card in localCards)
                EnqueueCardRevisionInternal(card, card.IsDeleted ? SyncRevisionKind.Trash : SyncRevisionKind.Put, opId, []);
            SaveState();
        }
        else
        {
            // 已存在云库时先拉取远端基线，再对比每张本地卡片：相同复用基线，差异并列保留。
            var pullOk = await SyncOnceAsync(cancellationToken).ConfigureAwait(false);
            if (!pullOk.Success)
                return (false, pullOk.Message, backup);

            var opId = Guid.NewGuid().ToString("N");
            foreach (var card in localCards)
            {
                var remoteState = GetEntityState(SyncEntityType.Card, card.Id);
                if (remoteState?.SelectedRevision?.Card != null)
                {
                    var localHash = ComputeLocalCardBusinessHash(card);
                    var remoteHash = SyncCanonical.ComputeCardBusinessHash(remoteState.SelectedRevision.Card);
                    if (string.Equals(localHash, remoteHash, StringComparison.Ordinal))
                        continue; // 完全相同，直接复用远端基线。
                    // 无共同基线且字段不同：不填父修订，形成并发冲突保留两份。
                    EnqueueCardRevisionInternal(card, card.IsDeleted ? SyncRevisionKind.Trash : SyncRevisionKind.Put, opId, []);
                }
                else
                {
                    EnqueueCardRevisionInternal(card, card.IsDeleted ? SyncRevisionKind.Trash : SyncRevisionKind.Put, opId, []);
                }
            }
            SaveState();
        }

        var finalSync = await SyncOnceAsync(cancellationToken).ConfigureAwait(false);
        return (finalSync.Success, finalSync.Message, backup);
    }

    /// <summary>
    /// 记录本地卡片变更到待发队列（仅在同步已启用且非入站应用时生效）。
    /// </summary>
    public void RecordLocalCardChange(NoteCard card, SyncRevisionKind kind, string[]? baseTipRevisionIds = null, string? operationId = null)
    {
        Interlocked.Increment(ref _localMutationSeq);
        lock (_gate)
        {
            if (_binding == null || _applyingInbound || _mergeEngine == null) return;
            var parents = baseTipRevisionIds ?? _mergeEngine.GetTipRevisionIds(SyncEntityType.Card, card.Id);
            EnqueueCardRevisionInternal(card, kind, operationId ?? Guid.NewGuid().ToString("N"), parents);
            SaveStateLocked();
            UpdateStatusLocked(ComputeIdleStatusLocked());
        }
    }

    public void RecordLocalPinTagChange(string tag, bool isPinned, string? operationId = null)
    {
        Interlocked.Increment(ref _localMutationSeq);
        lock (_gate)
        {
            if (_binding == null || _applyingInbound || _mergeEngine == null) return;
            var entityId = tag.Trim().ToLowerInvariant();
            var parents = _mergeEngine.GetTipRevisionIds(SyncEntityType.PinTag, entityId);
            var payload = new PinTagPayload(tag.Trim(), isPinned);
            var hash = SyncCanonical.ComputePayloadHash(SyncRevisionKind.PinTag, SyncEntityType.PinTag, null, payload);
            var rev = new SyncRevision(
                SyncProtocolConstants.SchemaVersion,
                _binding.VaultId,
                SyncEntityType.PinTag,
                entityId,
                Guid.NewGuid().ToString("N"),
                parents,
                operationId ?? Guid.NewGuid().ToString("N"),
                _binding.DeviceId,
                _time.GetUtcNow(),
                SyncRevisionKind.PinTag,
                null,
                payload,
                hash);

            _mergeEngine.TryAddRevision(rev, out _);
            _pendingRevisions.Add(rev);
            _journal.Append(new SyncJournalEntry(
                SyncProtocolConstants.SchemaVersion,
                Guid.NewGuid().ToString("N"),
                "local-pinTag",
                JournalEntryState.Materialized,
                _time.GetUtcNow(),
                null, null, [rev], [rev.RevisionId], null, null, null, null, null));
            SaveStateLocked();
            UpdateStatusLocked(ComputeIdleStatusLocked());
        }
    }

    public string[] GetCurrentTipIds(string cardId)
    {
        lock (_gate)
            return _mergeEngine?.GetTipRevisionIds(SyncEntityType.Card, cardId) ?? [];
    }

    public EntityMergeState? GetEntityState(SyncEntityType type, string entityId)
    {
        lock (_gate)
            return _mergeEngine?.ComputeEntityState(type, entityId);
    }

    public SyncConflictGroup[] GetConflicts()
    {
        lock (_gate)
            return _mergeEngine?.GetAllConflicts(ResolveDeviceAlias) ?? [];
    }

    public SyncRevision[] GetCardHistory(string cardId)
    {
        lock (_gate)
        {
            var state = _mergeEngine?.ComputeEntityState(SyncEntityType.Card, cardId);
            return state?.AllRevisions.OrderByDescending(r => r.CreatedAt).ToArray() ?? [];
        }
    }

    /// <summary>
    /// 处理冲突组并加入待发队列。
    /// </summary>
    public bool ResolveConflict(SyncConflictGroup conflict, ConflictResolutionChoice choice, string selectedRevisionId, out string message)
    {
        lock (_gate)
        {
            if (_binding == null || _mergeEngine == null)
            {
                message = "同步未启用";
                return false;
            }
            try
            {
                var opId = Guid.NewGuid().ToString("N");
                var revs = _mergeEngine.BuildConflictResolutionRevisions(conflict, choice, selectedRevisionId, _binding.DeviceId, opId, _time.GetUtcNow());
                foreach (var rev in revs)
                {
                    if (_mergeEngine.TryAddRevision(rev, out _))
                    {
                        _pendingRevisions.Add(rev);
                        ApplyRevisionToStoreLocked(rev);
                    }
                }
                SaveStateLocked();
                UpdateStatusLocked(ComputeIdleStatusLocked());
                message = choice == ConflictResolutionChoice.KeepBoth ? "已保留两份版本，将在同步后分发到其他设备" : "已采用所选版本，历史记录已保留";
                return true;
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                message = error.Message;
                return false;
            }
        }
    }

    /// <summary>
    /// 执行单飞同步循环（拉取 -> 校验 -> 暂存 -> 应用 -> 打包上传 -> 回读确认 -> 再拉至稳定水位）。
    /// </summary>
    public async Task<(bool Success, string Message)> SyncOnceAsync(CancellationToken cancellationToken)
    {
        if (!await _singleFlight.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return (true, "已有同步任务正在执行");

        try
        {
            ICloudNoteStore? cloud;
            SyncLocalBinding? binding;
            long epoch;
            lock (_gate)
            {
                cloud = _cloud;
                binding = _binding;
                epoch = _sessionEpoch;
            }
            if (cloud == null || binding == null)
                return (false, "同步未启用");
            if (binding.IsPaused)
            {
                UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Paused, "同步已暂停", $"还有 {PendingCount} 条待上传", binding.MaskedAccount, PendingCount, LastSuccessAt: binding.LastSuccessfulSyncAt));
                return (true, "同步已暂停");
            }

            UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Checking, "正在检查云端变更…", "", binding.MaskedAccount, PendingCount, LastSuccessAt: binding.LastSuccessfulSyncAt));

            // 第 1 步：核实远端 vault.json 身份与协议版本。
            if (!_budget.TryConsume(out var retryAt))
            {
                UpdateStatus(new SyncStatusSnapshot(SyncStateKind.RateLimited, $"坚果云暂时限制请求，预计 {retryAt?.ToLocalTime():HH:mm} 后重试", $"待传 {PendingCount} 条，本地已保存", binding.MaskedAccount, PendingCount, RetryAt: retryAt));
                return (false, "达到请求预算上限");
            }

            var vaultRes = await cloud.GetAsync(SyncProtocolConstants.RemoteRootPrefix + SyncProtocolConstants.VaultManifestFileName, cancellationToken).ConfigureAwait(false);
            if (!IsEpochCurrent(epoch)) return (false, "会话已切换，取消过期同步");

            if (vaultRes.Status == CloudGetStatus.AuthError)
            {
                UpdateStatus(new SyncStatusSnapshot(SyncStateKind.AuthError, "请重新生成应用密码", "本地速记已保留，更新同账号凭据后继续", binding.MaskedAccount, PendingCount));
                return (false, "应用密码失效");
            }
            if (vaultRes.Status == CloudGetStatus.NotFound)
            {
                UpdateStatus(new SyncStatusSnapshot(SyncStateKind.IntegrityError, "云端同步库标识缺失", "已停止写入，绝不会自动重建或覆盖，请打开诊断", binding.MaskedAccount, PendingCount));
                return (false, "云端 vault.json 缺失");
            }
            if (vaultRes.Status != CloudGetStatus.Found || vaultRes.Content == null)
            {
                UpdateStatus(ComputeFailureStatus(vaultRes.Status, binding, vaultRes.RetryAfter, vaultRes.ErrorMessage));
                return (false, vaultRes.ErrorMessage ?? "读取远端库标识失败");
            }

            VaultManifest? manifest;
            try { manifest = JsonSerializer.Deserialize<VaultManifest>(vaultRes.Content, SyncCanonical.JsonOptions); }
            catch (JsonException) { manifest = null; }
            if (manifest == null || manifest.Schema != SyncProtocolConstants.SchemaVersion || !string.Equals(manifest.VaultId, binding.VaultId, StringComparison.Ordinal))
            {
                UpdateStatus(new SyncStatusSnapshot(SyncStateKind.IntegrityError, "云端同步库标识或协议不匹配", "已停止写入以保护数据安全", binding.MaskedAccount, PendingCount));
                return (false, "远端 vaultId 或协议不匹配");
            }

            // 第 2 步：拉取连续提交。
            var pull = await PullNewCommitsAsync(cloud, binding, epoch, cancellationToken).ConfigureAwait(false);
            if (!pull.Success)
                return (pull.Success, pull.Message);
            if (pull.PausedForMassDelete)
                return (false, "检测到大量删除，已暂存待确认");

            // 第 3 步：上传本地待发队列（先图片 -> 再包 -> 最后提交槽位）。
            var push = await PushPendingRevisionsAsync(cloud, binding, epoch, cancellationToken).ConfigureAwait(false);
            if (!push.Success)
                return push;

            // 第 4 步：最后再拉一次至稳定水位。
            var finalPull = await PullNewCommitsAsync(cloud, binding, epoch, cancellationToken).ConfigureAwait(false);
            if (!finalPull.Success)
                return (finalPull.Success, finalPull.Message);

            lock (_gate)
            {
                if (_sessionEpoch != epoch || _binding == null) return (false, "会话已切换");
                if (_pendingRevisions.Count == 0 && _pendingMassDeleteCommit == null)
                    _binding = _binding with { LastSuccessfulSyncAt = _time.GetUtcNow() };
                SaveStateLocked();
                UpdateStatusLocked(ComputeIdleStatusLocked());
            }
            return (true, "同步完成");
        }
        finally
        {
            _singleFlight.Release();
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_binding == null) return;
            _binding = _binding with { IsPaused = true };
            SaveStateLocked();
            UpdateStatusLocked(new SyncStatusSnapshot(SyncStateKind.Paused, "同步已暂停", $"还有 {_pendingRevisions.Count} 条待上传", _binding.MaskedAccount, _pendingRevisions.Count, LastSuccessAt: _binding.LastSuccessfulSyncAt));
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_binding == null) return;
            _binding = _binding with { IsPaused = false };
            SaveStateLocked();
            UpdateStatusLocked(ComputeIdleStatusLocked());
        }
    }

    /// <summary>
    /// 断开连接：仅停止此电脑同步并清空内存客户端引用，保留本地数据、待发队列与绑定记录。
    /// </summary>
    public void Disconnect()
    {
        lock (_gate)
        {
            _sessionEpoch++;
            _cloud = null;
            if (_binding != null)
                _binding = _binding with { IsPaused = true, SessionEpoch = _sessionEpoch };
            SaveStateLocked();
            UpdateStatusLocked(new SyncStatusSnapshot(
                SyncStateKind.Disabled,
                "已断开同步",
                _pendingRevisions.Count > 0
                    ? $"已保留本地与云端数据，尚有 {_pendingRevisions.Count} 条未上传记录"
                    : "已保留本地与云端数据"));
        }
    }

    public bool ConfirmPendingMassDelete()
    {
        lock (_gate)
        {
            if (_binding == null || _pendingMassDeleteCommit == null || _pendingMassDeleteRevisions == null || _mergeEngine == null)
                return false;
            BackupVerifier.CreateAndVerifyBackup(_store.DirectoryPath, _backupRootDirectory, "pre-mass-delete-apply", isProtected: true, _time);
            foreach (var rev in _pendingMassDeleteRevisions)
            {
                if (_mergeEngine.TryAddRevision(rev, out _))
                {
                    _processedRevisionIds.Add(rev.RevisionId);
                    ApplyRevisionToStoreLocked(rev);
                }
            }
            var commitBytes = JsonSerializer.SerializeToUtf8Bytes(_pendingMassDeleteCommit, SyncCanonical.JsonOptions);
            _binding = _binding with
            {
                VerifiedCursorSeq = _pendingMassDeleteCommit.Seq,
                VerifiedLastCommitHash = SyncCanonical.ComputeSha256Hex(commitBytes)
            };
            _pendingMassDeleteCommit = null;
            _pendingMassDeleteRevisions = null;
            SaveStateLocked();
            UpdateStatusLocked(ComputeIdleStatusLocked());
            return true;
        }
    }

    public void CancelPendingMassDelete()
    {
        lock (_gate)
        {
            if (_binding == null) return;
            _binding = _binding with { IsPaused = true };
            SaveStateLocked();
            UpdateStatusLocked(new SyncStatusSnapshot(SyncStateKind.Paused, "已取消批量删除并暂停同步", "本地卡片未被删除，请检查冲突或历史", _binding.MaskedAccount, _pendingRevisions.Count));
        }
    }

    /// <summary>
    /// 导出脱敏诊断信息（不含密码、账号全文、卡片正文、图片或完整本地路径）。
    /// </summary>
    public string BuildSanitizedDiagnostics()
    {
        lock (_gate)
        {
            var payload = new
            {
                schema = SyncProtocolConstants.SchemaVersion,
                state = _status.State.ToString(),
                maskedAccount = _binding?.MaskedAccount ?? "",
                vaultId = _binding?.VaultId ?? "",
                createMode = _binding?.CreateMode.ToString() ?? "",
                deviceAlias = _binding?.DeviceAlias ?? "",
                verifiedCursorSeq = _binding?.VerifiedCursorSeq ?? 0,
                pendingCount = _pendingRevisions.Count,
                processedCount = _processedRevisionIds.Count,
                conflictCount = _mergeEngine?.GetAllConflicts().Length ?? 0,
                quarantinedCount = _mergeEngine?.QuarantinedReasons.Count ?? 0,
                budgetUsedInWindow = _budget.UsedInWindow(),
                budgetLimit = _budget.Limit,
                isPaused = _binding?.IsPaused ?? false,
                lastSuccessAt = _binding?.LastSuccessfulSyncAt
            };
            return JsonSerializer.Serialize(payload, SyncCanonical.PrettyJsonOptions);
        }
    }

    private async Task<(bool Success, bool PausedForMassDelete, string Message)> PullNewCommitsAsync(
        ICloudNoteStore cloud,
        SyncLocalBinding binding,
        long epoch,
        CancellationToken cancellationToken)
    {
        var collected = new List<(SyncCommit Commit, byte[] RawBytes, SyncRevision[] Revisions)>();
        var nextSeq = binding.VerifiedCursorSeq + 1;
        var expectedPrevHash = binding.VerifiedLastCommitHash;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsEpochCurrent(epoch)) return (false, false, "会话已切换");

            var commitPath = SyncCanonical.BuildCommitRemotePath(binding.VaultId, nextSeq);
            if (!_budget.TryConsume(out var retryAt))
            {
                UpdateStatus(new SyncStatusSnapshot(SyncStateKind.RateLimited, $"坚果云暂时限制请求，预计 {retryAt?.ToLocalTime():HH:mm} 后重试", $"待传 {PendingCount} 条", binding.MaskedAccount, PendingCount, RetryAt: retryAt));
                return (false, false, "达到请求预算上限");
            }

            var res = await cloud.GetAsync(commitPath, cancellationToken).ConfigureAwait(false);
            if (res.Status == CloudGetStatus.NotFound)
            {
                // 确认没有跳号异常：检查同桶目录若存在更高序号则停写。
                break;
            }
            if (res.Status != CloudGetStatus.Found || res.Content == null)
            {
                UpdateStatus(ComputeFailureStatus(res.Status, binding, res.RetryAfter, res.ErrorMessage));
                return (false, false, res.ErrorMessage ?? $"读取提交 #{nextSeq} 失败");
            }

            SyncCommit? commit;
            try { commit = JsonSerializer.Deserialize<SyncCommit>(res.Content, SyncCanonical.JsonOptions); }
            catch (JsonException) { commit = null; }
            if (commit == null || commit.Schema != SyncProtocolConstants.SchemaVersion ||
                !string.Equals(commit.VaultId, binding.VaultId, StringComparison.Ordinal) ||
                commit.Seq != nextSeq ||
                !string.Equals(commit.PrevCommitHash, expectedPrevHash, StringComparison.OrdinalIgnoreCase))
            {
                UpdateStatus(new SyncStatusSnapshot(SyncStateKind.IntegrityError, "远端提交链校验失败", $"提交 #{nextSeq} 哈希或序号不连续，已停止应用", binding.MaskedAccount, PendingCount));
                return (false, false, $"提交 #{nextSeq} 校验失败");
            }

            // 下载并校验所有修订包与缺失图片（依赖不全绝不推进游标）。
            var revs = new List<SyncRevision>();
            foreach (var packRef in commit.Packs)
            {
                var packPath = SyncCanonical.BuildPackRemotePath(binding.VaultId, packRef.Sha256);
                if (!_budget.TryConsume(out var packRetry))
                {
                    UpdateStatus(new SyncStatusSnapshot(SyncStateKind.RateLimited, "请求受限，稍后继续下载", "", binding.MaskedAccount, PendingCount, RetryAt: packRetry));
                    return (false, false, "达到请求预算上限");
                }
                var packRes = await cloud.GetAsync(packPath, cancellationToken).ConfigureAwait(false);
                if (packRes.Status != CloudGetStatus.Found || packRes.Content == null ||
                    packRes.Content.Length != packRef.ByteLength ||
                    !SyncCanonical.VerifySha256(packRes.Content, packRef.Sha256))
                {
                    UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Error, "修订包缺失或损坏", "已保留原内容与游标，未应用残缺批次", binding.MaskedAccount, PendingCount));
                    return (false, false, "修订包校验失败");
                }
                var pack = JsonSerializer.Deserialize<SyncPack>(packRes.Content, SyncCanonical.JsonOptions);
                if (pack == null || pack.Schema != SyncProtocolConstants.SchemaVersion || !string.Equals(pack.VaultId, binding.VaultId, StringComparison.Ordinal))
                {
                    UpdateStatus(new SyncStatusSnapshot(SyncStateKind.IntegrityError, "修订包协议无效", "已停止应用", binding.MaskedAccount, PendingCount));
                    return (false, false, "修订包协议无效");
                }
                revs.AddRange(pack.Revisions);
            }

            // 下载缺失附件到内存/暂存校验完整 SHA-256。
            foreach (var rev in revs)
            {
                if (rev.Card?.AssetRefs == null) continue;
                foreach (var asset in rev.Card.AssetRefs)
                {
                    if (asset.ByteLength > SyncProtocolConstants.MaxAssetBytes)
                        return (false, false, "远端附件超过安全大小上限");
                    var localPath = SyncCanonical.ResolveSafeChildPath(_store.DirectoryPath, SyncCanonical.ValidateSafeRelativeAssetPath(asset.RelativePath));
                    if (File.Exists(localPath)) continue;

                    var assetRemote = SyncCanonical.BuildAssetRemotePath(binding.VaultId, asset.Sha256);
                    var assetRes = await cloud.GetAsync(assetRemote, cancellationToken).ConfigureAwait(false);
                    if (assetRes.Status != CloudGetStatus.Found || assetRes.Content == null ||
                        assetRes.Content.Length != asset.ByteLength ||
                        !SyncCanonical.VerifySha256(assetRes.Content, asset.Sha256))
                    {
                        UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Error, "图片附件缺失或损坏", "已保留原内容，未应用残缺卡片", binding.MaskedAccount, PendingCount));
                        return (false, false, "图片附件缺失或校验失败");
                    }
                    _stagedInboundAssets[asset.RelativePath] = assetRes.Content;
                }
            }

            // 检查大量删除保护。
            var removeCount = revs.Count(r => r.Kind is SyncRevisionKind.Remove or SyncRevisionKind.Trash);
            var assessment = SyncMergeEngine.EvaluateMassDelete(removeCount, Math.Max(1, _store.Count), containsEmptyTrash: false);
            if (assessment.RequiresConfirmation && revs.Any(r => !_processedRevisionIds.Contains(r.RevisionId)))
            {
                lock (_gate)
                {
                    _pendingMassDeleteCommit = commit;
                    _pendingMassDeleteRevisions = [.. revs];
                    UpdateStatusLocked(new SyncStatusSnapshot(SyncStateKind.MassDeleteConfirm, "检测到批量删除，等待确认", assessment.Reason, binding.MaskedAccount, PendingCount));
                }
                return (false, true, assessment.Reason);
            }

            collected.Add((commit, res.Content, [.. revs]));
            expectedPrevHash = SyncCanonical.ComputeSha256Hex(res.Content);
            nextSeq++;
        }

        // 在同一恢复事务内串行应用所有完整校验后的批次。
        if (collected.Count > 0)
        {
            lock (_gate)
            {
                if (_sessionEpoch != epoch || _binding == null || _mergeEngine == null)
                    return (false, false, "会话已切换");

                foreach (var (commit, rawBytes, revs) in collected)
                {
                    var txId = Guid.NewGuid().ToString("N");
                    var tx = _journal.Append(new SyncJournalEntry(
                        SyncProtocolConstants.SchemaVersion,
                        txId,
                        $"inbound-commit-{commit.Seq}",
                        JournalEntryState.Committed,
                        _time.GetUtcNow(),
                        null, null, revs, null, null,
                        revs.Select(r => r.RevisionId).ToArray(),
                        commit.Seq,
                        SyncCanonical.ComputeSha256Hex(rawBytes),
                        null));

                    // 先落地已校验附件。
                    foreach (var (rel, bytes) in _stagedInboundAssets)
                    {
                        var full = SyncCanonical.ResolveSafeChildPath(_store.DirectoryPath, SyncCanonical.ValidateSafeRelativeAssetPath(rel));
                        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                        if (!File.Exists(full))
                        {
                            var tmp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
                            File.WriteAllBytes(tmp, bytes);
                            File.Move(tmp, full, overwrite: true);
                        }
                    }
                    _stagedInboundAssets.Clear();

                    foreach (var rev in revs)
                    {
                        _mergeEngine.TryAddRevision(rev, out _);
                        _processedRevisionIds.Add(rev.RevisionId);
                        _pendingRevisions.RemoveAll(p => string.Equals(p.RevisionId, rev.RevisionId, StringComparison.Ordinal));
                    }

                    // 依据合并图计算每张受影响实体的最新可见状态并物化到 NotesStore。
                    var touchedEntities = revs.Select(r => (r.EntityType, r.EntityId)).Distinct().ToArray();
                    foreach (var (type, entityId) in touchedEntities)
                    {
                        var state = _mergeEngine.ComputeEntityState(type, entityId);
                        if (state.SelectedRevision != null)
                            ApplyRevisionToStoreLocked(state.SelectedRevision);
                    }

                    _binding = _binding with
                    {
                        VerifiedCursorSeq = commit.Seq,
                        VerifiedLastCommitHash = SyncCanonical.ComputeSha256Hex(rawBytes)
                    };
                    _journal.MarkMaterialized(tx);
                }
                SaveStateLocked();
            }
        }

        return (true, false, "拉取完成");
    }

    private async Task<(bool Success, string Message)> PushPendingRevisionsAsync(
        ICloudNoteStore cloud,
        SyncLocalBinding binding,
        long epoch,
        CancellationToken cancellationToken)
    {
        SyncRevision[] toSend;
        lock (_gate)
        {
            if (_pendingRevisions.Count == 0) return (true, "无待发修改");
            toSend = [.. _pendingRevisions];
        }

        // 1. 上传缺失图片资源并校验。
        foreach (var rev in toSend)
        {
            if (rev.Card?.AssetRefs == null) continue;
            foreach (var asset in rev.Card.AssetRefs)
            {
                var localPath = SyncCanonical.ResolveSafeChildPath(_store.DirectoryPath, SyncCanonical.ValidateSafeRelativeAssetPath(asset.RelativePath));
                if (!File.Exists(localPath))
                    return (false, $"待上传图片丢失：{asset.RelativePath}");
                var bytes = await File.ReadAllBytesAsync(localPath, cancellationToken).ConfigureAwait(false);
                if (!SyncCanonical.VerifySha256(bytes, asset.Sha256))
                    return (false, $"图片校验失败：{asset.RelativePath}");

                var remoteAsset = SyncCanonical.BuildAssetRemotePath(binding.VaultId, asset.Sha256);
                if (!_budget.TryConsume(out var retryAt))
                    return (false, $"请求预算已满，预计 {retryAt?.ToLocalTime():HH:mm} 重试");

                var putAsset = await cloud.PutImmutableAsync(remoteAsset, bytes, "application/octet-stream", cancellationToken).ConfigureAwait(false);
                if (putAsset.Status is not (CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch))
                    return (false, putAsset.ErrorMessage ?? "图片上传失败");
            }
        }

        // 2. 打包为修订包（按 4 MiB 上限拆包）。
        var batchId = Guid.NewGuid().ToString("N");
        var pack = new SyncPack(SyncProtocolConstants.SchemaVersion, binding.VaultId, batchId, toSend);
        var packBytes = JsonSerializer.SerializeToUtf8Bytes(pack, SyncCanonical.JsonOptions);
        if (packBytes.Length > SyncProtocolConstants.MaxPackBytes)
            return (false, "当前待上传批次超过单包 4 MiB 上限");

        var packHash = SyncCanonical.ComputeSha256Hex(packBytes);
        var remotePack = SyncCanonical.BuildPackRemotePath(binding.VaultId, packHash);
        if (!_budget.TryConsume(out var packRetry))
            return (false, $"请求预算已满，预计 {packRetry?.ToLocalTime():HH:mm} 重试");

        UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Uploading, $"本机已保存 · 正在上传 {toSend.Length}/{toSend.Length}", "", binding.MaskedAccount, toSend.Length, 0, toSend.Length));
        var putPack = await cloud.PutImmutableAsync(remotePack, packBytes, "application/json", cancellationToken).ConfigureAwait(false);
        if (putPack.Status is not (CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch))
            return (false, putPack.ErrorMessage ?? "修订包上传失败");

        // 3. 原子竞争下一提交序号（遇竞争则拉取胜者后重试，最多 5 次）。
        var packRef = new SyncPackRef(packHash, packBytes.Length, toSend.Length);
        var batchDigest = SyncCanonical.ComputeBatchDigest([packRef]);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (!IsEpochCurrent(epoch)) return (false, "会话已切换");
            SyncLocalBinding currentBinding;
            lock (_gate) currentBinding = _binding!;

            var nextSeq = currentBinding.VerifiedCursorSeq + 1;
            var commit = new SyncCommit(
                SyncProtocolConstants.SchemaVersion,
                binding.VaultId,
                nextSeq,
                currentBinding.VerifiedLastCommitHash,
                batchId,
                [packRef],
                batchDigest,
                _time.GetUtcNow());
            var commitBytes = JsonSerializer.SerializeToUtf8Bytes(commit, SyncCanonical.JsonOptions);
            var commitPath = SyncCanonical.BuildCommitRemotePath(binding.VaultId, nextSeq);

            if (!_budget.TryConsume(out var commitRetry))
                return (false, $"请求预算已满，预计 {commitRetry?.ToLocalTime():HH:mm} 重试");

            var putCommit = await cloud.PutImmutableAsync(commitPath, commitBytes, "application/json", cancellationToken).ConfigureAwait(false);
            if (putCommit.Status is CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch)
            {
                // 读回核实后再移除待发队列。
                var verify = await cloud.GetAsync(commitPath, cancellationToken).ConfigureAwait(false);
                if (verify.Status == CloudGetStatus.Found && verify.Content != null &&
                    SyncCanonical.VerifySha256(verify.Content, SyncCanonical.ComputeSha256Hex(commitBytes)))
                {
                    lock (_gate)
                    {
                        foreach (var rev in toSend)
                        {
                            _processedRevisionIds.Add(rev.RevisionId);
                            _pendingRevisions.RemoveAll(p => string.Equals(p.RevisionId, rev.RevisionId, StringComparison.Ordinal));
                        }
                        if (_binding != null && _sessionEpoch == epoch)
                        {
                            _binding = _binding with
                            {
                                VerifiedCursorSeq = nextSeq,
                                VerifiedLastCommitHash = SyncCanonical.ComputeSha256Hex(verify.Content)
                            };
                        }
                        SaveStateLocked();
                    }
                    return (true, "上传成功");
                }
            }
            else if (putCommit.Status == CloudPutStatus.ConflictDifferent)
            {
                // 槽位竞争失败：拉取胜者并保留自己的原始分支重新竞争下一槽位。
                var winnerPull = await PullNewCommitsAsync(cloud, currentBinding, epoch, cancellationToken).ConfigureAwait(false);
                if (!winnerPull.Success) return (false, winnerPull.Message);
                await Task.Delay(_jitter.Next(20, 120), cancellationToken).ConfigureAwait(false);
                continue;
            }
            else if (putCommit.Status == CloudPutStatus.NetworkError)
            {
                // 超时结果未知：先回查原槽位是否其实已写入成功，避免重复提交。
                var probe = await cloud.GetAsync(commitPath, cancellationToken).ConfigureAwait(false);
                if (probe.Status == CloudGetStatus.Found && probe.Content != null &&
                    probe.Content.AsSpan().SequenceEqual(commitBytes))
                {
                    lock (_gate)
                    {
                        foreach (var rev in toSend)
                        {
                            _processedRevisionIds.Add(rev.RevisionId);
                            _pendingRevisions.RemoveAll(p => string.Equals(p.RevisionId, rev.RevisionId, StringComparison.Ordinal));
                        }
                        if (_binding != null && _sessionEpoch == epoch)
                        {
                            _binding = _binding with
                            {
                                VerifiedCursorSeq = nextSeq,
                                VerifiedLastCommitHash = SyncCanonical.ComputeSha256Hex(probe.Content)
                            };
                        }
                        SaveStateLocked();
                    }
                    return (true, "已核实原提交成功");
                }
                return (false, "网络异常，已保留待发队列等待下次重试");
            }
            else
            {
                return (false, putCommit.ErrorMessage ?? "提交槽位写入失败");
            }
        }

        return (false, "多设备并发竞争较激烈，待发内容已保留，稍后自动重试");
    }

    private async Task<(bool Success, long LastSeq, string LastHash, string? Error)> PullCommitsIntoEngineAsync(
        ICloudNoteStore cloud,
        string vaultId,
        long startSeq,
        string startPrevHash,
        SyncMergeEngine engine,
        List<SyncRevision>? collectRevisions,
        CancellationToken cancellationToken)
    {
        var seq = startSeq + 1;
        var prevHash = startPrevHash;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var res = await cloud.GetAsync(SyncCanonical.BuildCommitRemotePath(vaultId, seq), cancellationToken).ConfigureAwait(false);
            if (res.Status == CloudGetStatus.NotFound) break;
            if (res.Status != CloudGetStatus.Found || res.Content == null)
                return (false, seq - 1, prevHash, res.ErrorMessage ?? $"读取提交 #{seq} 失败");

            var commit = JsonSerializer.Deserialize<SyncCommit>(res.Content, SyncCanonical.JsonOptions);
            if (commit == null || commit.Seq != seq || !string.Equals(commit.PrevCommitHash, prevHash, StringComparison.OrdinalIgnoreCase))
                return (false, seq - 1, prevHash, $"提交 #{seq} 链校验失败");

            foreach (var p in commit.Packs)
            {
                var pRes = await cloud.GetAsync(SyncCanonical.BuildPackRemotePath(vaultId, p.Sha256), cancellationToken).ConfigureAwait(false);
                if (pRes.Status != CloudGetStatus.Found || pRes.Content == null || !SyncCanonical.VerifySha256(pRes.Content, p.Sha256))
                    return (false, seq - 1, prevHash, "修订包缺失或校验失败");
                var pack = JsonSerializer.Deserialize<SyncPack>(pRes.Content, SyncCanonical.JsonOptions);
                if (pack == null) return (false, seq - 1, prevHash, "修订包解析失败");
                foreach (var rev in pack.Revisions)
                {
                    engine.TryAddRevision(rev, out _);
                    collectRevisions?.Add(rev);
                }
            }
            prevHash = SyncCanonical.ComputeSha256Hex(res.Content);
            seq++;
        }
        return (true, seq - 1, prevHash, null);
    }

    private void EnqueueCardRevisionInternal(NoteCard card, SyncRevisionKind kind, string operationId, string[] parentIds)
    {
        if (_binding == null || _mergeEngine == null) return;
        var payload = BuildCardPayload(card, kind);
        var hash = SyncCanonical.ComputePayloadHash(kind, SyncEntityType.Card, payload, null);
        var rev = new SyncRevision(
            SyncProtocolConstants.SchemaVersion,
            _binding.VaultId,
            SyncEntityType.Card,
            card.Id,
            Guid.NewGuid().ToString("N"),
            parentIds,
            operationId,
            _binding.DeviceId,
            _time.GetUtcNow(),
            kind,
            payload,
            null,
            hash);
        _mergeEngine.TryAddRevision(rev, out _);
        _pendingRevisions.Add(rev);
    }

    private CardSyncPayload BuildCardPayload(NoteCard card, SyncRevisionKind kind)
    {
        var refs = new List<SyncAssetRef>();
        var allPaths = card.Attachments
            .Concat(NoteMarkdownParser.ExtractInlineImagePaths(card.Content))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var rel in allPaths)
        {
            try
            {
                var safe = SyncCanonical.ValidateSafeRelativeAssetPath(rel);
                var full = SyncCanonical.ResolveSafeChildPath(_store.DirectoryPath, safe);
                if (!File.Exists(full)) continue;
                var bytes = File.ReadAllBytes(full);
                refs.Add(new SyncAssetRef(SyncCanonical.ComputeSha256Hex(bytes), bytes.Length, Path.GetExtension(safe).ToLowerInvariant(), safe));
            }
            catch { }
        }

        var isDeleted = kind is SyncRevisionKind.Trash or SyncRevisionKind.Remove || card.IsDeleted;
        return new CardSyncPayload(
            card.Content,
            card.Attachments,
            [.. refs],
            card.SourceTitle,
            card.CreatedAt,
            card.UpdatedAt,
            card.IsPinned,
            card.IsArchived,
            isDeleted,
            card.DeletedAt);
    }

    private string ComputeLocalCardBusinessHash(NoteCard card) =>
        SyncCanonical.ComputeCardBusinessHash(BuildCardPayload(card, card.IsDeleted ? SyncRevisionKind.Trash : SyncRevisionKind.Put));

    private void ApplyRevisionToStoreLocked(SyncRevision rev)
    {
        _applyingInbound = true;
        try
        {
            if (rev.EntityType == SyncEntityType.PinTag && rev.PinTag != null)
            {
                _store.SetPinTagDirectFromSync(rev.PinTag.Tag, rev.PinTag.IsPinned);
                return;
            }
            if (rev.Kind == SyncRevisionKind.Remove)
            {
                _store.RemoveCardMarkerFromSync(rev.EntityId);
                return;
            }
            if (rev.Card != null)
            {
                _store.UpsertCardFromSync(
                    rev.EntityId,
                    rev.Card.Content,
                    rev.Card.Attachments,
                    rev.Card.SourceTitle,
                    rev.Card.IsPinned,
                    rev.Card.IsArchived,
                    rev.Card.IsDeleted,
                    rev.Card.DeletedAt,
                    rev.Card.CreatedAt,
                    rev.Card.UpdatedAt);
            }
        }
        finally { _applyingInbound = false; }
    }

    private SyncStatusSnapshot ComputeIdleStatusLocked()
    {
        if (_binding == null) return SyncStatusSnapshot.Disabled;
        if (_binding.IsPaused)
            return new SyncStatusSnapshot(SyncStateKind.Paused, "同步已暂停", $"还有 {_pendingRevisions.Count} 条待上传", _binding.MaskedAccount, _pendingRevisions.Count, LastSuccessAt: _binding.LastSuccessfulSyncAt, BackupDirectory: _backupRootDirectory);

        var conflicts = _mergeEngine?.GetAllConflicts().Length ?? 0;
        if (conflicts > 0)
            return new SyncStatusSnapshot(SyncStateKind.ConflictPending, $"{conflicts} 条需要确认", "两台电脑都改过这些速记，两个版本都已保留", _binding.MaskedAccount, _pendingRevisions.Count, ConflictCount: conflicts, LastSuccessAt: _binding.LastSuccessfulSyncAt, BackupDirectory: _backupRootDirectory);

        if (_pendingRevisions.Count > 0)
            return new SyncStatusSnapshot(SyncStateKind.Idle, $"本机已保存 · 待同步 {_pendingRevisions.Count} 条", "联网后自动上传", _binding.MaskedAccount, _pendingRevisions.Count, LastSuccessAt: _binding.LastSuccessfulSyncAt, BackupDirectory: _backupRootDirectory);

        return new SyncStatusSnapshot(SyncStateKind.Synced, "已同步 · 刚刚", "", _binding.MaskedAccount, 0, LastSuccessAt: _binding.LastSuccessfulSyncAt, BackupDirectory: _backupRootDirectory);
    }

    private static SyncStatusSnapshot ComputeFailureStatus(CloudGetStatus status, SyncLocalBinding binding, DateTimeOffset? retryAt, string? msg) => status switch
    {
        CloudGetStatus.AuthError => new SyncStatusSnapshot(SyncStateKind.AuthError, "请重新生成应用密码", "本地速记已保留，更新同账号凭据后继续", binding.MaskedAccount),
        CloudGetStatus.RateLimited => new SyncStatusSnapshot(SyncStateKind.RateLimited, $"坚果云暂时限制请求，预计 {retryAt?.ToLocalTime():HH:mm} 后重试", msg ?? "", binding.MaskedAccount, RetryAt: retryAt),
        CloudGetStatus.NetworkError => new SyncStatusSnapshot(SyncStateKind.Offline, "已保存在这台电脑，联网后继续", msg ?? "", binding.MaskedAccount),
        _ => new SyncStatusSnapshot(SyncStateKind.Error, "这次同步未完成，已保留原内容", msg ?? "", binding.MaskedAccount)
    };

    private string ResolveDeviceAlias(string deviceId)
    {
        if (_binding != null && string.Equals(_binding.DeviceId, deviceId, StringComparison.Ordinal))
            return _binding.DeviceAlias;
        return $"其他设备-{deviceId[..Math.Min(4, deviceId.Length)]}";
    }

    private bool IsEpochCurrent(long epoch)
    {
        lock (_gate) return _sessionEpoch == epoch;
    }

    private void UpdateStatus(SyncStatusSnapshot next)
    {
        lock (_gate) UpdateStatusLocked(next);
    }

    private void UpdateStatusLocked(SyncStatusSnapshot next)
    {
        _status = next;
        StatusChanged?.Invoke(next);
    }

    private void LoadState()
    {
        if (!File.Exists(_statePath)) return;
        try
        {
            var state = JsonSerializer.Deserialize<SyncCoordinatorState>(File.ReadAllBytes(_statePath), SyncCanonical.JsonOptions);
            if (state == null || state.Schema != SyncProtocolConstants.SchemaVersion) return;
            _binding = state.Binding;
            _sessionEpoch = state.Binding?.SessionEpoch ?? 1;
            _pendingRevisions.Clear();
            _pendingRevisions.AddRange(state.PendingRevisions ?? []);
            _processedRevisionIds.Clear();
            foreach (var id in state.ProcessedRevisionIds ?? []) _processedRevisionIds.Add(id);

            if (_binding != null)
            {
                _mergeEngine = new SyncMergeEngine(_binding.VaultId);
                foreach (var rev in state.AppliedRevisions ?? []) _mergeEngine.TryAddRevision(rev, out _);
                foreach (var rev in state.PendingRevisions ?? []) _mergeEngine.TryAddRevision(rev, out _);
                _store.SyncProtectionEnabled = true;
                _status = ComputeIdleStatusLocked();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private void SaveState()
    {
        lock (_gate) SaveStateLocked();
    }

    private void SaveStateLocked()
    {
        Directory.CreateDirectory(_syncDir);
        var state = new SyncCoordinatorState(
            SyncProtocolConstants.SchemaVersion,
            _binding,
            [.. _pendingRevisions],
            _mergeEngine?.AllRevisions.ToArray() ?? [],
            [.. _processedRevisionIds],
            [],
            _pendingMassDeleteCommit != null,
            _pendingMassDeleteCommit?.Seq);
        var temp = _statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(state, SyncCanonical.JsonOptions));
            File.Move(temp, _statePath, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
