namespace QBox.Core.Notes.Sync;

/// <summary>
/// 唯一权威同步结果分类（取代仅返回 bool 的接口，仅 Verified 可更新 LastSuccessfulSyncAt）。
/// </summary>
public enum SyncResultKind
{
    Verified,
    Pending,
    Checking,
    NeedsReview,
    IntegrityBlocked,
    Unauthorized,
    RateLimited,
    Offline,
    Paused,
    Detached,
    Failed
}

/// <summary>
/// 结构化同步执行结果。
/// </summary>
public sealed record SyncResult(
    SyncResultKind Kind,
    string Message,
    long VerifiedCursorSeq = 0,
    int PendingCount = 0,
    int ConflictCount = 0,
    string? ErrorCode = null,
    DateTimeOffset? RetryAt = null)
{
    public bool IsFullyVerified => Kind == SyncResultKind.Verified;
}

/// <summary>
/// 脱敏同步记录事件（严禁包含正文、邮箱全文、凭据或个人本地路径）。
/// </summary>
public sealed record SyncEventRecord(
    long Id,
    DateTimeOffset OccurredAt,
    string Direction,
    string Stage,
    SyncResultKind Result,
    int ItemCount,
    long DurationMs,
    string? ErrorCode = null,
    string? VerifiedRange = null,
    DateTimeOffset? RetryAt = null);

/// <summary>
/// 远端完整性深检状态。
/// </summary>
public sealed record DeepCheckStatus(
    bool Completed,
    long VerifiedFromSeq,
    long VerifiedToSeq,
    long TargetWatermark,
    string[] MissingItems,
    DateTimeOffset? LastFullVerifiedAt);

/// <summary>
/// 完整性异常持久化记录（跨重启保留直到修复并重新核验通过）。
/// </summary>
public sealed record IntegrityIssueRecord(
    string IssueId,
    DateTimeOffset DetectedAt,
    string Kind,
    string Detail,
    long? AffectedSeq,
    bool IsResolved);

/// <summary>
/// 本地 SQLite 事务库的稳定身份元数据（单库绑定固定所有者，禁止换账号复用）。
/// </summary>
public sealed record NoteLibraryIdentity(
    string LocalStoreId,
    string AccountFingerprint,
    string MaskedAccount,
    string VaultId,
    string DeviceId,
    string DeviceAlias,
    long Generation,
    int SchemaVersion,
    bool IsPaused,
    DateTimeOffset CreatedAt);

/// <summary>
/// 库注册表中的单条记录（按账号/库物理隔离目录）。
/// </summary>
public sealed record LibraryRegistryEntry(
    string LocalStoreId,
    string LibraryDirectory,
    string AccountFingerprint,
    string MaskedAccount,
    string VaultId,
    string DeviceAlias,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastOpenedAt);

/// <summary>
/// O(1) 投影统计快照（供 UI 直接展示，严禁在 UI 线程扫描磁盘读图）。
/// </summary>
public sealed record LibraryMetrics(
    int ActiveCards,
    int UniqueImages,
    int TrashCards,
    int PendingRevisions);

/// <summary>
/// 同步库事务命令类型。
/// </summary>
public enum NoteCommandKind
{
    PutCard,
    TrashCard,
    RestoreCard,
    RemoveCard,
    SetPinTag,
    ResolveConflict,
    ApplyInboundCommit
}

/// <summary>
/// 统一本地写命令（携带稳定 operationId 与打开时的预期父修订）。
/// </summary>
public sealed record NoteWriteCommand(
    string OperationId,
    NoteCommandKind Kind,
    string EntityId,
    string[] ExpectedParentIds,
    CardSyncPayload? Card,
    PinTagPayload? PinTag,
    SyncRevisionKind RevisionKind,
    DateTimeOffset Timestamp,
    string? SourceNote = null);

/// <summary>
/// 同步库统一事务存储契约。
/// </summary>
public interface INoteLibrary : IDisposable
{
    NoteLibraryIdentity Identity { get; }
    string DatabasePath { get; }
    string LibraryDirectory { get; }

    /// <summary>执行原子写命令：同时提交修订、父关系、投影、BLOB 引用、Outbox 与 generation。</summary>
    SyncRevision ExecuteCommand(NoteWriteCommand command);

    /// <summary>幂等写入不可变图片 BLOB（按完整 SHA-256 去重）。</summary>
    string SaveBlob(byte[] bytes, string extension);

    /// <summary>读取并校验指定完整 SHA-256 的图片 BLOB 字节。</summary>
    byte[]? GetVerifiedBlob(string sha256);

    /// <summary>读取当前投影卡片列表。</summary>
    NoteCard[] GetCurrentCards();

    /// <summary>读取置顶标签列表。</summary>
    string[] GetPinnedTags();

    /// <summary>读取 O(1) 投影统计（含唯一图片完整哈希计数）。</summary>
    LibraryMetrics GetMetrics();

    /// <summary>读取待发队列（按入队顺序）。</summary>
    SyncRevision[] GetPendingOutbox();

    /// <summary>从历史修订恢复为新卡片（必须先完整校验全部引用图片字节，缺图或损坏直接失败）。</summary>
    (bool Success, string Message, NoteCard? Card) RestoreRevisionAsNewCard(string revisionId);

    /// <summary>记录脱敏同步事件。</summary>
    void RecordSyncEvent(SyncEventRecord evt);

    /// <summary>获取最近同步事件记录。</summary>
    SyncEventRecord[] GetRecentSyncEvents(int limit = 30);

    /// <summary>记录或获取持久化完整性异常。</summary>
    void RecordIntegrityIssue(IntegrityIssueRecord issue);
    IntegrityIssueRecord[] GetOpenIntegrityIssues();

    /// <summary>更新本机设备别名（1–24 个可见字符，禁止控制字符）。</summary>
    void UpdateDeviceAlias(string alias);
}
