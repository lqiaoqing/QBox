namespace QBox.Core.Notes.Sync;

/// <summary>
/// 坚果云速记同步协议常量与安全限值（v1）。
/// </summary>
public static class SyncProtocolConstants
{
    public const int SchemaVersion = 1;
    public const string RemoteBaseUri = "https://dav.jianguoyun.com/dav/";
    public const string RemoteRootPrefix = "QBox/NotesSync/v1/";
    public const string VaultManifestFileName = "vault.json";

    public const string LocalSyncFolderName = ".qbox-sync";
    public const string JournalFileName = "journal.jsonl";
    public const string BindingFileName = "binding.json";
    public const string BudgetFileName = "budget.json";
    public const string QuarantineFolderName = "quarantine";
    public const string StagingFolderName = "staging";

    /// <summary>单个修订包上限 4 MiB。</summary>
    public const int MaxPackBytes = 4 * 1024 * 1024;

    /// <summary>单条提交记录上限 512 KiB。</summary>
    public const int MaxCommitBytes = 512 * 1024;

    /// <summary>单个图片附件默认上限 50 MiB（避免恶意或异常大文件耗尽内存）。</summary>
    public const long MaxAssetBytes = 50L * 1024 * 1024;

    /// <summary>JSON 文本解析最大字节数（16 MiB）。</summary>
    public const int MaxJsonBytes = 16 * 1024 * 1024;

    /// <summary>每个 commits 子目录容纳的提交槽位数量。</summary>
    public const int CommitsPerBucket = 256;

    /// <summary>单台设备每 30 分钟默认请求预算（保守起步值，留余量给同账号其他应用）。</summary>
    public const int DefaultBudgetRequestsPerWindow = 180;

    /// <summary>请求预算滑动窗口时长。</summary>
    public static readonly TimeSpan BudgetWindow = TimeSpan.FromMinutes(30);

    /// <summary>大量删除保护：单批或连续未确认累计移除达到 20 条即触发确认。</summary>
    public const int MassDeleteAbsoluteThreshold = 20;

    /// <summary>大量删除保护：库中超过 5 条且移除比例达到 20% 即触发确认。</summary>
    public const int MassDeleteMinLibrarySize = 5;
    public const double MassDeleteRatioThreshold = 0.20;

    /// <summary>每日快照保留份数。</summary>
    public const int DailyBackupRetentionCount = 7;

    /// <summary>允许同步的本地图片扩展名白名单。</summary>
    public static readonly HashSet<string> AllowedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp"
    };
}

/// <summary>
/// 远端对象原子只创建模式（由 P0 探针实测后固化，严禁同一笔未知写入自动切换模式）。
/// </summary>
public enum SyncCreateMode
{
    Unknown = 0,
    IfNoneMatchStar = 1,
    MoveOverwriteFalse = 2
}

/// <summary>
/// 同步实体类型。
/// </summary>
public enum SyncEntityType
{
    Card,
    PinTag
}

/// <summary>
/// 不可变修订操作类型。
/// </summary>
public enum SyncRevisionKind
{
    Put,
    Trash,
    Restore,
    Remove,
    Resolve,
    PinTag
}

/// <summary>
/// 云端库根标识（QBox/NotesSync/v1/vault.json）。
/// </summary>
public sealed record VaultManifest(
    int Schema,
    string VaultId,
    SyncCreateMode CreateMode,
    DateTimeOffset CreatedAt);

/// <summary>
/// 图片资源引用（使用完整 SHA-256 校验实际字节）。
/// </summary>
public sealed record SyncAssetRef(
    string Sha256,
    long ByteLength,
    string Extension,
    string RelativePath);

/// <summary>
/// 卡片业务载荷（仅包含需跨设备同步的权威字段，派生字段由正文重算）。
/// </summary>
public sealed record CardSyncPayload(
    string Content,
    string[] Attachments,
    SyncAssetRef[] AssetRefs,
    string SourceTitle,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool IsPinned,
    bool IsArchived,
    bool IsDeleted,
    DateTimeOffset? DeletedAt);

/// <summary>
/// 置顶标签业务载荷。
/// </summary>
public sealed record PinTagPayload(
    string Tag,
    bool IsPinned);

/// <summary>
/// 单条不可变同步修订。
/// </summary>
public sealed record SyncRevision(
    int Schema,
    string VaultId,
    SyncEntityType EntityType,
    string EntityId,
    string RevisionId,
    string[] ParentIds,
    string OperationId,
    string DeviceId,
    DateTimeOffset CreatedAt,
    SyncRevisionKind Kind,
    CardSyncPayload? Card,
    PinTagPayload? PinTag,
    string PayloadHash);

/// <summary>
/// 修订包（packs/ab/cd/&lt;sha256&gt;）。
/// </summary>
public sealed record SyncPack(
    int Schema,
    string VaultId,
    string BatchId,
    SyncRevision[] Revisions);

/// <summary>
/// 提交记录中引用的包摘要。
/// </summary>
public sealed record SyncPackRef(
    string Sha256,
    long ByteLength,
    int RevisionCount);

/// <summary>
/// 只追加提交槽位记录（commits/000000/000001.json）。
/// </summary>
public sealed record SyncCommit(
    int Schema,
    string VaultId,
    long Seq,
    string PrevCommitHash,
    string BatchId,
    SyncPackRef[] Packs,
    string BatchDigest,
    DateTimeOffset CreatedAt);

/// <summary>
/// 本地库与云库绑定信息（绝不包含账号密码或明文凭据）。
/// </summary>
public sealed record SyncLocalBinding(
    int Schema,
    string LocalStoreId,
    string AccountFingerprint,
    string MaskedAccount,
    string VaultId,
    SyncCreateMode CreateMode,
    string DeviceId,
    string DeviceAlias,
    DateTimeOffset CreatedAt,
    long VerifiedCursorSeq,
    string VerifiedLastCommitHash,
    DateTimeOffset? LastSuccessfulSyncAt,
    bool IsPaused,
    long SessionEpoch,
    bool SuppressAutoImport = false);

/// <summary>
/// 同步运行状态枚举。
/// </summary>
public enum SyncStateKind
{
    Disabled,
    Idle,
    Checking,
    Previewing,
    BackingUp,
    Uploading,
    Downloading,
    Synced,
    Paused,
    Offline,
    RateLimited,
    AuthError,
    ConflictPending,
    MassDeleteConfirm,
    StorageFull,
    IntegrityError,
    Error
}

/// <summary>
/// 供主窗口与浮窗共用的同步状态快照。
/// </summary>
public sealed record SyncStatusSnapshot(
    SyncStateKind State,
    string Title,
    string Detail,
    string MaskedAccount = "",
    int PendingCount = 0,
    int CompletedCount = 0,
    int TotalCount = 0,
    int ConflictCount = 0,
    DateTimeOffset? LastSuccessAt = null,
    DateTimeOffset? RetryAt = null,
    string? BackupDirectory = null)
{
    public static SyncStatusSnapshot Disabled { get; } = new(
        SyncStateKind.Disabled,
        "未开启同步",
        "当前仅保存在本机，不会联网上传");
}

/// <summary>
/// 本地库只读健康检查结果。
/// </summary>
public sealed record StoreHealthReport(
    bool IsHealthy,
    bool IsEmpty,
    bool HasMissingIndexWithData,
    bool HasCorruptJson,
    bool HasDuplicateIds,
    bool HasMissingAssets,
    bool HasExternalMarkdownDrift,
    string[] Issues,
    int CardCount,
    int AssetCount,
    long TotalAssetBytes);

/// <summary>
/// 只读连接预览报告（用户确认前不会上传任何卡片）。
/// </summary>
public sealed record SyncPreviewReport(
    bool IsComplete,
    bool RemoteVaultExists,
    string? RemoteVaultId,
    string MaskedAccount,
    int LocalActiveCount,
    int LocalTrashCount,
    long LocalImageBytes,
    int RemoteActiveCount,
    int RemoteTrashCount,
    long RemoteImageBytes,
    int EstimatedUploadCount,
    int EstimatedDownloadCount,
    int IdenticalCount,
    int PossibleConflictCount,
    int VersionsToKeep,
    bool TriggersMassDeleteGuard,
    string[] Blockers,
    string[] Warnings,
    long CapturedLocalSeq,
    long CapturedRemoteSeq,
    string CapturedRemoteLastHash,
    string CapturedAccountFingerprint = "",
    bool RemoteStateUnknown = false);

/// <summary>
/// 冲突分支摘要。
/// </summary>
public sealed record SyncConflictBranch(
    SyncRevision Revision,
    string DeviceAlias,
    string ContentPreview,
    int AttachmentCount,
    bool IsDeleteIntent);

/// <summary>
/// 稳定标识的冲突组。
/// </summary>
public sealed record SyncConflictGroup(
    string ConflictId,
    string VaultId,
    SyncEntityType EntityType,
    string EntityId,
    string[] TipRevisionIds,
    SyncConflictBranch[] Branches,
    bool HasDeleteIntent);

/// <summary>
/// 冲突解决策略。
/// </summary>
public enum ConflictResolutionChoice
{
    KeepBoth,
    UseVersion
}

/// <summary>
/// 大量删除保护检查结果。
/// </summary>
public sealed record MassDeleteAssessment(
    bool RequiresConfirmation,
    int RemovedCount,
    int TotalLibraryCount,
    bool ContainsEmptyTrash,
    string Reason);

/// <summary>
/// 本地持久化事务日志状态。
/// </summary>
public enum JournalEntryState
{
    Prepared,
    Committed,
    Materialized,
    Aborted
}

/// <summary>
/// 本地持久化事务日志条目。
/// </summary>
public sealed record SyncJournalEntry(
    int Schema,
    string TxId,
    string OperationKind,
    JournalEntryState State,
    DateTimeOffset CreatedAt,
    string? BeforeIndexHash,
    string? AfterIndexHash,
    SyncRevision[]? Revisions,
    string[]? EnqueueRevisionIds,
    string[]? DequeueRevisionIds,
    string[]? ProcessedRevisionIds,
    long? NextCursorSeq,
    string? NextLastCommitHash,
    string[]? ProtectedAssetHashes,
    string? EntryChecksum = null);

/// <summary>
/// 远端对象只创建结果。
/// </summary>
public enum CloudPutStatus
{
    Created,
    AlreadyExistedMatch,
    ConflictDifferent,
    AuthError,
    RateLimited,
    StorageFull,
    PayloadTooLarge,
    NetworkError,
    ServerError
}

public sealed record CloudPutResult(
    CloudPutStatus Status,
    int HttpStatusCode,
    string? ETag = null,
    DateTimeOffset? RetryAfter = null,
    string? ErrorMessage = null);

public enum CloudGetStatus
{
    Found,
    NotFound,
    AuthError,
    RateLimited,
    NetworkError,
    InvalidResponse,
    ServerError
}

public sealed record CloudGetResult(
    CloudGetStatus Status,
    int HttpStatusCode,
    byte[]? Content = null,
    string? ETag = null,
    DateTimeOffset? RetryAfter = null,
    string? ErrorMessage = null);

public sealed record CloudListResult(
    bool Success,
    int HttpStatusCode,
    string[] RelativeNames,
    bool PossiblyTruncated,
    DateTimeOffset? RetryAfter = null,
    string? ErrorMessage = null);

/// <summary>
/// 固定白名单祖先目录只读探测状态。
/// </summary>
public enum CloudCollectionProbeStatus
{
    ExistsCollection,
    ExistsNonCollection,
    NotFound,
    AuthError,
    RateLimited,
    NetworkError,
    ConflictOrError
}

public sealed record CloudCollectionProbeResult(
    CloudCollectionProbeStatus Status,
    int HttpStatusCode,
    DateTimeOffset? RetryAfter = null,
    string? ErrorMessage = null,
    string? DavError = null);
