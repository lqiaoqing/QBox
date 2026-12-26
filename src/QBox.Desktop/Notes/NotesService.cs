using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QBox.Core.Notes;
using QBox.Core.Notes.Sync;
using QBox.Notes.Storage;
using QBox.Windows.Clipboard;
using QBox.Windows.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// 速记桌面服务：协调 NotesStore 持久化、400ms 防抖草稿（文本+附件）、原图贴图展示、纯文本回贴、坚果云同步接入与变更通知。
/// </summary>
internal sealed class NotesService
{
    private readonly Dispatcher _dispatcher;
    private readonly Action<Exception> _log;
    private readonly Action<NoteCard> _pinCardToScreen;
    private readonly Action<BitmapSource> _pinImageToScreen;
    private readonly Func<nint, Task<string?>> _grabSelectionAsync;
    private readonly DispatcherTimer _draftTimer;
    private NotesStore _store;
    private SqliteNoteLibrary? _sqlite;
    private SqliteSyncEngine? _sqliteSync;
    private ICloudNoteStore? _sqliteCloud;
    private CancellationTokenSource? _sqliteRound;
    private string? _syncAccount;
    private SyncStatusSnapshot _sqliteSyncStatus = SyncStatusSnapshot.Disabled;
    private bool _sqliteBlocked;
    private SyncCoordinator? _sync;
    private StoreWriteLock? _writeLock;
    private string? _writeLockError;
    private string _syncBackupDirectory = "";
    private bool _enableSyntheticSqlite;
    private readonly Dictionary<(string Path, int Width, DateTime Stamp), WeakReference<BitmapImage>> _thumbnails = new();
    // 两个窗口可同时修改同一张卡片，按目录和入口隔离未提交的内容。
    internal sealed record EditDraft(NoteCard Original, NoteDraft Draft, string[]? BaseTipRevisionIds = null);
    private readonly Dictionary<(string Directory, bool Compact, string Id), EditDraft> _edits = new();
    public EditDraft? GetEdit(bool compact, string id) => _edits.GetValueOrDefault((StorageDirectory, compact, id));
    public void RememberEdit(bool compact, NoteCard original, NoteDraft draft) =>
        _edits[(StorageDirectory, compact, original.Id)] = new(original, draft, _sync?.GetCurrentTipIds(original.Id));
    public void ForgetEdit(bool compact, string id) => _edits.Remove((StorageDirectory, compact, id));

    private NoteDraft _draft = NoteDraft.Empty;
    private bool _draftDirty;
    private string? _loadWarning;

    public NotesService(
        string storageDirectory,
        Dispatcher dispatcher,
        Action<Exception> log,
        string? legacySettingsDraft,
        Action<NoteCard> pinCardToScreen,
        Action<BitmapSource> pinImageToScreen,
        Func<nint, Task<string?>> grabSelectionAsync,
        bool enableSyntheticSqlite = false)
    {
        _dispatcher = dispatcher;
        _log = log;
        _pinCardToScreen = pinCardToScreen;
        _pinImageToScreen = pinImageToScreen;
        _grabSelectionAsync = grabSelectionAsync;
        _enableSyntheticSqlite = enableSyntheticSqlite;
        _draftTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(400) };
        _draftTimer.Tick += (_, _) => FlushDraft();
        _store = new NotesStore(storageDirectory);
        if (ShouldUseSqlite(storageDirectory, enableSyntheticSqlite))
            OpenSqliteLibrary(storageDirectory);
        else
            LoadStore(legacySettingsDraft);
    }

    public static bool ShouldUseSqlite(string directory, bool enableSyntheticSqlite = false) =>
        enableSyntheticSqlite ||
        File.Exists(Path.Combine(directory, "notes.db")) ||
        File.Exists(Path.Combine(directory, "library.marker"));

    public bool IsSqliteActive => _sqlite != null;
    public bool IsSqliteBlocked => _sqliteBlocked;
    public string ActiveBackendType => _sqlite != null ? "SqliteNoteLibrary" : (_sqliteBlocked ? "SqliteUnavailable" : "NotesStore");
    internal SqliteNoteLibrary? ActiveSqliteLibrary => _sqlite;

    private void EnsureWritable()
    {
        if (_sqliteBlocked)
            throw new InvalidOperationException(_loadWarning ?? "速记库当前处于只读保护状态（锁被占用、数据库缺失或损坏），已禁止写入。");
    }

    private void OpenSqliteLibrary(string storageDirectory)
    {
        var full = Path.GetFullPath(storageDirectory);
        Directory.CreateDirectory(full);
        _sqliteBlocked = true;

        // 打开 SQLite 库之前必须先取得独占目录写锁。
        _writeLock?.Dispose();
        _writeLock = StoreWriteLock.TryAcquire(full, out _writeLockError);
        if (_writeLock == null && !string.IsNullOrEmpty(_writeLockError))
        {
            _loadWarning = _writeLockError;
            _sqlite = null;
            return;
        }
        try
        {
            var markerExists = File.Exists(Path.Combine(full, "library.marker"));
            var dbExists = File.Exists(Path.Combine(full, "notes.db"));
            if (markerExists && !dbExists)
                throw new InvalidDataException("检测到库身份标记但 notes.db 缺失，已阻止创建空库掩盖数据丢失。");

            // 第一阶段隔离开关禁止在非空旧速记目录上直接新建空 SQLite 库。
            if (!dbExists && !markerExists && _enableSyntheticSqlite)
            {
                var hasLegacyIndex = File.Exists(Path.Combine(full, "index.json"));
                var hasLegacyCards = Directory.Exists(Path.Combine(full, "cards")) && Directory.EnumerateFiles(Path.Combine(full, "cards"), "*.md").Any();
                var hasLegacyAssets = Directory.Exists(Path.Combine(full, "assets")) && Directory.EnumerateFiles(Path.Combine(full, "assets")).Any();
                if (hasLegacyIndex || hasLegacyCards || hasLegacyAssets)
                    throw new InvalidDataException("拒绝在非空旧速记目录上直接启用第一阶段合成 SQLite 模式，请使用独立空测试目录。");
            }

            NoteLibraryIdentity? createIdentity = null;
            if (!dbExists && _enableSyntheticSqlite)
            {
                createIdentity = new NoteLibraryIdentity(
                    "stage1-" + Guid.NewGuid().ToString("N")[..12],
                    SyncCanonical.ComputeAccountFingerprint("stage1@local.invalid"),
                    "st***@local.invalid",
                    "vault-stage1-local",
                    "dev-stage1",
                    "验收测试机",
                    0,
                    SqliteNoteLibrary.CurrentSchemaVersion,
                    true,
                    DateTimeOffset.UtcNow);
            }

            _sqlite = new SqliteNoteLibrary(full, createIdentity);
            _sqliteBlocked = false;
            _draft = _sqlite.LoadDraft();
            _loadWarning = null;
        }
        catch (Exception error)
        {
            _log(error);
            _sqlite?.Dispose();
            _sqlite = null;
            _sqliteBlocked = true;
            _loadWarning = $"SQLite 速记库无法打开，已进入只读保护：{error.Message}";
        }
    }

    public event Action? Changed;
    public event Action? LocalChanged;
    public event Action<object?>? DraftChanged;
    public event Action<SyncStatusSnapshot>? SyncStatusChanged;

    public string StorageDirectory => _store.DirectoryPath;

    private LocalNoteHistoryStore LocalHistory => new(StorageDirectory);

    public IReadOnlyList<NoteLocalRevision> GetLocalCardRevisions(string cardId)
    {
        if (string.IsNullOrWhiteSpace(cardId)) return [];
        var exists = _sqlite != null ? _sqlite.GetById(cardId) != null : _store.GetById(cardId) != null;
        if (!exists || LocalHistory.IsPendingPurge(cardId)) return [];
        return LocalHistory.GetRevisions(cardId);
    }

    /// <summary>
    /// 从离线本地修订恢复为新卡，保留当前版本不变，并在附件缺失时明确提示数量。
    /// 若源卡已永久删除或处于待清理状态，则拒绝恢复。
    /// </summary>
    public NoteCard? RestoreLocalRevisionAsNewCard(string cardId, string revisionId, out string message)
    {
        var exists = _sqlite != null ? _sqlite.GetById(cardId) != null : _store.GetById(cardId) != null;
        if (!exists || LocalHistory.IsPendingPurge(cardId))
        {
            message = "该卡片已永久删除，无法从历史恢复。";
            return null;
        }
        var rev = LocalHistory.GetRevisions(cardId).FirstOrDefault(r => r.RevisionId == revisionId);
        if (rev == null)
        {
            message = "未找到对应的本地历史修订。";
            return null;
        }
        var existingAtt = new List<string>();
        var missingCount = 0;
        foreach (var rel in rev.Attachments)
        {
            var full = Path.Combine(StorageDirectory, rel.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full)) existingAtt.Add(rel);
            else missingCount++;
        }
        var created = Create(rev.Content, "从本地历史恢复", existingAtt);
        message = missingCount > 0
            ? $"已恢复为新卡（有 {missingCount} 个历史附件文件缺失，已跳过）。"
            : "已从本地历史恢复为新卡，原当前版本未受影响。";
        return created;
    }
    public string? LoadWarning => _loadWarning;
    public NoteDraft CurrentDraft => _draft;
    public SyncCoordinator? SyncCoordinator => _sync;
    public SqliteSyncEngine? SqliteSyncEngine => _sqliteSync;
    internal bool UpgradePending { get; private set; }
    public bool IsSyncEnabled => _sync?.IsEnabled == true || (_sqliteSync != null && _sqliteCloud != null);
    public string? WriteLockError => _writeLockError;
    public SyncStatusSnapshot SyncStatus => _sqlite != null ? _sqliteSyncStatus : (_sync?.Status ?? SyncStatusSnapshot.Disabled);

    public void ConfigureSync(string backupRootDirectory, ICloudNoteStore? cloudClient = null, string? account = null)
    {
        _sqliteRound?.Cancel();
        if (!ReferenceEquals(_sqliteCloud, cloudClient)) (_sqliteCloud as IDisposable)?.Dispose();
        _syncAccount = account;
        UpgradePending = false;
        _syncBackupDirectory = Path.GetFullPath(backupRootDirectory);
        // SQLite 不可用或已打开时，严禁构建旧 JSON SyncCoordinator 接管！
        if (_sqliteBlocked)
        {
            _sync = null;
            _sqliteSync = null;
            _sqliteCloud = null;
            _sqliteSyncStatus = new SyncStatusSnapshot(SyncStateKind.Error, "速记库处于只读保护状态", _loadWarning ?? "已禁止写入与同步");
            SyncStatusChanged?.Invoke(_sqliteSyncStatus);
            return;
        }
        if (_sqlite != null)
        {
            _sync = null;
            _sqliteCloud = cloudClient;
            _sqliteSync ??= new SqliteSyncEngine(_sqlite);
            var cp = _sqlite.GetCheckpoint();
            var pending = _sqlite.GetPendingOutbox().Length;
            var conflicts = _sqlite.GetOpenConflicts().Length;
            var issues = _sqlite.GetOpenIntegrityIssues().Length;
            if (issues > 0)
            {
                _sqliteSyncStatus = new SyncStatusSnapshot(SyncStateKind.IntegrityError, "无法核实云端，已暂停上传", $"存在 {issues} 项完整性异常", _sqlite.Identity.MaskedAccount, pending, LastSuccessAt: cp.LastVerifiedAt);
            }
            else if (conflicts > 0)
            {
                _sqliteSyncStatus = new SyncStatusSnapshot(SyncStateKind.ConflictPending, $"{conflicts} 条需要确认", "存在并发编辑或删除冲突", _sqlite.Identity.MaskedAccount, pending, ConflictCount: conflicts, LastSuccessAt: cp.LastVerifiedAt);
            }
            else if (cloudClient != null)
            {
                _sqliteSyncStatus = pending > 0
                    ? new SyncStatusSnapshot(SyncStateKind.Uploading, $"已保存到本机，{pending} 条待上传", "已接入 SQLite 同步引擎", _sqlite.Identity.MaskedAccount, pending, LastSuccessAt: cp.LastVerifiedAt)
                    : new SyncStatusSnapshot(SyncStateKind.Checking, "等待检查云端", "已接入 SQLite 同步引擎", _sqlite.Identity.MaskedAccount, 0, LastSuccessAt: cp.LastVerifiedAt);
            }
            else
            {
                _sqliteSyncStatus = new SyncStatusSnapshot(SyncStateKind.Paused, "已保存到本机，等待同步", "SQLite 同步引擎已就绪（尚未连接云端）", _sqlite.Identity.MaskedAccount, pending, LastSuccessAt: cp.LastVerifiedAt);
            }
            SyncStatusChanged?.Invoke(_sqliteSyncStatus);
            return;
        }
        _writeLock?.Dispose();
        _writeLock = StoreWriteLock.TryAcquire(_store.DirectoryPath, out _writeLockError);
        if (_writeLock == null && !string.IsNullOrEmpty(_writeLockError))
        {
            _loadWarning = _writeLockError;
            _sync = null;
            SyncStatusChanged?.Invoke(new SyncStatusSnapshot(SyncStateKind.Error, "速记目录已被其他进程锁定", _writeLockError));
            return;
        }
        _sync = new SyncCoordinator(_store, _syncBackupDirectory);
        _sync.StatusChanged += OnSyncStatusChanged;
        if (cloudClient != null) _sync.AttachCloudClient(cloudClient);
        SyncStatusChanged?.Invoke(_sync.Status);
    }

    internal async Task<SyncPreviewReport> PreviewConnectionAsync(ICloudNoteStore cloud, string account, CancellationToken ct)
    {
        var fp = SyncCanonical.ComputeAccountFingerprint(account);
        var library = _sqlite;
        var owner = library?.Identity.AccountFingerprint ?? _sync?.Binding?.AccountFingerprint;
        if (owner != null && fp != owner)
            throw new InvalidOperationException("请使用此速记库原来绑定的坚果云账号。");
        if (library == null)
            return await (_sync ?? throw new InvalidOperationException(_loadWarning ?? "无法打开本地速记库")).PreviewAsync(cloud, account, ct);

        // 重连只读核对原库，不能在缺失清单时把历史库当作新库创建。
        var manifest = await cloud.GetAsync(SyncProtocolConstants.RemoteRootPrefix + SyncProtocolConstants.VaultManifestFileName, ct);
        if (manifest.Status != CloudGetStatus.Found || manifest.Content == null)
            throw new InvalidOperationException(manifest.Status == CloudGetStatus.AuthError
                ? "授权失败，请检查账号和应用密码。" : $"无法核对原云库（{manifest.Status}），未上传任何内容。");
        var vault = System.Text.Json.JsonSerializer.Deserialize<VaultManifest>(manifest.Content, SyncCanonical.JsonOptions);
        if (vault == null || vault.VaultId != library.Identity.VaultId || vault.Schema != SyncProtocolConstants.SchemaVersion)
            throw new InvalidOperationException("云库标识或版本与当前资料库不一致，已停止连接。");
        var metrics = library.GetMetrics();
        return new(true, true, vault.VaultId, library.Identity.MaskedAccount, metrics.ActiveCards, metrics.TrashCards,
            0, 0, 0, 0, metrics.PendingRevisions, 0, 0, 0, 0, false, [], [], 0, 0, "", fp);
    }

    internal async Task ConnectAsync(string stateDirectory, ICloudNoteStore cloud, string account,
        string alias, SyncPreviewReport preview, CancellationToken ct)
    {
        if (!preview.IsComplete || preview.CapturedAccountFingerprint != SyncCanonical.ComputeAccountFingerprint(account))
            throw new InvalidOperationException("请重新预览当前账号。");
        string? preparedVault = null;
        if (_sqlite != null)
        {
            if (_sqlite.Identity.VaultId != preview.RemoteVaultId || _sqlite.Identity.AccountFingerprint != preview.CapturedAccountFingerprint)
                throw new InvalidOperationException("资料库已切换，请重新预览。");
            var backup = _sqlite.CreateOnlineBackupBundle(Path.Combine(StorageDirectory, "..", "backups"), "reconnect", isProtected: true);
            if (!backup.Success) throw new IOException(backup.ErrorMessage ?? "重连前备份失败");
        }
        else
        {
            // 旧协调器只做只读预览、备份和创建清单。所有内容从首轮起都由同一个 SQLite 引擎发布。
            var coordinator = _sync ?? throw new InvalidOperationException("请重新打开速记库。");
            if (!coordinator.CanImportLocalCards(account))
                throw new InvalidOperationException("本地资料属于其他账号，已停止自动导入。");
            var initial = await coordinator.PrepareVaultAsync(cloud, account, preview, ct);
            if (!initial.Success) throw new InvalidOperationException(initial.Message);
            preparedVault = initial.VaultId;
        }
        if (!ActivateBoundLibrary(stateDirectory, account, cloud, out var error, preparedVault, alias, upgradeConfirmed: true))
            throw new InvalidOperationException(error);
        await SyncSqliteNowAsync(account, ct: ct);
    }

    // 只迁移已确认归属的旧库。迁移器先备份和校验，切换成功后才由 SQLite 接管。
    internal bool ActivateBoundLibrary(string stateDirectory, string account, ICloudNoteStore cloud, out string? error,
        string? preparedVault = null, string? alias = null, bool upgradeConfirmed = false)
    {
        error = null;
        if (_sqlite == null)
        {
            var binding = _sync?.Binding;
            var vault = preparedVault ?? binding?.VaultId;
            if (vault == null || binding is { SuppressAutoImport: true } ||
                (binding != null && (binding.VaultId != vault || binding.AccountFingerprint != SyncCanonical.ComputeAccountFingerprint(account))))
            {
                error = "当前目录与账号归属不一致，已保留原库。";
                return false;
            }
            FlushDraft();
            var result = LegacyMigrator.MigrateLegacyStoreToSqlite(StorageDirectory, _syncBackupDirectory,
                new LibraryRegistry(stateDirectory), account, vault, alias ?? binding!.DeviceAlias);
            if (!result.Success || result.Entry == null)
            {
                error = result.Message;
                return false;
            }
            if (!SwitchStorageDirectory(result.Entry.LibraryDirectory, out error)) return false;
        }
        if (_sqlite!.Identity.AccountFingerprint != SyncCanonical.ComputeAccountFingerprint(account))
        {
            error = "请使用此速记库原来绑定的坚果云账号。";
            return false;
        }
        ConfigureSync(_syncBackupDirectory, cloud, account);
        // 后台启动不能替用户确认旧设备将停止同步。首次连接和重连由预览页明确提示。
        _sqliteSync!.RequireUpgradeConfirmation = !upgradeConfirmed;
        return true;
    }

    internal async Task RunConfiguredSyncAsync(CancellationToken ct)
    {
        if (_sqlite != null && _syncAccount != null)
            await SyncSqliteNowAsync(_syncAccount, ct: ct);
        else if (_sync is { IsPaused: false } coordinator)
            await coordinator.SyncOnceAsync(ct);
    }

    /// <summary>执行 SQLite 同步引擎的一轮双向同步，并把权威 SyncResult 推送给设置页/工作台/浮窗。</summary>
    public async Task<SyncResult> SyncSqliteNowAsync(string account, bool allowCreateVault = false, CancellationToken ct = default)
    {
        if (_sqlite == null || _sqliteSync == null || _sqliteCloud == null)
            return new SyncResult(SyncResultKind.Detached, "尚未配置 SQLite 云端连接");

        if (_sqliteRound != null)
            return new SyncResult(SyncResultKind.Checking, "已有同步在进行");
        using var round = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _sqliteRound = round;
        var cloud = _sqliteCloud;
        var pendingBefore = _sqlite.GetPendingOutbox().Length;
        _sqliteSyncStatus = new SyncStatusSnapshot(SyncStateKind.Checking, "正在检查云端", "核验提交链与依赖完整性", _sqlite.Identity.MaskedAccount, pendingBefore, LastSuccessAt: _sqlite.GetCheckpoint().LastVerifiedAt);
        OnSyncStatusChanged(_sqliteSyncStatus);

        SyncResult result;
        try
        {
            result = await _sqliteSync.RunRoundAsync(cloud, account, allowCreateVault, cancellationToken: round.Token);
        }
        catch (Exception error)
        {
            if (!round.IsCancellationRequested) _log(error);
            result = new(SyncResultKind.Failed, "同步未完成，已保留本机修改，请稍后重试");
        }
        finally { _sqliteRound = null; }
        // 断开或切换库后，旧请求的返回值不能更新新会话的状态。
        if (_sqlite == null || !ReferenceEquals(cloud, _sqliteCloud))
            return new(SyncResultKind.Detached, "连接已断开");
        var cp = _sqlite.GetCheckpoint();
        var pending = _sqlite.GetPendingOutbox().Length;
        UpgradePending = result.ErrorCode == "UPGRADE_REQUIRED";
        _sqliteSyncStatus = result.Kind switch
        {
            _ when UpgradePending => new(SyncStateKind.Paused, "请在速记设置中升级同步库", result.Message, _sqlite.Identity.MaskedAccount, pending, LastSuccessAt: cp.LastVerifiedAt),
            _ when result.ErrorCode == "UPGRADE_RETRY" => new(SyncStateKind.Error, "同步库升级待继续", result.Message, _sqlite.Identity.MaskedAccount, pending, LastSuccessAt: cp.LastVerifiedAt),
            SyncResultKind.Verified => new SyncStatusSnapshot(SyncStateKind.Synced, "已同步", result.Message, _sqlite.Identity.MaskedAccount, 0, LastSuccessAt: cp.LastVerifiedAt),
            SyncResultKind.NeedsReview => new SyncStatusSnapshot(SyncStateKind.ConflictPending, $"{result.ConflictCount} 条需要确认", result.Message, _sqlite.Identity.MaskedAccount, pending, ConflictCount: result.ConflictCount, LastSuccessAt: cp.LastVerifiedAt),
            SyncResultKind.IntegrityBlocked => new SyncStatusSnapshot(SyncStateKind.IntegrityError, "无法核实云端，已暂停上传", result.Message, _sqlite.Identity.MaskedAccount, pending, LastSuccessAt: cp.LastVerifiedAt),
            SyncResultKind.Unauthorized => new SyncStatusSnapshot(SyncStateKind.AuthError, "需要重新授权", result.Message, _sqlite.Identity.MaskedAccount, pending, LastSuccessAt: cp.LastVerifiedAt),
            SyncResultKind.RateLimited => new SyncStatusSnapshot(SyncStateKind.RateLimited, "请求限流，稍后重试", result.Message, _sqlite.Identity.MaskedAccount, pending, LastSuccessAt: cp.LastVerifiedAt, RetryAt: result.RetryAt),
            SyncResultKind.Offline => new SyncStatusSnapshot(SyncStateKind.Offline, "网络不可达，已保存到本机", result.Message, _sqlite.Identity.MaskedAccount, pending, LastSuccessAt: cp.LastVerifiedAt),
            SyncResultKind.Pending => new SyncStatusSnapshot(SyncStateKind.Uploading, $"已保存到本机，{pending} 条待上传", result.Message, _sqlite.Identity.MaskedAccount, pending, LastSuccessAt: cp.LastVerifiedAt),
            SyncResultKind.Paused => new SyncStatusSnapshot(SyncStateKind.Paused, "已暂停同步", result.Message, _sqlite.Identity.MaskedAccount, pending, LastSuccessAt: cp.LastVerifiedAt),
            SyncResultKind.Detached => new SyncStatusSnapshot(SyncStateKind.Disabled, "仅保存在本机", result.Message, _sqlite.Identity.MaskedAccount, pending, LastSuccessAt: cp.LastVerifiedAt),
            _ => new SyncStatusSnapshot(SyncStateKind.Error, "同步未完成", result.Message, _sqlite.Identity.MaskedAccount, pending, LastSuccessAt: cp.LastVerifiedAt)
        };
        OnSyncStatusChanged(_sqliteSyncStatus);
        NotifyChanged(local: false);
        return result;
    }

    public void ShutdownSync()
    {
        _sqliteRound?.Cancel();
        (_sqliteCloud as IDisposable)?.Dispose();
        if (_sync != null)
        {
            _sync.StatusChanged -= OnSyncStatusChanged;
            _sync.BumpSessionEpoch();
        }
        _sqliteSync = null;
        _sqliteCloud = null;
        _sqlite?.Dispose();
        _sqlite = null;
        _writeLock?.Dispose();
        _writeLock = null;
    }

    private void OnSyncStatusChanged(SyncStatusSnapshot snapshot)
    {
        if (_dispatcher.HasShutdownStarted) return;
        if (_dispatcher.CheckAccess()) SyncStatusChanged?.Invoke(snapshot);
        else _dispatcher.BeginInvoke(() => SyncStatusChanged?.Invoke(snapshot));
    }

    /// <summary>
    /// 防抖保存未发送草稿（正文 + 待发送图片附件）至独立的 notes/draft.json，避免每次按键重写 settings.json。
    /// </summary>
    public void UpdateDraft(string text, IReadOnlyList<string> attachments, object? source, bool immediate = false)
    {
        var cleanAttachments = attachments
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var next = new NoteDraft(text ?? "", cleanAttachments);
        if (string.Equals(_draft.Text, next.Text, StringComparison.Ordinal) &&
            _draft.Attachments.SequenceEqual(next.Attachments, StringComparer.OrdinalIgnoreCase))
            return;

        _draft = next;
        _draftDirty = true;
        DraftChanged?.Invoke(source);

        if (immediate)
        {
            FlushDraft();
        }
        else
        {
            _draftTimer.Stop();
            _draftTimer.Start();
        }
    }

    public void FlushDraft()
    {
        _draftTimer.Stop();
        if (!_draftDirty || _sqliteBlocked) return;
        try
        {
            if (_sqlite != null) _sqlite.SaveDraft(_draft);
            else _store.SaveDraft(_draft);
            // 仅在持久化真正成功后才清除脏标记，失败时保留最新内存草稿供重试！
            _draftDirty = false;
        }
        catch (Exception error)
        {
            _log(error);
        }
    }

    public bool SwitchStorageDirectory(string nextDirectory, out string? error)
    {
        error = null;
        var full = Path.GetFullPath(nextDirectory);
        if (string.Equals(full, _store.DirectoryPath, StringComparison.OrdinalIgnoreCase)) return true;

        // 先校验并独占锁定目标目录；若目标是 SQLite 库还必须先验证其可打开且完整性正常，否则保留旧锁、旧目录与旧状态！
        StoreWriteLock? candidateLock = null;
        SqliteNoteLibrary? candidateSqlite = null;
        var candidateUsesSqlite = ShouldUseSqlite(full, _enableSyntheticSqlite);
        if (!string.IsNullOrEmpty(_syncBackupDirectory) || candidateUsesSqlite)
        {
            candidateLock = StoreWriteLock.TryAcquire(full, out error);
            if (candidateLock == null)
            {
                SyncStatusChanged?.Invoke(new SyncStatusSnapshot(SyncStateKind.Error, "目标目录已被占用", error ?? "未切换目录，原库保持不变"));
                return false;
            }
        }
        if (candidateUsesSqlite)
        {
            try
            {
                var markerExists = File.Exists(Path.Combine(full, "library.marker"));
                var dbExists = File.Exists(Path.Combine(full, "notes.db"));
                if (markerExists && !dbExists)
                    throw new InvalidDataException("目标目录库身份标记存在但 notes.db 缺失");
                candidateSqlite = new SqliteNoteLibrary(full, dbExists ? null : new NoteLibraryIdentity(
                    "stage1-" + Guid.NewGuid().ToString("N")[..12],
                    SyncCanonical.ComputeAccountFingerprint("stage1@local.invalid"),
                    "st***@local.invalid",
                    "vault-stage1-local",
                    "dev-stage1",
                    "验收测试机",
                    0,
                    SqliteNoteLibrary.CurrentSchemaVersion,
                    true,
                    DateTimeOffset.UtcNow));
                if (!candidateSqlite.VerifyIntegrity(out var issues))
                    throw new InvalidDataException($"目标数据库完整性校验失败：{string.Join("; ", issues)}");
            }
            catch (Exception ex)
            {
                candidateSqlite?.Dispose();
                candidateLock?.Dispose();
                error = $"无法打开目标 SQLite 库，已保留原目录：{ex.Message}";
                SyncStatusChanged?.Invoke(new SyncStatusSnapshot(SyncStateKind.Error, "无法打开目标目录", error));
                return false;
            }
        }

        FlushDraft();
        if (_sync != null)
        {
            _sync.StatusChanged -= OnSyncStatusChanged;
            _sync.BumpSessionEpoch();
            _sync.Disconnect();
        }
        _sync = null;
        _sqliteRound?.Cancel();
        (_sqliteCloud as IDisposable)?.Dispose();
        _sqliteCloud = null;
        _sqliteSync = null;
        _syncAccount = null;
        _sqliteSyncStatus = SyncStatusSnapshot.Disabled;
        _writeLock?.Dispose();
        _writeLock = candidateLock;
        _writeLockError = null;
        _sqlite?.Dispose();
        _sqlite = candidateSqlite;
        _sqliteBlocked = false;
        _store = new NotesStore(full);
        _thumbnails.Clear();
        if (_sqlite != null)
        {
            _draft = _sqlite.LoadDraft();
            _loadWarning = null;
        }
        else
        {
            LoadStore(null);
            if (!string.IsNullOrEmpty(_syncBackupDirectory))
            {
                _sync = new SyncCoordinator(_store, _syncBackupDirectory);
                _sync.StatusChanged += OnSyncStatusChanged;
                SyncStatusChanged?.Invoke(_sync.Status);
            }
        }
        NotifyChanged();
        DraftChanged?.Invoke(null);
        return true;
    }

    public void SwitchStorageDirectory(string nextDirectory) => SwitchStorageDirectory(nextDirectory, out _);

    public NoteCard[] Query(NoteQuery? query = null) => _sqlite != null ? _sqlite.Query(query) : _store.Query(query);
    public string[] SearchTerms(NoteCard card, string query) => _store.SearchTerms(card, query);
    public NoteStats GetStats() => _sqlite != null ? _sqlite.GetStats() : _store.GetStats();
    public NoteTagCount[] GetTagCounts() => _sqlite != null ? _sqlite.GetTagCounts() : _store.GetTagCounts();
    public NoteCard? GetById(string id) => _sqlite != null ? _sqlite.GetById(id) : _store.GetById(id);
    public string ResolveAttachmentPath(string relativePath) => _store.ResolveAttachmentPath(relativePath);

    /// <summary>
    /// 确保附件本地文件可用：若磁盘文件缺失且存在 SQLite 库，则通过完整哈希或修订映射（兼容旧 24 位前缀）校验 BLOB 并安全物化。
    /// </summary>
    private string? EnsureLocalAttachmentFile(string relativePath, out string? resolvedSha256)
    {
        resolvedSha256 = null;
        var fullPath = _store.ResolveAttachmentPath(relativePath);
        if (File.Exists(fullPath))
        {
            var stem = Path.GetFileNameWithoutExtension(relativePath);
            if (SyncCanonical.IsValidSha256Hex(stem)) resolvedSha256 = stem.ToLowerInvariant();
            return fullPath;
        }
        if (_sqlite == null) return null;

        byte[]? bytes = null;
        var fileStem = Path.GetFileNameWithoutExtension(relativePath);
        if (SyncCanonical.IsValidSha256Hex(fileStem))
        {
            bytes = _sqlite.GetVerifiedBlob(fileStem);
            if (bytes != null) resolvedSha256 = fileStem.ToLowerInvariant();
        }
        else
        {
            var mapped = _sqlite.TryGetVerifiedBlobByPath(relativePath);
            if (mapped != null)
            {
                bytes = mapped.Value.Bytes;
                resolvedSha256 = mapped.Value.Sha256;
            }
        }
        if (bytes == null || bytes.Length == 0) return null;

        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, fullPath, overwrite: true);
        return fullPath;
    }

    private CardSyncPayload BuildSqliteCardPayload(
        string content,
        string[] attachments,
        string sourceTitle,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        bool isPinned,
        bool isArchived,
        bool isDeleted,
        DateTimeOffset? deletedAt)
    {
        var refs = new List<SyncAssetRef>();
        if (_sqlite != null)
        {
            foreach (var rel in attachments.Concat(NoteMarkdownParser.ExtractInlineImagePaths(content)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var full = EnsureLocalAttachmentFile(rel, out var resolvedSha);
                if (full == null || !File.Exists(full))
                    throw new FileNotFoundException($"附件缺失或无法读取：{rel}，已取消保存以保护数据完整性。");
                var bytes = File.ReadAllBytes(full);
                if (bytes.Length == 0)
                    throw new InvalidDataException($"附件内容为空：{rel}，已取消保存。");
                var sha = resolvedSha ?? _sqlite.SaveBlob(bytes, Path.GetExtension(full));
                refs.Add(new SyncAssetRef(sha, bytes.Length, Path.GetExtension(full).ToLowerInvariant(), rel));
            }
        }
        return new CardSyncPayload(content, attachments, [.. refs], sourceTitle, createdAt, updatedAt, isPinned, isArchived, isDeleted, deletedAt);
    }

    private NoteCard ExecuteSqliteCardCommand(string cardId, string opId, NoteCommandKind cmdKind, SyncRevisionKind revKind, CardSyncPayload payload, string[] parentIds)
    {
        _sqlite!.ExecuteCommand(new NoteWriteCommand(opId, cmdKind, cardId, parentIds, payload, null, revKind, payload.UpdatedAt));
        var saved = _sqlite.GetById(cardId) ?? throw new InvalidOperationException("SQLite 写入后未读回卡片");
        TryWriteMarkdownProjection(saved);
        return saved;
    }

    /// <summary>
    /// 在 SQLite COMMIT 成功后尽力输出可浏览的 .md 副本；输出失败不回滚数据库，也不反向作为读取依据。
    /// </summary>
    private void TryWriteMarkdownProjection(NoteCard card)
    {
        try
        {
            var path = _store.ResolveMarkdownPath(card);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var sb = new StringBuilder();
            sb.AppendLine("---");
            sb.AppendLine($"id: {card.Id}");
            sb.AppendLine($"created: {card.CreatedAt:O}");
            sb.AppendLine($"updated: {card.UpdatedAt:O}");
            sb.AppendLine($"pinned: {(card.IsPinned ? "true" : "false")}");
            sb.AppendLine($"archived: {(card.IsArchived ? "true" : "false")}");
            sb.AppendLine($"deleted: {(card.IsDeleted ? "true" : "false")}");
            sb.AppendLine($"source: {card.SourceTitle.Replace('\n', ' ')}");
            if (card.Tags.Length > 0)
                sb.AppendLine($"tags: [{string.Join(", ", card.Tags)}]");
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine(card.Content);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
                File.Move(temp, path, overwrite: true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log(error);
        }
    }

    public NoteCard Create(string content, string? sourceTitle = null, IReadOnlyList<string>? attachments = null, bool isPinned = false, string? operationId = null, string? cardId = null)
    {
        EnsureWritable();
        if (_sqlite != null)
        {
            var normalized = NoteMarkdownParser.NormalizeLineEndings(content ?? "").TrimEnd();
            var cleanAtt = (attachments ?? []).Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim().Replace('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (string.IsNullOrWhiteSpace(normalized) && cleanAtt.Length == 0)
                throw new ArgumentException("卡片内容与附件不能同时为空", nameof(content));
            var now = DateTimeOffset.UtcNow;
            var id = string.IsNullOrWhiteSpace(cardId) ? Guid.NewGuid().ToString("N")[..12] : cardId;
            var opId = string.IsNullOrWhiteSpace(operationId) ? Guid.NewGuid().ToString("N") : operationId;
            var payload = BuildSqliteCardPayload(normalized, cleanAtt, string.IsNullOrWhiteSpace(sourceTitle) ? "手动速记" : sourceTitle.Trim(), now, now, isPinned, false, false, null);
            var saved = ExecuteSqliteCardCommand(id, opId, NoteCommandKind.PutCard, SyncRevisionKind.Put, payload, []);
            LocalHistory.RecordIfChanged(saved);
            NotifyChanged();
            return saved;
        }
        var card = _store.Create(content, sourceTitle, attachments, isPinned);
        LocalHistory.RecordIfChanged(card);
        _sync?.RecordLocalCardChange(card, SyncRevisionKind.Put);
        NotifyChanged();
        return card;
    }

    public NoteCard? Update(string id, string content, IReadOnlyList<string>? attachments = null, Action? beforeNotify = null, string[]? baseTipRevisionIds = null, string? operationId = null)
    {
        EnsureWritable();
        if (_sqlite != null)
        {
            var existing = _sqlite.GetById(id);
            if (existing == null) return null;
            var normalized = NoteMarkdownParser.NormalizeLineEndings(content ?? "").TrimEnd();
            var nextAtt = attachments == null ? existing.Attachments : attachments.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim().Replace('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (string.IsNullOrWhiteSpace(normalized) && nextAtt.Length == 0)
                throw new ArgumentException("卡片内容与附件不能同时为空", nameof(content));
            var tips = baseTipRevisionIds ?? _sqlite.GetCurrentTipIds(id);
            var opId = string.IsNullOrWhiteSpace(operationId) ? Guid.NewGuid().ToString("N") : operationId;
            var payload = BuildSqliteCardPayload(normalized, nextAtt, existing.SourceTitle, existing.CreatedAt, DateTimeOffset.UtcNow, existing.IsPinned, existing.IsArchived, existing.IsDeleted, existing.DeletedAt);
            var updated = ExecuteSqliteCardCommand(id, opId, NoteCommandKind.PutCard, SyncRevisionKind.Put, payload, tips);
            LocalHistory.RecordIfChanged(updated);
            beforeNotify?.Invoke();
            NotifyChanged();
            return updated;
        }
        var oldTips = baseTipRevisionIds ?? _sync?.GetCurrentTipIds(id);
        var previous = _store.GetById(id);
        // 旧卡首次编辑前先保存原有状态为本地修订，避免无法回溯原版本与附件。
        if (previous != null) LocalHistory.RecordIfChanged(previous);
        var card = _store.Update(id, content, attachments);
        if (card != null) LocalHistory.RecordIfChanged(card);
        if (card != null) _sync?.RecordLocalCardChange(card, SyncRevisionKind.Put, oldTips);
        if (card != null) beforeNotify?.Invoke();
        if (card != null) NotifyChanged();
        return card;
    }

    public NoteCard? ToggleTodo(string id, int lineIndex)
    {
        if (_sqlite != null)
        {
            var existing = _sqlite.GetById(id);
            if (existing == null) return null;
            var next = NoteMarkdownParser.ToggleTodoAtLine(existing.Content, lineIndex);
            if (string.Equals(next, existing.Content, StringComparison.Ordinal)) return existing;
            return Update(id, next, existing.Attachments);
        }
        var tips = _sync?.GetCurrentTipIds(id);
        var card = _store.ToggleTodo(id, lineIndex);
        if (card != null) _sync?.RecordLocalCardChange(card, SyncRevisionKind.Put, tips);
        if (card != null) NotifyChanged();
        return card;
    }

    public NoteCard? TogglePin(string id)
    {
        EnsureWritable();
        if (_sqlite != null)
        {
            var existing = _sqlite.GetById(id);
            if (existing == null || existing.IsDeleted) return existing;
            var tips = _sqlite.GetCurrentTipIds(id);
            var payload = BuildSqliteCardPayload(existing.Content, existing.Attachments, existing.SourceTitle, existing.CreatedAt, DateTimeOffset.UtcNow, !existing.IsPinned, existing.IsArchived, existing.IsDeleted, existing.DeletedAt);
            var updated = ExecuteSqliteCardCommand(id, Guid.NewGuid().ToString("N"), NoteCommandKind.PutCard, SyncRevisionKind.Put, payload, tips);
            NotifyChanged();
            return updated;
        }
        var oldTips = _sync?.GetCurrentTipIds(id);
        var card = _store.TogglePin(id);
        if (card != null) _sync?.RecordLocalCardChange(card, SyncRevisionKind.Put, oldTips);
        if (card != null) NotifyChanged();
        return card;
    }

    public NoteCard? ToggleArchive(string id)
    {
        EnsureWritable();
        if (_sqlite != null)
        {
            var existing = _sqlite.GetById(id);
            if (existing == null || existing.IsDeleted) return existing;
            var nextArch = !existing.IsArchived;
            var tips = _sqlite.GetCurrentTipIds(id);
            var payload = BuildSqliteCardPayload(existing.Content, existing.Attachments, existing.SourceTitle, existing.CreatedAt, DateTimeOffset.UtcNow, nextArch ? false : existing.IsPinned, nextArch, existing.IsDeleted, existing.DeletedAt);
            var updated = ExecuteSqliteCardCommand(id, Guid.NewGuid().ToString("N"), NoteCommandKind.PutCard, SyncRevisionKind.Put, payload, tips);
            NotifyChanged();
            return updated;
        }
        var oldTips = _sync?.GetCurrentTipIds(id);
        var card = _store.ToggleArchive(id);
        if (card != null) _sync?.RecordLocalCardChange(card, SyncRevisionKind.Put, oldTips);
        if (card != null) NotifyChanged();
        return card;
    }

    public NoteCard? MoveToTrash(string id)
    {
        EnsureWritable();
        if (_sqlite != null)
        {
            var existing = _sqlite.GetById(id);
            if (existing == null || existing.IsDeleted) return existing;
            var now = DateTimeOffset.UtcNow;
            var tips = _sqlite.GetCurrentTipIds(id);
            var payload = BuildSqliteCardPayload(existing.Content, existing.Attachments, existing.SourceTitle, existing.CreatedAt, now, false, existing.IsArchived, true, now);
            var trashed = ExecuteSqliteCardCommand(id, Guid.NewGuid().ToString("N"), NoteCommandKind.TrashCard, SyncRevisionKind.Trash, payload, tips);
            NotifyChanged();
            return trashed;
        }
        var oldTips = _sync?.GetCurrentTipIds(id);
        var card = _store.MoveToTrash(id);
        if (card != null) _sync?.RecordLocalCardChange(card, SyncRevisionKind.Trash, oldTips);
        if (card != null) NotifyChanged();
        return card;
    }

    public int MoveManyToTrash(IReadOnlyList<string> cardIds)
    {
        EnsureWritable();
        if (_sqlite != null)
        {
            var batchId = Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;
            var commands = new List<NoteWriteCommand>();
            foreach (var id in cardIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal))
            {
                var existing = _sqlite.GetById(id);
                if (existing == null || existing.IsDeleted) continue;
                var tips = _sqlite.GetCurrentTipIds(id);
                var payload = BuildSqliteCardPayload(existing.Content, existing.Attachments, existing.SourceTitle, existing.CreatedAt, now, false, existing.IsArchived, true, now);
                commands.Add(new NoteWriteCommand($"{batchId}:{id}", NoteCommandKind.TrashCard, id, tips, payload, null, SyncRevisionKind.Trash, now));
            }
            if (commands.Count == 0) return 0;
            // 整批单事务提交：任意一项失败则全部回滚，成功仅通知一次。
            _sqlite.ExecuteBatch(commands);
            foreach (var cmd in commands)
            {
                var updated = _sqlite.GetById(cmd.EntityId);
                if (updated != null) TryWriteMarkdownProjection(updated);
            }
            NotifyChanged();
            return commands.Count;
        }
        var opId = Guid.NewGuid().ToString("N");
        var moved = _store.MoveManyToTrash(cardIds);
        if (moved > 0 && _sync != null)
        {
            foreach (var id in cardIds)
            {
                var card = _store.GetById(id);
                if (card is { IsDeleted: true })
                    _sync.RecordLocalCardChange(card, SyncRevisionKind.Trash, operationId: $"{opId}:{id}");
            }
        }
        if (moved > 0) NotifyChanged();
        return moved;
    }

    public NoteCard? RestoreFromTrash(string id)
    {
        EnsureWritable();
        if (_sqlite != null)
        {
            var existing = _sqlite.GetById(id);
            if (existing == null || !existing.IsDeleted) return existing;
            var tips = _sqlite.GetCurrentTipIds(id);
            var payload = BuildSqliteCardPayload(existing.Content, existing.Attachments, existing.SourceTitle, existing.CreatedAt, DateTimeOffset.UtcNow, existing.IsPinned, existing.IsArchived, false, null);
            var restored = ExecuteSqliteCardCommand(id, Guid.NewGuid().ToString("N"), NoteCommandKind.RestoreCard, SyncRevisionKind.Restore, payload, tips);
            NotifyChanged();
            return restored;
        }
        var oldTips = _sync?.GetCurrentTipIds(id);
        var card = _store.RestoreFromTrash(id);
        if (card != null) _sync?.RecordLocalCardChange(card, SyncRevisionKind.Restore, oldTips);
        if (card != null) NotifyChanged();
        return card;
    }

    public bool DeletePermanently(string id) => DeletePermanentlyWithResult(id).CompletedCount == 1;

    public NotePermanentDeleteResult DeletePermanentlyWithResult(string id)
    {
        EnsureWritable();
        if (_sqlite != null)
        {
            var existing = _sqlite.GetById(id);
            if (existing == null || !existing.IsDeleted) return new(1, 0, 0, 1, "卡片已不在回收站");
            // 取最近已发布修订作为父节点（合并掉未发布的 Trash/Put，确保其他设备快进删除不产生冲突）。
            var publishedTips = _sqlite.GetLastPublishedTipIds(id);
            _sqlite.ExecuteCommand(new NoteWriteCommand(Guid.NewGuid().ToString("N"), NoteCommandKind.RemoveCard, id, publishedTips, null, null, SyncRevisionKind.Remove, DateTimeOffset.UtcNow));
            _sqlite.PurgeCardLocalContentAndQueueCloudCleanup(id);
            var status = LocalHistory.DeleteCardHistoryWithStatus(id, out var err);
            NotifyChanged();
            return status switch
            {
                LocalHistoryDeleteStatus.Deleted => new(1, 1, 0, 0),
                LocalHistoryDeleteStatus.PendingCleanup => new(1, 0, 1, 0, err),
                _ => new(1, 0, 0, 1, err)
            };
        }
        if (IsSyncEnabled)
        {
            var existing = _store.GetById(id);
            if (existing == null || !existing.IsDeleted) return new(1, 0, 0, 1, "卡片已不在回收站");
            var tips = _sync?.GetCurrentTipIds(id);
            _store.RemoveCardMarkerFromSync(id);
            var status = LocalHistory.DeleteCardHistoryWithStatus(id, out var err);
            _sync?.RecordLocalCardChange(existing with { IsDeleted = true }, SyncRevisionKind.Remove, tips);
            NotifyChanged();
            return status switch
            {
                LocalHistoryDeleteStatus.Deleted => new(1, 1, 0, 0),
                LocalHistoryDeleteStatus.PendingCleanup => new(1, 0, 1, 0, err),
                _ => new(1, 0, 0, 1, err)
            };
        }
        var res = _store.DeletePermanentlyWithResult(id, requireTrashed: true);
        NotifyChanged();
        return res;
    }

    public int EmptyTrash() => EmptyTrashWithResult().CompletedCount;

    public NotePermanentDeleteResult EmptyTrashWithResult()
    {
        EnsureWritable();
        if (_sqlite != null)
        {
            var trashed = _sqlite.Query(new NoteQuery(Filter: NoteFilterKind.Trash));
            if (trashed.Length == 0) return new(0, 0, 0, 0);
            var batchId = Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;
            var commands = trashed.Select(card =>
            {
                var publishedTips = _sqlite.GetLastPublishedTipIds(card.Id);
                return new NoteWriteCommand($"{batchId}:{card.Id}", NoteCommandKind.RemoveCard, card.Id, publishedTips, null, null, SyncRevisionKind.Remove, now);
            }).ToArray();
            _sqlite.ExecuteBatch(commands);
            var history = LocalHistory;
            int completed = 0, pending = 0, failed = 0;
            string? firstError = null;
            foreach (var card in trashed)
            {
                _sqlite.PurgeCardLocalContentAndQueueCloudCleanup(card.Id);
                var status = history.DeleteCardHistoryWithStatus(card.Id, out var err);
                if (status == LocalHistoryDeleteStatus.Deleted) completed++;
                else if (status == LocalHistoryDeleteStatus.PendingCleanup) { pending++; firstError ??= err; }
                else { failed++; firstError ??= err; }
            }
            NotifyChanged();
            return new(trashed.Length, completed, pending, failed, firstError);
        }
        if (IsSyncEnabled)
        {
            var trashed = _store.Query(new NoteQuery(Filter: NoteFilterKind.Trash));
            if (trashed.Length == 0) return new(0, 0, 0, 0);
            var opId = Guid.NewGuid().ToString("N");
            var history = LocalHistory;
            int completed = 0, pending = 0, failed = 0;
            string? firstError = null;
            foreach (var card in trashed)
            {
                var tips = _sync?.GetCurrentTipIds(card.Id);
                _store.RemoveCardMarkerFromSync(card.Id);
                var status = history.DeleteCardHistoryWithStatus(card.Id, out var err);
                if (status == LocalHistoryDeleteStatus.Deleted) completed++;
                else if (status == LocalHistoryDeleteStatus.PendingCleanup) { pending++; firstError ??= err; }
                else { failed++; firstError ??= err; }
                _sync?.RecordLocalCardChange(card with { IsDeleted = true }, SyncRevisionKind.Remove, tips, $"{opId}:{card.Id}");
            }
            NotifyChanged();
            return new(trashed.Length, completed, pending, failed, firstError);
        }
        var res = _store.EmptyTrashWithResult();
        NotifyChanged();
        return res;
    }

    public bool TogglePinTag(string tag)
    {
        EnsureWritable();
        if (_sqlite != null)
        {
            var clean = (tag ?? "").Trim().TrimStart('#').Trim('/');
            if (clean.Length == 0) return false;
            var isPinned = !_sqlite.GetPinnedTags().Contains(clean, StringComparer.OrdinalIgnoreCase);
            _sqlite.ExecuteCommand(new NoteWriteCommand(Guid.NewGuid().ToString("N"), NoteCommandKind.SetPinTag, clean.ToLowerInvariant(), [], null, new PinTagPayload(clean, isPinned), SyncRevisionKind.PinTag, DateTimeOffset.UtcNow));
            NotifyChanged();
            return isPinned;
        }
        var pinned = _store.TogglePinTag(tag);
        _sync?.RecordLocalPinTagChange(tag, pinned);
        NotifyChanged();
        return pinned;
    }

    public TagRenameResult RenameTag(string oldTag, string newTag)
    {
        EnsureWritable();
        if (_sqlite != null)
        {
            var src = (oldTag ?? "").Trim().TrimStart('#').Trim('/');
            var dst = (newTag ?? "").Trim().TrimStart('#').Trim('/');
            if (src.Length == 0 || dst.Length == 0 || dst.Length > 48 || dst.Any(char.IsWhiteSpace))
                return new(TagRenameStatus.Invalid, 0);
            if (string.Equals(src, dst, StringComparison.Ordinal))
                return new(TagRenameStatus.Unchanged, 0);
            var cards = _sqlite.GetCurrentCards().Where(c => !c.IsDeleted).ToArray();
            if (!string.Equals(src, dst, StringComparison.OrdinalIgnoreCase) &&
                cards.Any(c => c.Tags.Any(t => string.Equals(t, dst, StringComparison.OrdinalIgnoreCase))))
                return new(TagRenameStatus.Duplicate, 0);

            var batchId = Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;
            var commands = new List<NoteWriteCommand>();
            foreach (var c in cards.Where(c => c.Tags.Any(t => string.Equals(t, src, StringComparison.OrdinalIgnoreCase))))
            {
                var next = NoteMarkdownParser.ReplaceTag(c.Content, src, dst);
                if (string.Equals(next, c.Content, StringComparison.Ordinal)) continue;
                var tips = _sqlite.GetCurrentTipIds(c.Id);
                var payload = BuildSqliteCardPayload(next, c.Attachments, c.SourceTitle, c.CreatedAt, now, c.IsPinned, c.IsArchived, c.IsDeleted, c.DeletedAt);
                commands.Add(new NoteWriteCommand($"{batchId}:{c.Id}", NoteCommandKind.PutCard, c.Id, tips, payload, null, SyncRevisionKind.Put, now));
            }
            if (commands.Count > 0)
            {
                _sqlite.ExecuteBatch(commands);
                foreach (var cmd in commands)
                {
                    var u = _sqlite.GetById(cmd.EntityId);
                    if (u != null) TryWriteMarkdownProjection(u);
                }
                NotifyChanged();
            }
            return new(TagRenameStatus.Success, commands.Count);
        }
        var result = _store.RenameTag(oldTag, newTag);
        if (result.Status == TagRenameStatus.Success)
        {
            if (_sync != null)
            {
                var opId = Guid.NewGuid().ToString("N");
                foreach (var card in _store.Query(new NoteQuery(Tag: newTag)))
                    _sync.RecordLocalCardChange(card, SyncRevisionKind.Put, operationId: $"{opId}:{card.Id}");
            }
            NotifyChanged();
        }
        return result;
    }

    public int DeleteTag(string tag, bool moveCardsToTrash)
    {
        EnsureWritable();
        if (_sqlite != null)
        {
            var clean = (tag ?? "").Trim().TrimStart('#').Trim('/');
            if (clean.Length == 0) return 0;
            var targets = _sqlite.GetCurrentCards().Where(c => !c.IsDeleted && c.Tags.Any(t => string.Equals(t, clean, StringComparison.OrdinalIgnoreCase))).ToArray();
            var batchId = Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;
            var commands = targets.Select(c =>
            {
                var tips = _sqlite.GetCurrentTipIds(c.Id);
                if (moveCardsToTrash)
                {
                    var p = BuildSqliteCardPayload(c.Content, c.Attachments, c.SourceTitle, c.CreatedAt, now, false, c.IsArchived, true, now);
                    return new NoteWriteCommand($"{batchId}:{c.Id}", NoteCommandKind.TrashCard, c.Id, tips, p, null, SyncRevisionKind.Trash, now);
                }
                var stripped = NoteMarkdownParser.RemoveTag(c.Content, clean);
                var p2 = BuildSqliteCardPayload(stripped, c.Attachments, c.SourceTitle, c.CreatedAt, now, c.IsPinned, c.IsArchived, c.IsDeleted, c.DeletedAt);
                return new NoteWriteCommand($"{batchId}:{c.Id}", NoteCommandKind.PutCard, c.Id, tips, p2, null, SyncRevisionKind.Put, now);
            }).ToArray();
            if (commands.Length > 0)
            {
                _sqlite.ExecuteBatch(commands);
                foreach (var cmd in commands)
                {
                    var u = _sqlite.GetById(cmd.EntityId);
                    if (u != null) TryWriteMarkdownProjection(u);
                }
                NotifyChanged();
            }
            return commands.Length;
        }
        var affectedCards = _sync != null ? _store.Query(new NoteQuery(Tag: tag)) : [];
        var affected = _store.DeleteTag(tag, moveCardsToTrash);
        if (affected > 0 && _sync != null)
        {
            var opId = Guid.NewGuid().ToString("N");
            foreach (var card in affectedCards)
            {
                var latest = _store.GetById(card.Id);
                if (latest != null)
                    _sync.RecordLocalCardChange(latest, moveCardsToTrash ? SyncRevisionKind.Trash : SyncRevisionKind.Put, operationId: $"{opId}:{card.Id}");
            }
        }
        NotifyChanged();
        return affected;
    }

    public NoteCard MergeCards(IReadOnlyList<string> cardIds, bool archiveOriginals = true)
    {
        EnsureWritable();
        if (_sqlite != null)
        {
            var idSet = cardIds.Where(x => !string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.Ordinal);
            var picked = _sqlite.GetCurrentCards().Where(c => idSet.Contains(c.Id) && !c.IsDeleted).OrderBy(c => c.CreatedAt).ToArray();
            if (picked.Length < 2) throw new InvalidOperationException("至少需要选择 2 张卡片才能合并");
            var body = string.Join("\n\n---\n\n", picked.Select(c => c.Content).Where(s => !string.IsNullOrWhiteSpace(s)));
            var att = picked.SelectMany(c => c.Attachments).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var now = DateTimeOffset.UtcNow;
            var batchId = Guid.NewGuid().ToString("N");
            var mergedId = Guid.NewGuid().ToString("N")[..12];
            var mergedPayload = BuildSqliteCardPayload(body, att, $"合并自 {picked.Length} 张卡片", now, now, picked.Any(c => c.IsPinned), false, false, null);
            var commands = new List<NoteWriteCommand>
            {
                new($"{batchId}:merged", NoteCommandKind.PutCard, mergedId, [], mergedPayload, null, SyncRevisionKind.Put, now)
            };
            if (archiveOriginals)
            {
                foreach (var orig in picked)
                {
                    var tips = _sqlite.GetCurrentTipIds(orig.Id);
                    var ap = BuildSqliteCardPayload(orig.Content, orig.Attachments, orig.SourceTitle, orig.CreatedAt, now, false, true, false, null);
                    commands.Add(new NoteWriteCommand($"{batchId}:{orig.Id}", NoteCommandKind.PutCard, orig.Id, tips, ap, null, SyncRevisionKind.Put, now));
                }
            }
            _sqlite.ExecuteBatch(commands);
            foreach (var cmd in commands)
            {
                var u = _sqlite.GetById(cmd.EntityId);
                if (u != null) TryWriteMarkdownProjection(u);
            }
            NotifyChanged();
            return _sqlite.GetById(mergedId) ?? throw new InvalidOperationException("合并后未读回卡片");
        }
        var merged = _store.MergeCards(cardIds, archiveOriginals);
        if (_sync != null)
        {
            var opId = Guid.NewGuid().ToString("N");
            _sync.RecordLocalCardChange(merged, SyncRevisionKind.Put, [], $"{opId}:merged");
            if (archiveOriginals)
            {
                foreach (var id in cardIds)
                {
                    var orig = _store.GetById(id);
                    if (orig != null) _sync.RecordLocalCardChange(orig, SyncRevisionKind.Put, operationId: $"{opId}:{id}");
                }
            }
        }
        NotifyChanged();
        return merged;
    }

    public NoteCard? SaveFromExternal(string? content, string sourceTitle, byte[]? imageBytes = null)
    {
        try
        {
            EnsureWritable();
            string[] attachments = [];
            if (imageBytes is { Length: > 0 })
                attachments = [_store.SaveAttachment(imageBytes, ".png")];
            if (string.IsNullOrWhiteSpace(content) && attachments.Length == 0) return null;
            return Create(content ?? "", sourceTitle, attachments);
        }
        catch (Exception error)
        {
            _log(error);
            return null;
        }
    }

    public string? TrySaveClipboardImage()
    {
        try
        {
            if (!System.Windows.Clipboard.ContainsImage()) return null;
            var image = System.Windows.Clipboard.GetImage();
            if (image == null) return null;
            return SaveBitmapAttachment(image);
        }
        catch (Exception error)
        {
            _log(error);
            return null;
        }
    }

    public string SaveBitmapAttachment(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return _store.SaveAttachment(stream.ToArray(), ".png");
    }

    public BitmapImage? LoadThumbnail(string relativePath, int decodePixelWidth = 320)
    {
        try
        {
            var fullPath = EnsureLocalAttachmentFile(relativePath, out _);
            if (fullPath == null || !File.Exists(fullPath)) return null;
            var key = (fullPath, decodePixelWidth, File.GetLastWriteTimeUtc(fullPath));
            if (_thumbnails.TryGetValue(key, out var cached) && cached.TryGetTarget(out var existing)) return existing;
            // 先读尺寸，避免细长截图按宽度解码成超大位图，也不放大小图的解码缓冲。
            using var stream = File.OpenRead(fullPath);
            var header = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            var width = Math.Min(Math.Clamp(decodePixelWidth, 1, 1600), header.PixelWidth);
            var tall = (long)width * header.PixelHeight > 2048L * header.PixelWidth;
            stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            if (tall) bitmap.DecodePixelHeight = 2048;
            else bitmap.DecodePixelWidth = width;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            if (_thumbnails.Count >= 96) _thumbnails.Clear();
            _thumbnails[key] = new(bitmap);
            return bitmap;
        }
        catch (Exception error)
        {
            _log(error);
            return null;
        }
    }

    /// <summary>
    /// 无损加载附件原始分辨率位图，供贴图浮窗清晰展示与滚轮缩放。
    /// </summary>
    public BitmapImage? LoadFullImage(string relativePath)
    {
        try
        {
            var fullPath = EnsureLocalAttachmentFile(relativePath, out _);
            if (fullPath == null || !File.Exists(fullPath)) return null;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(fullPath, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error)
        {
            _log(error);
            return null;
        }
    }

    /// <summary>
    /// 点击速记中的图片附件时，复用 QBox 贴图浮窗（支持缩放、拖动、双击关闭、OCR 与右键复制保存）展示。
    /// </summary>
    public void PreviewAttachmentAsPin(string relativePath)
    {
        var full = LoadFullImage(relativePath);
        if (full != null)
            _pinImageToScreen(full);
        else
            OpenAttachmentFile(relativePath);
    }

    public bool CopyTextToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        // Windows 剪贴板可能被自身监听或其他进程短暂占用（CLIPBRD_E_CANT_OPEN），短间隔重试避免静默复制失败。
        Exception? lastError = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                System.Windows.Clipboard.SetDataObject(text, true);
                return true;
            }
            catch (Exception error)
            {
                lastError = error;
                if (attempt < 4) System.Threading.Thread.Sleep(20);
            }
        }
        if (lastError != null) _log(lastError);
        return false;
    }

    /// <summary>
    /// 复制去除格式标记的干净纯文本（适用于聊天框、文档等日常粘贴）。
    /// </summary>
    public bool CopyCardPlainText(NoteCard card)
    {
        var plain = NoteMarkdownParser.ToPlainText(card.Content);
        return CopyTextToClipboard(string.IsNullOrEmpty(plain) ? card.Content : plain);
    }

    public bool CopyCardMarkdown(NoteCard card) => CopyTextToClipboard(card.Content);

    public string SuggestExportFileName(NoteCard card) =>
        NoteMarkdownExporter.BuildDefaultFileName(card, DateTimeOffset.Now);

    public NoteExportResult ExportCardMarkdown(NoteCard card, string targetPath) =>
        NoteMarkdownExporter.Export(_store, card, targetPath);

    public void PasteCardToTarget(NoteCard card, nint targetWindow)
    {
        if (!CopyCardPlainText(card)) return;
        if (targetWindow == 0) return;
        _ = Task.Run(() =>
        {
            try { ClipboardTargetPaster.PasteToWindow(targetWindow); }
            catch (Exception error) { _log(error); }
        });
    }

    public async Task<(string Text, string WindowTitle)> GrabSelectionFromWindowAsync(nint targetWindow)
    {
        var title = GetWindowTitle(targetWindow);
        if (targetWindow == 0) return ("", title);
        try
        {
            var text = await _grabSelectionAsync(targetWindow) ?? "";
            return (text.Trim(), title);
        }
        catch (Exception error)
        {
            _log(error);
            return ("", title);
        }
    }

    public void PinToScreen(NoteCard card) => _pinCardToScreen(card);

    public void OpenStorageDirectory()
    {
        try
        {
            Directory.CreateDirectory(_store.DirectoryPath);
            Process.Start(new ProcessStartInfo("explorer.exe", _store.DirectoryPath) { UseShellExecute = true });
        }
        catch (Exception error) { _log(error); }
    }

    public void OpenAttachmentFile(string relativePath)
    {
        try
        {
            var fullPath = _store.ResolveAttachmentPath(relativePath);
            if (!File.Exists(fullPath)) return;
            Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
        }
        catch (Exception error) { _log(error); }
    }

    private void LoadStore(string? legacySettingsDraft)
    {
        try
        {
            _store.PendingDrafts = () => _edits.Where(e => e.Key.Directory == StorageDirectory)
                .Select(e => e.Value.Draft).Append(_draft);
            _store.Load();
            _draft = _store.LoadDraft();
            if (string.IsNullOrEmpty(_draft.Text) && _draft.Attachments.Length == 0 && !string.IsNullOrEmpty(legacySettingsDraft))
            {
                _draft = new NoteDraft(legacySettingsDraft, []);
                _store.SaveDraft(_draft);
            }
            _loadWarning = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            _log(error);
            _loadWarning = "速记索引无法读取或缺少 index.json，已保留原文件且禁用自动清理；请恢复后重启。";
        }
    }

    private void NotifyChanged(bool local = true)
    {
        if (_dispatcher.HasShutdownStarted) return;
        void Publish()
        {
            if (local && _sqlite != null && _sqliteCloud != null && _sqliteSyncStatus.State == SyncStateKind.Synced)
            {
                var pending = _sqlite.GetMetrics().PendingRevisions;
                if (pending > 0)
                {
                    _sqliteSyncStatus = new(SyncStateKind.Uploading, $"已保存到本机，{pending} 条待上传", "等待自动同步",
                        _sqlite.Identity.MaskedAccount, pending, LastSuccessAt: _sqliteSyncStatus.LastSuccessAt);
                    OnSyncStatusChanged(_sqliteSyncStatus);
                }
            }
            Changed?.Invoke();
            // 下载刷新也要通知界面，但不能再启动一次三秒防抖同步。
            if (local) LocalChanged?.Invoke();
        }
        if (_dispatcher.CheckAccess()) Publish();
        else _dispatcher.BeginInvoke(Publish);
    }

    public static string GetWindowTitle(nint hwnd)
    {
        if (hwnd == 0) return "";
        var length = GetWindowTextLengthW(hwnd);
        if (length <= 0) return "";
        var buffer = new StringBuilder(length + 1);
        return GetWindowTextW(hwnd, buffer, buffer.Capacity) > 0 ? buffer.ToString().Trim() : "";
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(nint hwnd);
}
