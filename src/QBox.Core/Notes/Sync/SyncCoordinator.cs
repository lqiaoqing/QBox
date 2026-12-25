using System.Text.Json;

namespace QBox.Core.Notes.Sync;

/// <summary>
/// 同步协调器持久化状态（保存于 &lt;notesDir&gt;/.qbox-sync/state.json 或按账号指纹隔离的 state.&lt;fp&gt;.json，不含凭据）。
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
/// 每轮强制复核已知末条提交存在与字节哈希、启动自动对账本地未登记修改、
/// 严格按账号指纹隔离状态与待发队列，任何异常均停写并冻结成功时间。
/// </summary>
public sealed class SyncCoordinator
{
    private static readonly string[] FixedAncestorWhitelist =
    [
        "",
        "QBox/",
        "QBox/NotesSync/",
        SyncProtocolConstants.RemoteRootPrefix
    ];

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
    private bool _lastSyncVerifiedThisSession;
    private bool _suppressAutoReconcileForAccountSwitch;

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
        // 启动时自动对账本地卡片与同步修订，防止“已落盘但未登记即退出”造成静默漏传。
        if (_binding != null)
            ReconcileLocalStoreLocked();
    }

    public event Action<SyncStatusSnapshot>? StatusChanged;

    public SyncStatusSnapshot Status { get { lock (_gate) return _status; } }
    public SyncLocalBinding? Binding { get { lock (_gate) return _binding; } }
    private readonly List<SyncEventRecord> _recentEvents = [];
    private long _nextEventId = 1;

    public SyncEventRecord[] GetRecentEvents(int limit = 30)
    {
        lock (_gate) return [.. _recentEvents.TakeLast(Math.Clamp(limit, 1, 100)).Reverse()];
    }

    private void RecordEvent(string direction, string stage, SyncResultKind result, int count, long durationMs = 0, string? errorCode = null, string? verifiedRange = null)
    {
        lock (_gate)
        {
            _recentEvents.Add(new SyncEventRecord(_nextEventId++, _time.GetUtcNow(), direction, stage, result, count, durationMs, errorCode, verifiedRange));
            if (_recentEvents.Count > 100) _recentEvents.RemoveAt(0);
        }
    }

    public bool UpdateDeviceAlias(string alias, out string? error)
    {
        var cleaned = new string((alias ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length is < 1 or > 24)
        {
            error = "设备别名需为 1–24 个可见字符";
            return false;
        }
        lock (_gate)
        {
            if (_binding != null)
            {
                _binding = _binding with { DeviceAlias = cleaned };
                SaveStateLocked();
            }
            error = null;
            return true;
        }
    }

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
            if (_binding != null && cloud != null)
            {
                _store.SyncProtectionEnabled = true;
                ReconcileLocalStoreLocked();
                UpdateStatusLocked(ComputeIdleStatusLocked());
            }
            else if (_binding != null)
            {
                UpdateStatusLocked(ComputeIdleStatusLocked());
            }
            else
            {
                UpdateStatusLocked(SyncStatusSnapshot.Disabled);
            }
        }
    }

    /// <summary>
    /// 启动或同步前对账：将本地已落盘但尚未登记进修订图/待发队列的新增或修改卡片补建为持久修订，防止异常退出漏传。
    /// </summary>
    public int ReconcileLocalStore()
    {
        lock (_gate) return ReconcileLocalStoreLocked();
    }

    private int ReconcileLocalStoreLocked()
    {
        // B1 修复：持久化的 SuppressAutoImport 标记跨重启生效，切号未迁移会话绝不自动扫入旧账号卡片！
        if (_binding == null || _mergeEngine == null || _suppressAutoReconcileForAccountSwitch || _binding.SuppressAutoImport)
            return 0;

        var localCards = CollectAllLocalCards();
        var recovered = 0;
        var opId = Guid.NewGuid().ToString("N");

        foreach (var card in localCards)
        {
            var state = _mergeEngine.ComputeEntityState(SyncEntityType.Card, card.Id);
            var localHash = ComputeLocalCardBusinessHash(card);
            if (state.SelectedRevision?.Card != null)
            {
                var knownHash = SyncCanonical.ComputeCardBusinessHash(state.SelectedRevision.Card);
                if (string.Equals(localHash, knownHash, StringComparison.Ordinal))
                    continue;
                // B2 修复：本地 index.json 与已知修订不一致时，严禁静默覆盖或当作新子修订推上云端！
                // 仅在不存在已知修订的纯新增未登记场景下补建初始待发修订，已有修订的外部差异保持原头并留给显式冲突处理。
                continue;
            }
            else if (state.AllRevisions.Length == 0)
            {
                // 本地有卡片但同步图完全没有记录：补建初始待发修订。
                EnqueueCardRevisionInternal(card, card.IsDeleted ? SyncRevisionKind.Trash : SyncRevisionKind.Put, opId, []);
                recovered++;
            }
        }

        if (recovered > 0)
        {
            _journal.Append(new SyncJournalEntry(
                SyncProtocolConstants.SchemaVersion,
                Guid.NewGuid().ToString("N"),
                "reconcile-local-unregistered",
                JournalEntryState.Materialized,
                _time.GetUtcNow(),
                null, null, null, null, null, null, null, null, null));
            SaveStateLocked();
        }
        return recovered;
    }

    /// <summary>
    /// 统计本机有效速记（含归档）、唯一图片（按 SHA-256 去重，排除草稿）和回收站数量。
    /// </summary>
    public (int Active, int Trash, int UniqueImages, int Pending) GetLocalMetrics()
    {
        var all = CollectAllLocalCards();
        var active = all.Count(c => !c.IsDeleted);
        var trash = all.Count(c => c.IsDeleted);
        var uniqueHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in all)
        {
            foreach (var rel in c.Attachments.Concat(NoteMarkdownParser.ExtractInlineImagePaths(c.Content)))
            {
                try
                {
                    var full = SyncCanonical.ResolveSafeChildPath(_store.DirectoryPath, SyncCanonical.ValidateSafeRelativeAssetPath(rel));
                    if (!File.Exists(full)) continue;
                    uniqueHashes.Add(SyncCanonical.ComputeSha256Hex(File.ReadAllBytes(full)));
                }
                catch { }
            }
        }
        return (active, trash, uniqueHashes.Count, PendingCount);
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
    /// 只读连接并预览：先通过固定白名单逐级探测祖先集合，再核验 v1 目录与 vault.json，不创建远端目录，不上传任何卡片内容。
    /// </summary>
    public async Task<SyncPreviewReport> PreviewAsync(
        ICloudNoteStore cloud,
        string account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cloud);
        var masked = SyncCanonical.MaskAccount(account);
        var accountFp = SyncCanonical.ComputeAccountFingerprint(account);
        var blockers = new List<string>();
        var warnings = new List<string>();

        var health = _store.InspectHealth();
        if (!health.IsHealthy)
            blockers.AddRange(health.Issues);

        var localCards = CollectAllLocalCards();
        var localActive = localCards.Count(c => !c.IsDeleted);
        var localTrash = localCards.Count(c => c.IsDeleted);
        var localSeq = Interlocked.Read(ref _localMutationSeq);
        var hasOtherAccount = HasOtherAccountBinding(accountFp);

        if (hasOtherAccount)
            warnings.Add("这台电脑已有另一账号的速记，默认不带入新账号。如需迁移，请另行确认。");

        // 预先检查是否存在单张卡片自身超过单包 4 MiB 上限的情况。
        foreach (var lc in localCards)
        {
            var estBytes = System.Text.Encoding.UTF8.GetByteCount(lc.Content ?? "");
            if (estBytes > SyncProtocolConstants.MaxPackBytes - 4096)
                blockers.Add($"本地存在超长卡片（{lc.Id}，正文约 {estBytes / 1024} KiB），超过单包 4 MiB 上限，暂不可开启同步");
        }

        if (!_budget.TryConsume(out var retryAt))
        {
            blockers.Add($"坚果云请求已达当前预算上限，预计 {retryAt?.ToLocalTime():HH:mm} 后重试");
            return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
        }

        // 逐级只读探测固定白名单祖先集合（避免直接 GET 深层不存在文件触发 HTTP 409）。
        var v1Exists = false;
        foreach (var ancestor in FixedAncestorWhitelist)
        {
            var probe = await cloud.ProbeCollectionAsync(ancestor, cancellationToken).ConfigureAwait(false);
            if (probe.Status == CloudCollectionProbeStatus.ExistsCollection)
            {
                if (string.Equals(ancestor, SyncProtocolConstants.RemoteRootPrefix, StringComparison.Ordinal))
                    v1Exists = true;
                continue;
            }
            if (probe.Status == CloudCollectionProbeStatus.NotFound)
            {
                if (HasExistingBindingForAccount(accountFp))
                {
                    blockers.Add("已绑定的云端同步目录消失，已阻止当作新库初始化，请打开诊断检查");
                    return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
                }
                v1Exists = false;
                break;
            }
            if (probe.Status == CloudCollectionProbeStatus.ExistsNonCollection)
            {
                blockers.Add($"云端路径 {ancestor} 已被同名非目录文件占用，请勿覆盖");
                return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
            }
            if (probe.Status == CloudCollectionProbeStatus.AuthError)
            {
                blockers.Add(probe.ErrorMessage ?? "账号或应用密码无效，请检查是否误填了坚果云登录密码");
                return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
            }
            blockers.Add(probe.ErrorMessage ?? $"无法确认云端目录状态（HTTP {probe.HttpStatusCode}）");
            return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
        }

        if (!v1Exists)
        {
            if (HasExistingBindingForAccount(accountFp))
            {
                blockers.Add("已绑定的云端同步库目录不存在，已阻止重建");
                return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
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
                EstimatedUploadCount: hasOtherAccount ? 0 : localCards.Length,
                EstimatedDownloadCount: 0,
                IdenticalCount: 0,
                PossibleConflictCount: 0,
                VersionsToKeep: 0,
                TriggersMassDeleteGuard: false,
                Blockers: [.. blockers],
                Warnings: [.. warnings],
                CapturedLocalSeq: localSeq,
                CapturedRemoteSeq: 0,
                CapturedRemoteLastHash: "",
                CapturedAccountFingerprint: accountFp,
                RemoteStateUnknown: false);
        }

        var vaultPath = SyncProtocolConstants.RemoteRootPrefix + SyncProtocolConstants.VaultManifestFileName;
        var vaultRes = await cloud.GetAsync(vaultPath, cancellationToken).ConfigureAwait(false);
        if (vaultRes.Status == CloudGetStatus.AuthError)
        {
            blockers.Add("账号或应用密码无效，请检查是否误填了坚果云登录密码");
            return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
        }
        if (vaultRes.Status is CloudGetStatus.RateLimited or CloudGetStatus.NetworkError or CloudGetStatus.ServerError or CloudGetStatus.InvalidResponse)
        {
            blockers.Add(vaultRes.ErrorMessage ?? "无法完整读取远端同步库信息，已禁用确认");
            return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
        }

        if (vaultRes.Status == CloudGetStatus.NotFound)
        {
            if (HasExistingBindingForAccount(accountFp))
            {
                blockers.Add("已绑定的云端 vault.json 标识缺失，已阻止当作新库");
                return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
            }
            var rootList = await cloud.ListDirectoryAsync(SyncProtocolConstants.RemoteRootPrefix, cancellationToken).ConfigureAwait(false);
            if (!rootList.Success)
            {
                blockers.Add(rootList.ErrorMessage ?? $"无法确认云端同步目录内容（HTTP {rootList.HttpStatusCode}），已禁止建库");
                return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
            }
            if (rootList.PossiblyTruncated)
            {
                blockers.Add("云端同步目录枚举可能被截断，无法证明为空库，已禁止建库");
                return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
            }
            if (rootList.RelativeNames.Length > 0)
            {
                blockers.Add("云端同步目录已存在文件但缺少 vault.json 标识，为防止覆盖已暂停建库");
                return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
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
                EstimatedUploadCount: hasOtherAccount ? 0 : localCards.Length,
                EstimatedDownloadCount: 0,
                IdenticalCount: 0,
                PossibleConflictCount: 0,
                VersionsToKeep: 0,
                TriggersMassDeleteGuard: false,
                Blockers: [.. blockers],
                Warnings: [.. warnings],
                CapturedLocalSeq: localSeq,
                CapturedRemoteSeq: 0,
                CapturedRemoteLastHash: "",
                CapturedAccountFingerprint: accountFp,
                RemoteStateUnknown: false);
        }

        VaultManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<VaultManifest>(vaultRes.Content!, SyncCanonical.JsonOptions);
        }
        catch (JsonException)
        {
            blockers.Add("云端 vault.json 损坏或不可解析");
            return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
        }

        if (manifest == null || manifest.Schema != SyncProtocolConstants.SchemaVersion || !SyncCanonical.IsValidId(manifest.VaultId))
        {
            blockers.Add("云端同步库协议版本不兼容（未知协议版本），已进入只读保护");
            return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
        }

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
            return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings, remoteVaultExists: true, remoteVaultId: manifest.VaultId);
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

        if (!hasOtherAccount)
        {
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
            CapturedRemoteLastHash: remoteLastHash,
            CapturedAccountFingerprint: accountFp,
            RemoteStateUnknown: false);
    }

    /// <summary>
    /// 复核预览、备份本机并确认云库身份。此步骤不发布任何卡片或图片。
    /// </summary>
    public async Task<(bool Success, string Message, BackupResult? Backup, string? VaultId, string? VaultHash)> PrepareVaultAsync(
        ICloudNoteStore cloud, string account, SyncPreviewReport confirmedPreview, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cloud);
        ArgumentNullException.ThrowIfNull(confirmedPreview);

        var accountFp = SyncCanonical.ComputeAccountFingerprint(account);
        if (!confirmedPreview.IsComplete || confirmedPreview.RemoteStateUnknown)
            return (false, "预览不完整或云端状态未知，已禁止开启同步", null, null, null);

        if (!string.IsNullOrEmpty(confirmedPreview.CapturedAccountFingerprint) &&
            !string.Equals(confirmedPreview.CapturedAccountFingerprint, accountFp, StringComparison.Ordinal))
        {
            return (false, "确认时账号与预览账号不一致，请重新点击“连接并预览”", null, null, null);
        }

        if (Interlocked.Read(ref _localMutationSeq) != confirmedPreview.CapturedLocalSeq)
            return (false, "预览后本地速记已发生修改，请重新点击“连接并预览”确认", null, null, null);

        if (confirmedPreview.RemoteVaultExists && !string.IsNullOrEmpty(confirmedPreview.RemoteVaultId))
        {
            var recheck = await PreviewAsync(cloud, account, cancellationToken).ConfigureAwait(false);
            if (!recheck.IsComplete ||
                !recheck.RemoteVaultExists ||
                !string.Equals(recheck.RemoteVaultId, confirmedPreview.RemoteVaultId, StringComparison.Ordinal) ||
                recheck.CapturedRemoteSeq != confirmedPreview.CapturedRemoteSeq ||
                !string.Equals(recheck.CapturedRemoteLastHash, confirmedPreview.CapturedRemoteLastHash, StringComparison.OrdinalIgnoreCase))
            {
                var detail = !recheck.IsComplete
                    ? string.Join("；", recheck.Blockers)
                    : $"seq {confirmedPreview.CapturedRemoteSeq}->{recheck.CapturedRemoteSeq}";
                return (false, $"预览后云端内容已发生变化，请重新查看预览并确认后再启用同步（{detail}）", null, null, null);
            }
        }

        UpdateStatus(new SyncStatusSnapshot(SyncStateKind.BackingUp, "正在创建本地备份…", "开启同步前先验证本地一致性备份", confirmedPreview.MaskedAccount));
        var backup = BackupVerifier.CreateAndVerifyBackup(_store.DirectoryPath, _backupRootDirectory, "pre-sync", isProtected: true, _time);
        if (!backup.Success)
        {
            UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Error, "备份失败，未开启同步", backup.ErrorMessage ?? "无法创建一致性备份", confirmedPreview.MaskedAccount));
            return (false, backup.ErrorMessage ?? "备份失败，已停止启用同步", backup, null, null);
        }

        var ensureRoot = await cloud.EnsureCollectionAsync(SyncProtocolConstants.RemoteRootPrefix, cancellationToken).ConfigureAwait(false);
        if (ensureRoot.Status is not (CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch))
        {
            UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Error, "无法创建云端同步目录", ensureRoot.ErrorMessage ?? "请检查坚果云权限或网络", confirmedPreview.MaskedAccount));
            return (false, ensureRoot.ErrorMessage ?? "无法创建云端同步目录", backup, null, null);
        }

        string vaultId;
        string vaultHash;
        var createMode = cloud.CreateMode == SyncCreateMode.Unknown ? SyncCreateMode.IfNoneMatchStar : cloud.CreateMode;

        if (!confirmedPreview.RemoteVaultExists)
        {
            vaultId = Guid.NewGuid().ToString("N");
            var manifest = new VaultManifest(SyncProtocolConstants.SchemaVersion, vaultId, createMode, _time.GetUtcNow());
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, SyncCanonical.PrettyJsonOptions);
            var vaultPath = SyncProtocolConstants.RemoteRootPrefix + SyncProtocolConstants.VaultManifestFileName;
            var putVault = await cloud.PutImmutableAsync(vaultPath, manifestBytes, "application/json", cancellationToken).ConfigureAwait(false);
            if (putVault.Status == CloudPutStatus.ConflictDifferent)
                return (false, "检测到另一台设备刚刚创建了同步库，请重新点击“连接并预览”以加入同一云库", backup, null, null);
            if (putVault.Status is not (CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch))
                return (false, putVault.ErrorMessage ?? "创建远端同步库标识失败", backup, null, null);

            var readVault = await cloud.GetAsync(vaultPath, cancellationToken).ConfigureAwait(false);
            if (readVault.Status != CloudGetStatus.Found || readVault.Content == null ||
                !SyncCanonical.VerifySha256(readVault.Content, SyncCanonical.ComputeSha256Hex(manifestBytes)))
            {
                return (false, "新建云端 vault.json 回读校验失败", backup, null, null);
            }
            vaultHash = SyncCanonical.ComputeSha256Hex(readVault.Content);
        }
        else
        {
            vaultId = confirmedPreview.RemoteVaultId!;
            var vaultRes = await cloud.GetAsync(SyncProtocolConstants.RemoteRootPrefix + SyncProtocolConstants.VaultManifestFileName, cancellationToken).ConfigureAwait(false);
            if (vaultRes.Status != CloudGetStatus.Found || vaultRes.Content == null)
                return (false, "无法再次核实远端 vault.json", backup, null, null);
            vaultHash = SyncCanonical.ComputeSha256Hex(vaultRes.Content);
        }

        return (true, "", backup, vaultId, vaultHash);
    }

    // 仅旧版存储兼容入口继续发布内联包。桌面首轮在 PrepareVaultAsync 后直接切换到 SQLite。
    public async Task<(bool Success, string Message, BackupResult? Backup)> EnableAndInitialSyncAsync(
        ICloudNoteStore cloud,
        string account,
        string deviceAlias,
        SyncPreviewReport confirmedPreview,
        CancellationToken cancellationToken,
        bool allowMigrateLocalCards = false)
    {
        var prepared = await PrepareVaultAsync(cloud, account, confirmedPreview, cancellationToken).ConfigureAwait(false);
        if (!prepared.Success) return (false, prepared.Message, prepared.Backup);
        var backup = prepared.Backup;
        var vaultId = prepared.VaultId!;
        var vaultHash = prepared.VaultHash!;
        var accountFp = SyncCanonical.ComputeAccountFingerprint(account);
        var createMode = cloud.CreateMode == SyncCreateMode.Unknown ? SyncCreateMode.IfNoneMatchStar : cloud.CreateMode;

        // 检测是否存在其他账号的绑定记录：默认严格隔离，不把旧账号当前卡片带入新账号！
        var isAccountSwitch = HasOtherAccountBinding(accountFp);
        var shouldImportLocal = !isAccountSwitch || allowMigrateLocalCards;

        var deviceId = Guid.NewGuid().ToString("N")[..12];
        var localStoreId = SyncCanonical.ComputeSha256Hex($"store:{_store.DirectoryPath.ToLowerInvariant()}:{Guid.NewGuid():N}")[..16];
        var binding = new SyncLocalBinding(
            SyncProtocolConstants.SchemaVersion,
            localStoreId,
            accountFp,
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
            Interlocked.Increment(ref _sessionEpoch),
            SuppressAutoImport: !shouldImportLocal);

        lock (_gate)
        {
            if (_binding != null &&
                (!string.Equals(_binding.AccountFingerprint, accountFp, StringComparison.Ordinal) ||
                 !string.Equals(_binding.VaultId, vaultId, StringComparison.Ordinal)))
            {
                SaveAccountScopedStateLocked(_binding.AccountFingerprint);
            }
            _pendingRevisions.Clear();
            _processedRevisionIds.Clear();
            _stagedInboundAssets.Clear();
            _pendingMassDeleteCommit = null;
            _pendingMassDeleteRevisions = null;

            _cloud = cloud;
            _binding = binding;
            _mergeEngine = new SyncMergeEngine(vaultId);
            _suppressAutoReconcileForAccountSwitch = !shouldImportLocal;
            _store.SyncProtectionEnabled = true;
            SaveStateLocked();
        }

        if (shouldImportLocal)
        {
            var localCards = CollectAllLocalCards();
            if (!confirmedPreview.RemoteVaultExists)
            {
                var opId = Guid.NewGuid().ToString("N");
                foreach (var card in localCards)
                    EnqueueCardRevisionInternal(card, card.IsDeleted ? SyncRevisionKind.Trash : SyncRevisionKind.Put, opId, []);
                SaveState();
            }
            else
            {
                var pullOk = await SyncOnceAsync(cancellationToken).ConfigureAwait(false);
                if (!pullOk.Success)
                {
                    RollbackFailedEnable();
                    return (false, pullOk.Message, backup);
                }
                var opId = Guid.NewGuid().ToString("N");
                foreach (var card in localCards)
                {
                    var remoteState = GetEntityState(SyncEntityType.Card, card.Id);
                    if (remoteState?.SelectedRevision?.Card != null)
                    {
                        var localHash = ComputeLocalCardBusinessHash(card);
                        var remoteHash = SyncCanonical.ComputeCardBusinessHash(remoteState.SelectedRevision.Card);
                        if (string.Equals(localHash, remoteHash, StringComparison.Ordinal))
                            continue;
                        EnqueueCardRevisionInternal(card, card.IsDeleted ? SyncRevisionKind.Trash : SyncRevisionKind.Put, opId, []);
                    }
                    else
                    {
                        EnqueueCardRevisionInternal(card, card.IsDeleted ? SyncRevisionKind.Trash : SyncRevisionKind.Put, opId, []);
                    }
                }
                SaveState();
            }
        }

        var finalSync = await SyncOnceAsync(cancellationToken).ConfigureAwait(false);
        if (!finalSync.Success)
        {
            RollbackFailedEnable();
            return (false, finalSync.Message, backup);
        }
        return (true, finalSync.Message, backup);
    }

    private void RollbackFailedEnable()
    {
        lock (_gate)
        {
            _cloud = null;
            _lastSyncVerifiedThisSession = false;
            if (_binding != null)
                _binding = _binding with { IsPaused = true };
            SaveStateLocked();
            UpdateStatusLocked(new SyncStatusSnapshot(
                SyncStateKind.Error,
                "初始化未完成，已暂停同步",
                _pendingRevisions.Count > 0 ? $"本地已保留，待同步 {_pendingRevisions.Count} 条" : "请检查问题后重试",
                _binding?.MaskedAccount ?? "",
                _pendingRevisions.Count));
        }
    }

    /// <summary>
    /// 尝试回接同账号先前封存的绑定与待发队列。
    /// </summary>
    public bool TryRestoreAccountState(string account, ICloudNoteStore cloud)
    {
        var fp = SyncCanonical.ComputeAccountFingerprint(account);
        if (fp.Length < 16) return false;
        var scoped = Path.Combine(_syncDir, $"state.{fp[..16]}.json");
        if (!File.Exists(scoped)) return false;

        lock (_gate)
        {
            try
            {
                var state = JsonSerializer.Deserialize<SyncCoordinatorState>(File.ReadAllBytes(scoped), SyncCanonical.JsonOptions);
                if (state?.Binding == null || !string.Equals(state.Binding.AccountFingerprint, fp, StringComparison.Ordinal))
                    return false;

                _binding = state.Binding with { IsPaused = false, SessionEpoch = Interlocked.Increment(ref _sessionEpoch) };
                _pendingRevisions.Clear();
                _pendingRevisions.AddRange(state.PendingRevisions ?? []);
                _processedRevisionIds.Clear();
                foreach (var id in state.ProcessedRevisionIds ?? []) _processedRevisionIds.Add(id);
                _mergeEngine = new SyncMergeEngine(_binding.VaultId);
                foreach (var rev in state.AppliedRevisions ?? []) _mergeEngine.TryAddRevision(rev, out _);
                foreach (var rev in state.PendingRevisions ?? []) _mergeEngine.TryAddRevision(rev, out _);
                _cloud = cloud;
                _suppressAutoReconcileForAccountSwitch = false;
                _store.SyncProtectionEnabled = true;
                SaveStateLocked();
                UpdateStatusLocked(ComputeIdleStatusLocked());
                return true;
            }
            catch { return false; }
        }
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

    public SyncRevision[] GetAllKnownCardRevisions()
    {
        lock (_gate)
        {
            if (_mergeEngine == null) return [];
            return _mergeEngine.AllRevisions
                .Where(r => r.EntityType == SyncEntityType.Card)
                .OrderByDescending(r => r.CreatedAt)
                .ToArray();
        }
    }

    public SyncRevision[] GetCardHistory(string cardId)
    {
        lock (_gate)
        {
            var state = _mergeEngine?.ComputeEntityState(SyncEntityType.Card, cardId);
            return state?.AllRevisions.OrderByDescending(r => r.CreatedAt).ToArray() ?? [];
        }
    }

    public (bool Success, string Message, NoteCard? Card) RestoreRevisionAsNewCard(SyncRevision revision)
    {
        ArgumentNullException.ThrowIfNull(revision);
        if (revision.EntityType != SyncEntityType.Card || revision.Card == null)
            return (false, "该修订不包含可恢复的卡片正文", null);

        // B3 修复：恢复历史前严格校验每一张引用图片在本地真实存在且 SHA-256 完整匹配，缺图绝不创建破图卡片！
        foreach (var asset in revision.Card.AssetRefs)
        {
            try
            {
                var full = SyncCanonical.ResolveSafeChildPath(_store.DirectoryPath, SyncCanonical.ValidateSafeRelativeAssetPath(asset.RelativePath));
                if (!File.Exists(full))
                    return (false, $"历史图片缺失（{asset.RelativePath}），已取消恢复以避免创建破图卡片", null);
                var bytes = File.ReadAllBytes(full);
                if (bytes.Length != asset.ByteLength || !SyncCanonical.VerifySha256(bytes, asset.Sha256))
                    return (false, $"历史图片损坏（{asset.RelativePath}），已取消恢复以避免创建破图卡片", null);
            }
            catch (InvalidDataException)
            {
                return (false, $"历史图片路径不安全（{asset.RelativePath}），已取消恢复", null);
            }
        }

        var card = _store.Create(
            revision.Card.Content,
            $"{revision.Card.SourceTitle}（历史恢复）",
            revision.Card.Attachments,
            isPinned: false);
        RecordLocalCardChange(card, SyncRevisionKind.Put, []);
        return (true, "已完整校验图片并从历史版本恢复为新卡片", card);
    }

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
    /// 执行单飞同步循环：先本地对账 -> 核实远端 vault.json -> 强制复核已确认末条提交 N -> 拉取增量 -> 拆包上传并回读 -> 再拉至稳定水位。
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
                if (binding != null) ReconcileLocalStoreLocked();
            }
            if (cloud == null || binding == null)
                return (false, "同步未启用");
            if (binding.IsPaused)
            {
                UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Paused, "同步已暂停", $"还有 {PendingCount} 条待上传", binding.MaskedAccount, PendingCount, LastSuccessAt: binding.LastSuccessfulSyncAt));
                return (true, "同步已暂停");
            }

            UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Checking, "正在检查云端变更…", "", binding.MaskedAccount, PendingCount, LastSuccessAt: binding.LastSuccessfulSyncAt));

            if (!_budget.TryConsume(out var retryAt))
            {
                UpdateStatus(new SyncStatusSnapshot(SyncStateKind.RateLimited, $"预计 {retryAt?.ToLocalTime():HH:mm} 后重试", $"待传 {PendingCount} 条，本地已保存", binding.MaskedAccount, PendingCount, RetryAt: retryAt, LastSuccessAt: binding.LastSuccessfulSyncAt));
                return (false, "达到请求预算上限");
            }

            var vaultRes = await cloud.GetAsync(SyncProtocolConstants.RemoteRootPrefix + SyncProtocolConstants.VaultManifestFileName, cancellationToken).ConfigureAwait(false);
            if (!IsEpochCurrent(epoch)) return (false, "会话已切换，取消过期同步");

            if (vaultRes.Status == CloudGetStatus.AuthError)
            {
                UpdateStatus(new SyncStatusSnapshot(SyncStateKind.AuthError, "请更新坚果云应用密码", "本地速记已保留，更新同账号凭据后继续", binding.MaskedAccount, PendingCount, LastSuccessAt: binding.LastSuccessfulSyncAt));
                return (false, "应用密码失效");
            }
            if (vaultRes.Status == CloudGetStatus.NotFound)
            {
                _lastSyncVerifiedThisSession = false;
                UpdateStatus(new SyncStatusSnapshot(SyncStateKind.IntegrityError, "同步已暂停，无法核实云端记录", "云端同步库标识缺失，已停止写入以防覆盖", binding.MaskedAccount, PendingCount, LastSuccessAt: binding.LastSuccessfulSyncAt));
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
                _lastSyncVerifiedThisSession = false;
                UpdateStatus(new SyncStatusSnapshot(SyncStateKind.IntegrityError, "同步已暂停，无法核实云端记录", "远端库标识或协议版本不匹配", binding.MaskedAccount, PendingCount, LastSuccessAt: binding.LastSuccessfulSyncAt));
                return (false, "远端 vaultId 或协议不匹配");
            }

            // P0-B: 强制复核已确认末条提交 N 是否仍然存在且原始字节 SHA-256 等于 VerifiedLastCommitHash！
            if (binding.VerifiedCursorSeq > 0)
            {
                var tailCheck = await VerifyConfirmedTailCommitAsync(cloud, binding, cancellationToken).ConfigureAwait(false);
                if (tailCheck != null)
                {
                    _lastSyncVerifiedThisSession = false;
                    UpdateStatus(new SyncStatusSnapshot(SyncStateKind.IntegrityError, "同步已暂停，无法核实云端记录", tailCheck, binding.MaskedAccount, PendingCount, LastSuccessAt: binding.LastSuccessfulSyncAt));
                    return (false, tailCheck);
                }
            }

            var pull = await PullNewCommitsAsync(cloud, binding, epoch, cancellationToken).ConfigureAwait(false);
            if (!pull.Success)
                return (pull.Success, pull.Message);
            if (pull.PausedForMassDelete)
                return (false, "检测到大量删除，已暂存待确认");

            var push = await PushPendingRevisionsAsync(cloud, binding, epoch, cancellationToken).ConfigureAwait(false);
            if (!push.Success)
                return push;

            var finalPull = await PullNewCommitsAsync(cloud, binding, epoch, cancellationToken).ConfigureAwait(false);
            if (!finalPull.Success)
                return (finalPull.Success, finalPull.Message);

            lock (_gate)
            {
                if (_sessionEpoch != epoch || _binding == null) return (false, "会话已切换");
                // 成功前再次核对本地未登记变化。
                ReconcileLocalStoreLocked();
                var conflicts = _mergeEngine?.GetAllConflicts().Length ?? 0;
                if (_pendingRevisions.Count == 0 && _pendingMassDeleteCommit == null && conflicts == 0)
                {
                    _binding = _binding with { LastSuccessfulSyncAt = _time.GetUtcNow() };
                    _lastSyncVerifiedThisSession = true;
                    RecordEvent("sync", "complete", SyncResultKind.Verified, 0, verifiedRange: $"1..{_binding.VerifiedCursorSeq}");
                }
                else
                {
                    RecordEvent("sync", "pending-review", SyncResultKind.Pending, _pendingRevisions.Count);
                }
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

    private static async Task<string?> VerifyConfirmedTailCommitAsync(
        ICloudNoteStore cloud,
        SyncLocalBinding binding,
        CancellationToken cancellationToken)
    {
        var tailPath = SyncCanonical.BuildCommitRemotePath(binding.VaultId, binding.VerifiedCursorSeq);
        var tailRes = await cloud.GetAsync(tailPath, cancellationToken).ConfigureAwait(false);
        if (tailRes.Status == CloudGetStatus.NotFound)
            return $"云端已确认末条提交 #{binding.VerifiedCursorSeq} 缺失，已停止同步并冻结成功时间";
        if (tailRes.Status != CloudGetStatus.Found || tailRes.Content == null)
            return tailRes.ErrorMessage ?? $"无法核实云端末条提交 #{binding.VerifiedCursorSeq}";
        if (!SyncCanonical.VerifySha256(tailRes.Content, binding.VerifiedLastCommitHash))
            return $"云端已确认末条提交 #{binding.VerifiedCursorSeq} 字节哈希不一致（疑似被改写或回滚）";

        // B4 修复：除校验末条提交本身外，同时校验其引用的全部修订包存在且字节完整！
        SyncCommit? tailCommit;
        try { tailCommit = JsonSerializer.Deserialize<SyncCommit>(tailRes.Content, SyncCanonical.JsonOptions); }
        catch (JsonException) { tailCommit = null; }
        if (tailCommit == null || tailCommit.Seq != binding.VerifiedCursorSeq || !string.Equals(tailCommit.VaultId, binding.VaultId, StringComparison.Ordinal))
            return $"云端已确认末条提交 #{binding.VerifiedCursorSeq} 结构无效";

        foreach (var packRef in tailCommit.Packs)
        {
            var packPath = SyncCanonical.BuildPackRemotePath(binding.VaultId, packRef.Sha256);
            var packRes = await cloud.GetAsync(packPath, cancellationToken).ConfigureAwait(false);
            if (packRes.Status == CloudGetStatus.NotFound)
                return $"云端末条提交 #{binding.VerifiedCursorSeq} 引用的修订包缺失，已停止同步并冻结成功时间";
            if (packRes.Status != CloudGetStatus.Found || packRes.Content == null ||
                packRes.Content.Length != packRef.ByteLength ||
                !SyncCanonical.VerifySha256(packRes.Content, packRef.Sha256))
            {
                return $"云端末条提交 #{binding.VerifiedCursorSeq} 引用的修订包损坏或校验不符";
            }
        }
        return null;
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

    public void Disconnect()
    {
        lock (_gate)
        {
            _sessionEpoch++;
            _cloud = null;
            _lastSyncVerifiedThisSession = false;
            if (_binding != null)
            {
                _binding = _binding with { IsPaused = true, SessionEpoch = _sessionEpoch };
                SaveAccountScopedStateLocked(_binding.AccountFingerprint);
                SaveStateLocked();
            }
            UpdateStatusLocked(new SyncStatusSnapshot(
                SyncStateKind.Disabled,
                "仅保存在本机",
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
            var backup = BackupVerifier.CreateAndVerifyBackup(_store.DirectoryPath, _backupRootDirectory, "pre-mass-delete-apply", isProtected: true, _time);
            if (!backup.Success)
            {
                UpdateStatusLocked(new SyncStatusSnapshot(SyncStateKind.Error, "批量删除前备份失败，已停止应用", backup.ErrorMessage ?? "未执行删除", _binding.MaskedAccount, _pendingRevisions.Count, LastSuccessAt: _binding.LastSuccessfulSyncAt));
                return false;
            }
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
            UpdateStatusLocked(new SyncStatusSnapshot(SyncStateKind.Paused, "已取消批量删除并暂停同步", "本地卡片未被删除，请检查冲突或历史", _binding.MaskedAccount, _pendingRevisions.Count, LastSuccessAt: _binding.LastSuccessfulSyncAt));
        }
    }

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

    /// <summary>
    /// 按真实注入时钟格式化最近成功时间（严禁空时间或时钟回拨伪造“刚刚”）。
    /// </summary>
    public static string FormatLastSyncTitle(DateTimeOffset? lastSuccessAt, DateTimeOffset now)
    {
        if (!lastSuccessAt.HasValue) return "等待检查云端";
        var delta = now - lastSuccessAt.Value;
        if (delta < TimeSpan.Zero) return "等待检查云端";
        if (delta < TimeSpan.FromSeconds(60)) return "已同步 · 刚刚";
        if (delta < TimeSpan.FromHours(1)) return $"已同步 · {(int)delta.TotalMinutes} 分钟前";
        if (lastSuccessAt.Value.ToLocalTime().Date == now.ToLocalTime().Date)
            return $"已同步 · {(int)delta.TotalHours} 小时前";
        return $"已同步 · {lastSuccessAt.Value.ToLocalTime():yyyy-MM-dd HH:mm}";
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
                UpdateStatus(new SyncStatusSnapshot(SyncStateKind.RateLimited, $"预计 {retryAt?.ToLocalTime():HH:mm} 后重试", $"待传 {PendingCount} 条", binding.MaskedAccount, PendingCount, RetryAt: retryAt, LastSuccessAt: binding.LastSuccessfulSyncAt));
                return (false, false, "达到请求预算上限");
            }

            var res = await cloud.GetAsync(commitPath, cancellationToken).ConfigureAwait(false);
            if (res.Status == CloudGetStatus.NotFound)
            {
                var gapErr = await CheckCommitGapAsync(cloud, binding.VaultId, nextSeq, cancellationToken).ConfigureAwait(false);
                if (gapErr != null)
                {
                    _lastSyncVerifiedThisSession = false;
                    UpdateStatus(new SyncStatusSnapshot(SyncStateKind.IntegrityError, "同步已暂停，无法核实云端记录", gapErr, binding.MaskedAccount, PendingCount, LastSuccessAt: binding.LastSuccessfulSyncAt));
                    return (false, false, gapErr);
                }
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
                _lastSyncVerifiedThisSession = false;
                UpdateStatus(new SyncStatusSnapshot(SyncStateKind.IntegrityError, "同步已暂停，无法核实云端记录", $"提交 #{nextSeq} 哈希或序号不连续，已停止应用", binding.MaskedAccount, PendingCount, LastSuccessAt: binding.LastSuccessfulSyncAt));
                return (false, false, $"提交 #{nextSeq} 校验失败");
            }

            var revs = new List<SyncRevision>();
            foreach (var packRef in commit.Packs)
            {
                var packPath = SyncCanonical.BuildPackRemotePath(binding.VaultId, packRef.Sha256);
                if (!_budget.TryConsume(out var packRetry))
                {
                    UpdateStatus(new SyncStatusSnapshot(SyncStateKind.RateLimited, "请求受限，稍后继续下载", "", binding.MaskedAccount, PendingCount, RetryAt: packRetry, LastSuccessAt: binding.LastSuccessfulSyncAt));
                    return (false, false, "达到请求预算上限");
                }
                var packRes = await cloud.GetAsync(packPath, cancellationToken).ConfigureAwait(false);
                if (packRes.Status != CloudGetStatus.Found || packRes.Content == null ||
                    packRes.Content.Length != packRef.ByteLength ||
                    !SyncCanonical.VerifySha256(packRes.Content, packRef.Sha256))
                {
                    UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Error, "修订包缺失或损坏", "已保留原内容与游标，未应用残缺批次", binding.MaskedAccount, PendingCount, LastSuccessAt: binding.LastSuccessfulSyncAt));
                    return (false, false, "修订包校验失败");
                }
                var pack = JsonSerializer.Deserialize<SyncPack>(packRes.Content, SyncCanonical.JsonOptions);
                if (pack == null || pack.Schema != SyncProtocolConstants.SchemaVersion || !string.Equals(pack.VaultId, binding.VaultId, StringComparison.Ordinal))
                {
                    UpdateStatus(new SyncStatusSnapshot(SyncStateKind.IntegrityError, "同步已暂停，无法核实云端记录", "修订包协议无效", binding.MaskedAccount, PendingCount, LastSuccessAt: binding.LastSuccessfulSyncAt));
                    return (false, false, "修订包协议无效");
                }
                revs.AddRange(pack.Revisions);
            }

            foreach (var rev in revs)
            {
                if (rev.Card?.AssetRefs == null) continue;
                foreach (var asset in rev.Card.AssetRefs)
                {
                    if (asset.ByteLength > SyncProtocolConstants.MaxAssetBytes)
                        return (false, false, "远端附件超过安全大小上限");
                    var localPath = SyncCanonical.ResolveSafeChildPath(_store.DirectoryPath, SyncCanonical.ValidateSafeRelativeAssetPath(asset.RelativePath));
                    if (File.Exists(localPath))
                    {
                        var existingBytes = await File.ReadAllBytesAsync(localPath, cancellationToken).ConfigureAwait(false);
                        if (existingBytes.Length == asset.ByteLength && SyncCanonical.VerifySha256(existingBytes, asset.Sha256))
                            continue;
                        UpdateStatus(new SyncStatusSnapshot(SyncStateKind.IntegrityError, "本地同名图片内容不匹配", "已停止覆盖并保留原文件", binding.MaskedAccount, PendingCount, LastSuccessAt: binding.LastSuccessfulSyncAt));
                        return (false, false, $"本地同名附件校验不符：{asset.RelativePath}");
                    }

                    var assetRemote = SyncCanonical.BuildAssetRemotePath(binding.VaultId, asset.Sha256);
                    var assetRes = await cloud.GetAsync(assetRemote, cancellationToken).ConfigureAwait(false);
                    if (assetRes.Status != CloudGetStatus.Found || assetRes.Content == null ||
                        assetRes.Content.Length != asset.ByteLength ||
                        !SyncCanonical.VerifySha256(assetRes.Content, asset.Sha256))
                    {
                        UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Error, "图片附件缺失或损坏", "已保留原内容，未应用残缺卡片", binding.MaskedAccount, PendingCount, LastSuccessAt: binding.LastSuccessfulSyncAt));
                        return (false, false, "图片附件缺失或校验失败");
                    }
                    _stagedInboundAssets[asset.RelativePath] = assetRes.Content;
                }
            }

            var removeCount = revs.Count(r => r.Kind is SyncRevisionKind.Remove or SyncRevisionKind.Trash);
            var assessment = SyncMergeEngine.EvaluateMassDelete(removeCount, Math.Max(1, _store.Count), containsEmptyTrash: false);
            if (assessment.RequiresConfirmation && revs.Any(r => !_processedRevisionIds.Contains(r.RevisionId)))
            {
                lock (_gate)
                {
                    _pendingMassDeleteCommit = commit;
                    _pendingMassDeleteRevisions = [.. revs];
                    UpdateStatusLocked(new SyncStatusSnapshot(SyncStateKind.MassDeleteConfirm, "待处理移除", assessment.Reason, binding.MaskedAccount, PendingCount, LastSuccessAt: binding.LastSuccessfulSyncAt));
                }
                return (false, true, assessment.Reason);
            }

            collected.Add((commit, res.Content, [.. revs]));
            expectedPrevHash = SyncCanonical.ComputeSha256Hex(res.Content);
            nextSeq++;
        }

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

    private static async Task<string?> CheckCommitGapAsync(ICloudNoteStore cloud, string vaultId, long missingSeq, CancellationToken cancellationToken, bool v2 = false)
    {
        var prefix = $"{SyncProtocolConstants.RemoteRootPrefix}{vaultId}/" + (v2 ? "v2/" : "");
        var bucket = (missingSeq - 1) / SyncProtocolConstants.CommitsPerBucket;
        var bucketDir = $"{prefix}commits/{bucket:D6}/";
        var list = await cloud.ListDirectoryAsync(bucketDir, cancellationToken).ConfigureAwait(false);
        if (list.Success)
        {
            foreach (var name in list.RelativeNames)
            {
                if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                var stem = Path.GetFileNameWithoutExtension(name);
                if (long.TryParse(stem, out var foundSeq) && foundSeq >= missingSeq)
                    return $"远端存在提交 #{foundSeq}，但缺少前序提交 #{missingSeq}，已停写以防漏数据";
            }
        }
        // 若当前桶已接近尾部，也检查下一桶是否已经存在提交（防止跨 256 分桶缺号）。
        var nextBucketDir = $"{prefix}commits/{bucket + 1:D6}/";
        var nextList = await cloud.ListDirectoryAsync(nextBucketDir, cancellationToken).ConfigureAwait(false);
        if (nextList.Success && nextList.RelativeNames.Length > 0)
            return $"远端存在后续分桶提交，但缺少提交 #{missingSeq}，已停写以防漏数据";
        return null;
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
            foreach (var r in _pendingRevisions)
            {
                if (!string.Equals(r.VaultId, binding.VaultId, StringComparison.Ordinal))
                    return (false, "检测到待发队列中存在非当前云库的修订，已紧急阻止上传");
            }
            toSend = [.. _pendingRevisions];
        }

        foreach (var rev in toSend)
        {
            if (rev.Card?.AssetRefs == null) continue;
            foreach (var asset in rev.Card.AssetRefs)
            {
                var localPath = SyncCanonical.ResolveSafeChildPath(_store.DirectoryPath, SyncCanonical.ValidateSafeRelativeAssetPath(asset.RelativePath));
                if (!File.Exists(localPath))
                    return (false, $"待上传图片丢失：{asset.RelativePath}");
                var bytes = await File.ReadAllBytesAsync(localPath, cancellationToken).ConfigureAwait(false);
                if (bytes.Length != asset.ByteLength || !SyncCanonical.VerifySha256(bytes, asset.Sha256))
                    return (false, $"图片校验失败：{asset.RelativePath}");

                var remoteAsset = SyncCanonical.BuildAssetRemotePath(binding.VaultId, asset.Sha256);
                if (!_budget.TryConsume(out var retryAt))
                    return (false, $"请求预算已满，预计 {retryAt?.ToLocalTime():HH:mm} 重试");

                var putAsset = await cloud.PutImmutableAsync(remoteAsset, bytes, "application/octet-stream", cancellationToken).ConfigureAwait(false);
                if (putAsset.Status is not (CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch))
                    return (false, putAsset.ErrorMessage ?? "图片上传失败");

                var verifyAsset = await cloud.GetAsync(remoteAsset, cancellationToken).ConfigureAwait(false);
                if (verifyAsset.Status != CloudGetStatus.Found || verifyAsset.Content == null ||
                    verifyAsset.Content.Length != bytes.Length ||
                    !SyncCanonical.VerifySha256(verifyAsset.Content, asset.Sha256))
                {
                    return (false, "图片上传后回读校验失败，未发布提交");
                }
            }
        }

        var batchId = Guid.NewGuid().ToString("N");
        var packChunks = new List<byte[]>();
        var packRefs = new List<SyncPackRef>();
        var currentChunk = new List<SyncRevision>();

        foreach (var rev in toSend)
        {
            var singlePackBytes = JsonSerializer.SerializeToUtf8Bytes(
                new SyncPack(SyncProtocolConstants.SchemaVersion, binding.VaultId, batchId, [rev]),
                SyncCanonical.JsonOptions);
            if (singlePackBytes.Length > SyncProtocolConstants.MaxPackBytes)
                return (false, $"单条修订（{rev.EntityId}）超过单包 4 MiB 上限，已保留在本地待发队列");

            var candidate = currentChunk.Concat([rev]).ToArray();
            var candidateBytes = JsonSerializer.SerializeToUtf8Bytes(
                new SyncPack(SyncProtocolConstants.SchemaVersion, binding.VaultId, batchId, candidate),
                SyncCanonical.JsonOptions);
            if (currentChunk.Count > 0 && candidateBytes.Length > SyncProtocolConstants.MaxPackBytes)
            {
                var flushBytes = JsonSerializer.SerializeToUtf8Bytes(
                    new SyncPack(SyncProtocolConstants.SchemaVersion, binding.VaultId, batchId, [.. currentChunk]),
                    SyncCanonical.JsonOptions);
                packChunks.Add(flushBytes);
                packRefs.Add(new SyncPackRef(SyncCanonical.ComputeSha256Hex(flushBytes), flushBytes.Length, currentChunk.Count));
                currentChunk.Clear();
            }
            currentChunk.Add(rev);
        }
        if (currentChunk.Count > 0)
        {
            var flushBytes = JsonSerializer.SerializeToUtf8Bytes(
                new SyncPack(SyncProtocolConstants.SchemaVersion, binding.VaultId, batchId, [.. currentChunk]),
                SyncCanonical.JsonOptions);
            packChunks.Add(flushBytes);
            packRefs.Add(new SyncPackRef(SyncCanonical.ComputeSha256Hex(flushBytes), flushBytes.Length, currentChunk.Count));
        }

        for (var i = 0; i < packChunks.Count; i++)
        {
            var packBytes = packChunks[i];
            var packRef = packRefs[i];
            var remotePack = SyncCanonical.BuildPackRemotePath(binding.VaultId, packRef.Sha256);
            if (!_budget.TryConsume(out var packRetry))
                return (false, $"请求预算已满，预计 {packRetry?.ToLocalTime():HH:mm} 重试");

            UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Uploading, $"正在上传包 {i + 1}/{packChunks.Count}", "", binding.MaskedAccount, toSend.Length, i, packChunks.Count, LastSuccessAt: binding.LastSuccessfulSyncAt));
            var putPack = await cloud.PutImmutableAsync(remotePack, packBytes, "application/json", cancellationToken).ConfigureAwait(false);
            if (putPack.Status is not (CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch))
                return (false, putPack.ErrorMessage ?? "修订包上传失败");

            var verifyPack = await cloud.GetAsync(remotePack, cancellationToken).ConfigureAwait(false);
            if (verifyPack.Status != CloudGetStatus.Found || verifyPack.Content == null ||
                verifyPack.Content.Length != packBytes.Length ||
                !SyncCanonical.VerifySha256(verifyPack.Content, packRef.Sha256))
            {
                return (false, "修订包上传后回读校验失败，未发布提交");
            }
        }

        var batchDigest = SyncCanonical.ComputeBatchDigest(packRefs);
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
                [.. packRefs],
                batchDigest,
                _time.GetUtcNow());
            var commitBytes = JsonSerializer.SerializeToUtf8Bytes(commit, SyncCanonical.JsonOptions);
            if (commitBytes.Length > SyncProtocolConstants.MaxCommitBytes)
                return (false, "单次提交记录超过 512 KiB 上限");

            var commitPath = SyncCanonical.BuildCommitRemotePath(binding.VaultId, nextSeq);
            if (!_budget.TryConsume(out var commitRetry))
                return (false, $"请求预算已满，预计 {commitRetry?.ToLocalTime():HH:mm} 重试");

            var putCommit = await cloud.PutImmutableAsync(commitPath, commitBytes, "application/json", cancellationToken).ConfigureAwait(false);
            if (putCommit.Status is CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch)
            {
                var verify = await cloud.GetAsync(commitPath, cancellationToken).ConfigureAwait(false);
                if (verify.Status == CloudGetStatus.Found && verify.Content != null &&
                    SyncCanonical.VerifySha256(verify.Content, SyncCanonical.ComputeSha256Hex(commitBytes)))
                {
                    MarkSentCommitted(toSend, nextSeq, SyncCanonical.ComputeSha256Hex(verify.Content), epoch);
                    return (true, "上传成功");
                }
            }
            else if (putCommit.Status == CloudPutStatus.ConflictDifferent)
            {
                var winnerPull = await PullNewCommitsAsync(cloud, currentBinding, epoch, cancellationToken).ConfigureAwait(false);
                if (!winnerPull.Success) return (false, winnerPull.Message);
                await Task.Delay(_jitter.Next(20, 120), cancellationToken).ConfigureAwait(false);
                continue;
            }
            else if (putCommit.Status == CloudPutStatus.NetworkError)
            {
                var probe = await cloud.GetAsync(commitPath, cancellationToken).ConfigureAwait(false);
                if (probe.Status == CloudGetStatus.Found && probe.Content != null &&
                    probe.Content.AsSpan().SequenceEqual(commitBytes))
                {
                    MarkSentCommitted(toSend, nextSeq, SyncCanonical.ComputeSha256Hex(probe.Content), epoch);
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

    private void MarkSentCommitted(SyncRevision[] sent, long seq, string commitHash, long epoch)
    {
        lock (_gate)
        {
            if (_sessionEpoch != epoch || _binding == null) return;
            foreach (var rev in sent)
            {
                _processedRevisionIds.Add(rev.RevisionId);
                _pendingRevisions.RemoveAll(p => string.Equals(p.RevisionId, rev.RevisionId, StringComparison.Ordinal));
            }
            _binding = _binding with
            {
                VerifiedCursorSeq = seq,
                VerifiedLastCommitHash = commitHash
            };
            SaveStateLocked();
        }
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
        CloudLayout? layout;
        try { layout = await CloudLayout.ReadAsync(cloud, vaultId, cancellationToken).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException)
        {
            return (false, startSeq, startPrevHash, e.Message);
        }
        var revisions = new List<SyncRevision>();
        var seq = startSeq + 1;
        var prevHash = startPrevHash;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var res = await CloudLayout.ReadOptionalAsync(cloud, layout?.CommitPath(seq) ?? SyncCanonical.BuildCommitRemotePath(vaultId, seq), cancellationToken).ConfigureAwait(false);
            if (res.Status == CloudGetStatus.NotFound)
            {
                if (layout != null && seq <= layout.LegacyTail) return (false, seq - 1, prevHash, "云端旧提交缺失");
                var gapErr = await CheckCommitGapAsync(cloud, vaultId, seq, cancellationToken, layout != null).ConfigureAwait(false);
                if (gapErr != null)
                    return (false, seq - 1, prevHash, gapErr);
                break;
            }
            if (res.Status != CloudGetStatus.Found || res.Content == null)
                return (false, seq - 1, prevHash, res.ErrorMessage ?? $"读取提交 #{seq} 失败");

            // 若中断发生在锁定旧槽后、发布 ready 前，读到已冻结的尾部供确认后续迁。
            if (layout == null && CloudLayout.IsBarrier(res.Content)) break;
            var commit = JsonSerializer.Deserialize<SyncCommit>(res.Content, SyncCanonical.JsonOptions);
            if (commit == null || commit.Seq != seq || !string.Equals(commit.PrevCommitHash, prevHash, StringComparison.OrdinalIgnoreCase))
                return (false, seq - 1, prevHash, $"提交 #{seq} 链校验失败");

            foreach (var original in commit.Packs)
            {
                var p = layout?.Resolve(original) ?? original;
                var pRes = await cloud.GetAsync(SyncCanonical.BuildPackRemotePath(vaultId, p.Sha256), cancellationToken).ConfigureAwait(false);
                if (pRes.Status != CloudGetStatus.Found || pRes.Content == null || !SyncCanonical.VerifySha256(pRes.Content, p.Sha256))
                    return (false, seq - 1, prevHash, "修订包缺失或校验失败");
                var pack = JsonSerializer.Deserialize<SyncPack>(pRes.Content, SyncCanonical.JsonOptions);
                if (pack == null) return (false, seq - 1, prevHash, "修订包解析失败");
                revisions.AddRange(pack.Revisions);
            }
            prevHash = SyncCanonical.ComputeSha256Hex(res.Content);
            seq++;
        }
        // 预览只需要各分支当前版本。已删除的历史正文可能已经不存在。
        var parents = revisions.SelectMany(r => r.ParentIds).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in revisions)
        {
            var rev = entry;
            if (entry.EntityType == SyncEntityType.Card && entry.Card == null && entry.Kind != SyncRevisionKind.Remove)
            {
                if (parents.Contains(entry.RevisionId)) continue;
                var obj = await cloud.GetAsync(SyncCanonical.BuildCardRevisionRemotePath(vaultId, entry.EntityId, entry.RevisionId), cancellationToken).ConfigureAwait(false);
                if (obj.Status != CloudGetStatus.Found || obj.Content == null)
                    return (false, seq - 1, prevHash, "单卡内容暂不可读，未完成预览");
                rev = JsonSerializer.Deserialize<SyncRevision>(obj.Content, SyncCanonical.JsonOptions)!;
                if (!CloudLayout.MatchesPointer(entry, rev)) return (false, seq - 1, prevHash, "单卡内容校验失败");
            }
            if (!parents.Contains(entry.RevisionId)) engine.TryAddRevision(rev, out _);
            collectRevisions?.Add(rev);
        }
        return (true, seq - 1, prevHash, null);
    }

    private SyncPreviewReport UnknownPreview(
        string masked,
        string accountFp,
        int localActive,
        int localTrash,
        long localImageBytes,
        long localSeq,
        List<string> blockers,
        List<string> warnings,
        bool remoteVaultExists = false,
        string? remoteVaultId = null) =>
        new(
            IsComplete: false,
            RemoteVaultExists: remoteVaultExists,
            RemoteVaultId: remoteVaultId,
            MaskedAccount: masked,
            LocalActiveCount: localActive,
            LocalTrashCount: localTrash,
            LocalImageBytes: localImageBytes,
            RemoteActiveCount: 0,
            RemoteTrashCount: 0,
            RemoteImageBytes: 0,
            EstimatedUploadCount: 0,
            EstimatedDownloadCount: 0,
            IdenticalCount: 0,
            PossibleConflictCount: 0,
            VersionsToKeep: 0,
            TriggersMassDeleteGuard: false,
            Blockers: [.. blockers],
            Warnings: [.. warnings],
            CapturedLocalSeq: localSeq,
            CapturedRemoteSeq: 0,
            CapturedRemoteLastHash: "",
            CapturedAccountFingerprint: accountFp,
            RemoteStateUnknown: true);

    private NoteCard[] CollectAllLocalCards() =>
        _store.Query(new NoteQuery(Filter: NoteFilterKind.All))
            .Concat(_store.Query(new NoteQuery(Filter: NoteFilterKind.Archived)))
            .Concat(_store.Query(new NoteQuery(Filter: NoteFilterKind.Trash)))
            .DistinctBy(c => c.Id)
            .ToArray();

    private bool HasExistingBindingForAccount(string accountFingerprint)
    {
        lock (_gate)
        {
            if (_binding != null && string.Equals(_binding.AccountFingerprint, accountFingerprint, StringComparison.Ordinal))
                return true;
            var scoped = Path.Combine(_syncDir, $"state.{accountFingerprint[..16]}.json");
            return File.Exists(scoped);
        }
    }

    public bool CanImportLocalCards(string account) =>
        !HasOtherAccountBinding(SyncCanonical.ComputeAccountFingerprint(account));

    private bool HasOtherAccountBinding(string accountFingerprint)
    {
        lock (_gate)
        {
            if (_binding != null && !string.Equals(_binding.AccountFingerprint, accountFingerprint, StringComparison.Ordinal))
                return true;
            if (!Directory.Exists(_syncDir)) return false;
            var selfName = $"state.{accountFingerprint[..16]}.json";
            return Directory.EnumerateFiles(_syncDir, "state.*.json")
                .Select(Path.GetFileName)
                .Any(name => !string.Equals(name, selfName, StringComparison.OrdinalIgnoreCase));
        }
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
                _ = new LocalNoteHistoryStore(_store.DirectoryPath).TryDeleteCardHistory(rev.EntityId, out _);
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
            return new SyncStatusSnapshot(SyncStateKind.Idle, $"本机已保存，{_pendingRevisions.Count} 条待上传", "联网后自动上传", _binding.MaskedAccount, _pendingRevisions.Count, LastSuccessAt: _binding.LastSuccessfulSyncAt, BackupDirectory: _backupRootDirectory);

        if (!_lastSyncVerifiedThisSession)
            return new SyncStatusSnapshot(SyncStateKind.Idle, "等待检查云端", _binding.LastSuccessfulSyncAt.HasValue ? $"上次成功：{_binding.LastSuccessfulSyncAt.Value.ToLocalTime():yyyy-MM-dd HH:mm}" : "尚未完成本轮云端核对", _binding.MaskedAccount, 0, LastSuccessAt: _binding.LastSuccessfulSyncAt, BackupDirectory: _backupRootDirectory);

        return new SyncStatusSnapshot(
            SyncStateKind.Synced,
            FormatLastSyncTitle(_binding.LastSuccessfulSyncAt, _time.GetUtcNow()),
            "",
            _binding.MaskedAccount,
            0,
            LastSuccessAt: _binding.LastSuccessfulSyncAt,
            BackupDirectory: _backupRootDirectory);
    }

    private static SyncStatusSnapshot ComputeFailureStatus(CloudGetStatus status, SyncLocalBinding binding, DateTimeOffset? retryAt, string? msg) => status switch
    {
        CloudGetStatus.AuthError => new SyncStatusSnapshot(SyncStateKind.AuthError, "请更新坚果云应用密码", "本地速记已保留，更新同账号凭据后继续", binding.MaskedAccount, LastSuccessAt: binding.LastSuccessfulSyncAt),
        CloudGetStatus.RateLimited => new SyncStatusSnapshot(SyncStateKind.RateLimited, $"预计 {retryAt?.ToLocalTime():HH:mm} 后重试", msg ?? "", binding.MaskedAccount, RetryAt: retryAt, LastSuccessAt: binding.LastSuccessfulSyncAt),
        CloudGetStatus.NetworkError => new SyncStatusSnapshot(SyncStateKind.Offline, "网络恢复后继续", msg ?? "", binding.MaskedAccount, LastSuccessAt: binding.LastSuccessfulSyncAt),
        _ => new SyncStatusSnapshot(SyncStateKind.Error, "这次同步未完成，已保留原内容", msg ?? "", binding.MaskedAccount, LastSuccessAt: binding.LastSuccessfulSyncAt)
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
                _suppressAutoReconcileForAccountSwitch = _binding.SuppressAutoImport;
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
        WriteStateFileLocked(_statePath);
    }

    private void SaveAccountScopedStateLocked(string accountFingerprint)
    {
        if (string.IsNullOrWhiteSpace(accountFingerprint) || accountFingerprint.Length < 16) return;
        var scoped = Path.Combine(_syncDir, $"state.{accountFingerprint[..16]}.json");
        WriteStateFileLocked(scoped);
    }

    private void WriteStateFileLocked(string path)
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
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(state, SyncCanonical.JsonOptions));
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
