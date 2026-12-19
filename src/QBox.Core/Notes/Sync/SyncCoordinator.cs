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
/// 任何网络异常/限流/缺号/哈希不符/跨账号不匹配均停写并保留本地与远端历史。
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
            if (_binding != null && cloud != null)
            {
                _store.SyncProtectionEnabled = true;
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

        // 先按固定白名单逐级只读探测祖先集合（避免直接 GET 深层不存在文件触发 HTTP 409）。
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
                // 若已有同账号绑定却发现祖先目录缺失，禁止当作新空库！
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
                blockers.Add("账号或应用密码无效，请检查是否误填了坚果云登录密码");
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
                CapturedRemoteLastHash: "",
                CapturedAccountFingerprint: accountFp,
                RemoteStateUnknown: false);
        }

        // v1 已存在且确认为目录：只读检查 vault.json。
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
            // 仅在直接父目录可读、完整未截断且完全为空时才允许新库预览。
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
                CapturedRemoteLastHash: "",
                CapturedAccountFingerprint: accountFp,
                RemoteStateUnknown: false);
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
            return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
        }

        if (manifest == null || manifest.Schema != SyncProtocolConstants.SchemaVersion || !SyncCanonical.IsValidId(manifest.VaultId))
        {
            blockers.Add("云端同步库协议版本不兼容（未知协议版本），已进入只读保护");
            return UnknownPreview(masked, accountFp, localActive, localTrash, health.TotalAssetBytes, localSeq, blockers, warnings);
        }

        // 使用独立只读引擎读取远端提交并严格检查是否存在缺号。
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
            CapturedRemoteLastHash: remoteLastHash,
            CapturedAccountFingerprint: accountFp,
            RemoteStateUnknown: false);
    }

    /// <summary>
    /// 用户确认预览后执行：一致性备份 -> 复核账号/本地/远端未发生变化 -> 原子创建/绑定 vault -> 导入存量修订 -> 首轮同步。
    /// 初始化失败时自动回滚内存启用状态，确保 IsEnabled 为 false。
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

        var accountFp = SyncCanonical.ComputeAccountFingerprint(account);
        if (!confirmedPreview.IsComplete || confirmedPreview.RemoteStateUnknown)
            return (false, "预览不完整或云端状态未知，已禁止开启同步", null);

        if (!string.IsNullOrEmpty(confirmedPreview.CapturedAccountFingerprint) &&
            !string.Equals(confirmedPreview.CapturedAccountFingerprint, accountFp, StringComparison.Ordinal))
        {
            return (false, "确认时账号与预览账号不一致，请重新点击“连接并预览”", null);
        }

        if (Interlocked.Read(ref _localMutationSeq) != confirmedPreview.CapturedLocalSeq)
            return (false, "预览后本地速记已发生修改，请重新点击“连接并预览”确认", null);

        // 确认前再次只读复核远端水位与哈希，防止预览期间另一端写入被静默绕过。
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
                return (false, $"预览后云端内容已发生变化，请重新查看预览并确认后再启用同步（{detail}）", null);
            }
        }

        UpdateStatus(new SyncStatusSnapshot(SyncStateKind.BackingUp, "正在创建本地备份…", "开启同步前先验证本地一致性备份", confirmedPreview.MaskedAccount));
        var backup = BackupVerifier.CreateAndVerifyBackup(_store.DirectoryPath, _backupRootDirectory, "pre-sync", isProtected: true, _time);
        if (!backup.Success)
        {
            UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Error, "备份失败，未开启同步", backup.ErrorMessage ?? "无法创建一致性备份", confirmedPreview.MaskedAccount));
            return (false, backup.ErrorMessage ?? "备份失败，已停止启用同步", backup);
        }

        // 确保根前缀目录存在，并严格检查返回值。
        var ensureRoot = await cloud.EnsureCollectionAsync(SyncProtocolConstants.RemoteRootPrefix, cancellationToken).ConfigureAwait(false);
        if (ensureRoot.Status is not (CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch))
        {
            UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Error, "无法创建云端同步目录", ensureRoot.ErrorMessage ?? "请检查坚果云权限或网络", confirmedPreview.MaskedAccount));
            return (false, ensureRoot.ErrorMessage ?? "无法创建云端同步目录", backup);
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
                return (false, "检测到另一台设备刚刚创建了同步库，请重新点击“连接并预览”以加入同一云库", backup);
            if (putVault.Status is not (CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch))
                return (false, putVault.ErrorMessage ?? "创建远端同步库标识失败", backup);

            // 回读核实 vault.json。
            var readVault = await cloud.GetAsync(vaultPath, cancellationToken).ConfigureAwait(false);
            if (readVault.Status != CloudGetStatus.Found || readVault.Content == null ||
                !SyncCanonical.VerifySha256(readVault.Content, SyncCanonical.ComputeSha256Hex(manifestBytes)))
            {
                return (false, "新建云端 vault.json 回读校验失败", backup);
            }
            vaultHash = SyncCanonical.ComputeSha256Hex(readVault.Content);
        }
        else
        {
            vaultId = confirmedPreview.RemoteVaultId!;
            var vaultRes = await cloud.GetAsync(SyncProtocolConstants.RemoteRootPrefix + SyncProtocolConstants.VaultManifestFileName, cancellationToken).ConfigureAwait(false);
            if (vaultRes.Status != CloudGetStatus.Found || vaultRes.Content == null)
                return (false, "无法再次核实远端 vault.json", backup);
            vaultHash = SyncCanonical.ComputeSha256Hex(vaultRes.Content);
        }

        // 切换为新账号/新云库绑定时严格隔离旧账号的内存队列与状态。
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
            Interlocked.Increment(ref _sessionEpoch));

        lock (_gate)
        {
            // 若原绑定属于不同账号或不同库，先封存原状态并清空内存队列，严禁把旧队列或旧 vaultId 带入新账号！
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
            _store.SyncProtectionEnabled = true;
            SaveStateLocked();
        }

        // 导入现有本地卡片为初始待发修订（不上传整份本机备份或草稿）。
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

    /// <summary>
    /// 从历史修订恢复为一张新卡片（默认安全恢复方式，校验附件存在并生成新修订）。
    /// </summary>
    public (bool Success, string Message, NoteCard? Card) RestoreRevisionAsNewCard(SyncRevision revision)
    {
        ArgumentNullException.ThrowIfNull(revision);
        if (revision.EntityType != SyncEntityType.Card || revision.Card == null)
            return (false, "该修订不包含可恢复的卡片正文", null);

        var card = _store.Create(
            revision.Card.Content,
            $"{revision.Card.SourceTitle}（历史恢复）",
            revision.Card.Attachments,
            isPinned: false);
        RecordLocalCardChange(card, SyncRevisionKind.Put, []);
        return (true, "已从历史版本恢复为新卡片", card);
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
    /// 执行单飞同步循环（拉取 -> 校验 -> 暂存 -> 应用 -> 拆包上传并回读确认 -> 再拉至稳定水位）。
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
    /// 断开连接：仅停止此电脑同步，按账号指纹封存原队列与绑定记录，清空当前活动会话防止串号。
    /// </summary>
    public void Disconnect()
    {
        lock (_gate)
        {
            _sessionEpoch++;
            _cloud = null;
            if (_binding != null)
            {
                _binding = _binding with { IsPaused = true, SessionEpoch = _sessionEpoch };
                SaveAccountScopedStateLocked(_binding.AccountFingerprint);
                SaveStateLocked();
            }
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
            var backup = BackupVerifier.CreateAndVerifyBackup(_store.DirectoryPath, _backupRootDirectory, "pre-mass-delete-apply", isProtected: true, _time);
            if (!backup.Success)
            {
                UpdateStatusLocked(new SyncStatusSnapshot(SyncStateKind.Error, "批量删除前备份失败，已停止应用", backup.ErrorMessage ?? "未执行删除", _binding.MaskedAccount, _pendingRevisions.Count));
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
                // 核实没有中间缺号：检查同桶目录是否存在更高序号提交。
                var gapErr = await CheckCommitGapAsync(cloud, binding.VaultId, nextSeq, cancellationToken).ConfigureAwait(false);
                if (gapErr != null)
                {
                    UpdateStatus(new SyncStatusSnapshot(SyncStateKind.IntegrityError, "检测到云端提交缺号", gapErr, binding.MaskedAccount, PendingCount));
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
                UpdateStatus(new SyncStatusSnapshot(SyncStateKind.IntegrityError, "远端提交链校验失败", $"提交 #{nextSeq} 哈希或序号不连续，已停止应用", binding.MaskedAccount, PendingCount));
                return (false, false, $"提交 #{nextSeq} 校验失败");
            }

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

            // 下载或核验缺失附件：已有同名文件必须校验长度与完整 SHA-256，不符则阻断。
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
                        UpdateStatus(new SyncStatusSnapshot(SyncStateKind.IntegrityError, "本地同名图片内容不匹配", "已停止覆盖并保留原文件", binding.MaskedAccount, PendingCount));
                        return (false, false, $"本地同名附件校验不符：{asset.RelativePath}");
                    }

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

    /// <summary>
    /// 当指定提交序号返回 404 时，检查同桶目录中是否存在更高序号的提交（用于捕获缺号/回滚）。
    /// </summary>
    private static async Task<string?> CheckCommitGapAsync(ICloudNoteStore cloud, string vaultId, long missingSeq, CancellationToken cancellationToken)
    {
        var bucket = (missingSeq - 1) / SyncProtocolConstants.CommitsPerBucket;
        var bucketDir = $"{SyncProtocolConstants.RemoteRootPrefix}{vaultId}/commits/{bucket:D6}/";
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
            // 严格核对每条待发修订均属于当前目标库，严禁跨账号/跨库串发！
            foreach (var r in _pendingRevisions)
            {
                if (!string.Equals(r.VaultId, binding.VaultId, StringComparison.Ordinal))
                    return (false, "检测到待发队列中存在非当前云库的修订，已紧急阻止上传");
            }
            toSend = [.. _pendingRevisions];
        }

        // 1. 上传缺失图片资源并完整回读校验。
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

                // 回读确认字节与完整 SHA-256。
                var verifyAsset = await cloud.GetAsync(remoteAsset, cancellationToken).ConfigureAwait(false);
                if (verifyAsset.Status != CloudGetStatus.Found || verifyAsset.Content == null ||
                    verifyAsset.Content.Length != bytes.Length ||
                    !SyncCanonical.VerifySha256(verifyAsset.Content, asset.Sha256))
                {
                    return (false, "图片上传后回读校验失败，未发布提交");
                }
            }
        }

        // 2. 按实际序列化字节长度自动拆分为多个 <= 4 MiB 的修订包。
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

        // 上传全部修订包并逐个回读校验。
        for (var i = 0; i < packChunks.Count; i++)
        {
            var packBytes = packChunks[i];
            var packRef = packRefs[i];
            var remotePack = SyncCanonical.BuildPackRemotePath(binding.VaultId, packRef.Sha256);
            if (!_budget.TryConsume(out var packRetry))
                return (false, $"请求预算已满，预计 {packRetry?.ToLocalTime():HH:mm} 重试");

            UpdateStatus(new SyncStatusSnapshot(SyncStateKind.Uploading, $"本机已保存 · 正在上传包 {i + 1}/{packChunks.Count}", "", binding.MaskedAccount, toSend.Length, i, packChunks.Count));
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

        // 3. 原子竞争下一提交序号。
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
            foreach (var rev in sent)
            {
                _processedRevisionIds.Add(rev.RevisionId);
                _pendingRevisions.RemoveAll(p => string.Equals(p.RevisionId, rev.RevisionId, StringComparison.Ordinal));
            }
            if (_binding != null && _sessionEpoch == epoch)
            {
                _binding = _binding with
                {
                    VerifiedCursorSeq = seq,
                    VerifiedLastCommitHash = commitHash
                };
            }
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
        var seq = startSeq + 1;
        var prevHash = startPrevHash;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var res = await cloud.GetAsync(SyncCanonical.BuildCommitRemotePath(vaultId, seq), cancellationToken).ConfigureAwait(false);
            if (res.Status == CloudGetStatus.NotFound)
            {
                var gapErr = await CheckCommitGapAsync(cloud, vaultId, seq, cancellationToken).ConfigureAwait(false);
                if (gapErr != null)
                    return (false, seq - 1, prevHash, gapErr);
                break;
            }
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
