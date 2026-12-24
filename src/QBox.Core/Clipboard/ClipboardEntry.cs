namespace QBox.Core.Clipboard;

/// <summary>
/// 剪贴板历史条目的内容类型。
/// </summary>
public enum ClipboardEntryKind
{
    Text = 0,
    Html = 1,
    Image = 2,
    Files = 3
}

/// <summary>
/// 剪贴板界面的类型筛选条件。
/// </summary>
public enum ClipboardFilterKind
{
    All = 0,
    Text = 1,
    Image = 2,
    Files = 3
}

/// <summary>
/// 剪贴板采集体积与保留策略默认限制。
/// </summary>
public static class ClipboardLimits
{
    public const int InlineTextThresholdBytes = 4 * 1024;
    public const int MaxTextBytes = 2 * 1024 * 1024;
    public const int MaxImageBytes = 20 * 1024 * 1024;
    public const int MaxHtmlBytes = 4 * 1024 * 1024;
    public const int MaxFilesCount = 2000;
    public const int DefaultMaxEntries = 500;
    public const int DefaultRetentionDays = 30;
    public const int SummaryMaxLength = 160;
}

/// <summary>
/// 从系统剪贴板采集到的原始待入库数据。
/// </summary>
public sealed record ClipboardCapture(
    ClipboardEntryKind Kind,
    string? Text = null,
    byte[]? HtmlBytes = null,
    byte[]? ImageBytes = null,
    int ImageWidth = 0,
    int ImageHeight = 0,
    string[]? Files = null,
    string? SourceApp = null);

/// <summary>
/// 持久化与内存中共享的轻量剪贴板历史元数据；大文本、HTML 与图片正文落盘到 blobs 目录。
/// </summary>
public sealed record ClipboardEntry
{
    public required string Id { get; init; }
    public required ClipboardEntryKind Kind { get; init; }
    public required string Hash { get; init; }
    public required string Summary { get; init; }
    public string? InlineText { get; init; }
    public string? TextBlobName { get; init; }
    public string? PayloadBlobName { get; init; }
    public string[]? Files { get; init; }
    public int ImageWidth { get; init; }
    public int ImageHeight { get; init; }
    public long ByteSize { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public bool IsPinned { get; init; }
    public string? SourceApp { get; init; }
}

/// <summary>
/// 剪贴板备份导出结果统计。
/// </summary>
public readonly record struct ClipboardExportResult(int TotalCount, int PinnedCount);

/// <summary>
/// 剪贴板备份合并导入结果统计。
/// </summary>
public readonly record struct ClipboardImportResult(
    int AddedCount,
    int MergedCount,
    int TotalCount,
    int CorruptedCount = 0,
    int PrunedCount = 0);
