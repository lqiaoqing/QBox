namespace QBox.Core.Notes;

/// <summary>
/// 速记卡片视图筛选类型。
/// </summary>
public enum NoteFilterKind
{
    All,
    Untagged,
    Pinned,
    Todo,
    Image,
    Code,
    Archived,
    Trash
}

/// <summary>
/// 速记卡片排序方式。
/// </summary>
public enum NoteSortKind
{
    UpdatedDesc,
    CreatedDesc,
    CreatedAsc,
    WordCountDesc
}

/// <summary>
/// 速记卡片查询条件。
/// </summary>
public sealed record NoteQuery(
    string? Text = null,
    NoteFilterKind Filter = NoteFilterKind.All,
    string? Tag = null,
    NoteSortKind Sort = NoteSortKind.UpdatedDesc);

/// <summary>
/// 聚合后的标签计数项。
/// </summary>
public sealed record NoteTagCount(string Tag, int Count, bool IsPinned = false);

/// <summary>
/// 标签重命名操作状态。
/// </summary>
public enum TagRenameStatus
{
    Success,
    Duplicate,
    Invalid,
    Unchanged
}

/// <summary>
/// 标签重命名结果。
/// </summary>
public sealed record TagRenameResult(TagRenameStatus Status, int UpdatedCards);

/// <summary>
/// 速记侧栏各视图的实时计数汇总。
/// </summary>
public sealed record NoteStats(
    int All,
    int Untagged,
    int Pinned,
    int Todo,
    int Image,
    int Code,
    int Archived,
    int Trash);

/// <summary>
/// 单张速记卡片的不可变数据模型（向后兼容旧版 index.json）。
/// </summary>
public sealed record NoteCard(
    string Id,
    string Content,
    string[] Tags,
    string[] Attachments,
    string SourceTitle,
    bool IsPinned,
    bool IsArchived,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool HasTodo,
    bool HasUnfinishedTodo,
    bool HasCodeBlock,
    bool IsDeleted = false,
    DateTimeOffset? DeletedAt = null)
{
    public bool HasImage => Attachments.Length > 0 || NoteMarkdownParser.HasInlineImage(Content);
    public int WordCount => NoteMarkdownParser.CountWords(Content);
}

/// <summary>
/// 速记未发送草稿（独立保存在 draft.json，避免每次按键重写 settings.json，同时保留待发送图片附件）。
/// </summary>
public sealed record NoteDraft(string Text, string[] Attachments)
{
    public static NoteDraft Empty { get; } = new("", []);
}

/// <summary>
/// 速记索引快照（用于 index.json 原子持久化，向后兼容旧版缺省 PinnedTags）。
/// </summary>
internal sealed record NotesIndexSnapshot(int Version, NoteCard[] Cards, string[]? PinnedTags = null);

/// <summary>
/// Markdown 块级元素类型。
/// </summary>
public enum NoteBlockKind
{
    Paragraph,
    Heading,
    Quote,
    Bullet,
    OrderedList,
    Todo,
    CodeBlock,
    Divider,
    Table,
    Image
}

/// <summary>
/// 解析后的 Markdown 块级节点。
/// </summary>
public sealed record NoteBlock(
    NoteBlockKind Kind,
    string Text,
    int LineIndex,
    int Level = 0,
    bool IsChecked = false,
    string? Language = null,
    int OrderNumber = 0,
    string[][]? TableRows = null,
    string? ImagePath = null,
    int ListDepth = 0,
    string[]? ColumnAlignments = null,
    int? ImageWidth = null);

/// <summary>
/// Markdown 行内样式组合标记（支持加粗、斜体、下划线、高亮、删除线等任意嵌套组合）。
/// </summary>
[Flags]
public enum NoteInlineStyle
{
    None = 0,
    Bold = 1 << 0,
    Underline = 1 << 1,
    Highlight = 1 << 2,
    Strike = 1 << 3,
    Code = 1 << 4,
    Italic = 1 << 5
}

/// <summary>
/// Markdown 行内元素类型。
/// </summary>
public enum NoteInlineKind
{
    Text,
    Tag,
    Link
}

/// <summary>
/// 解析后的 Markdown 行内片段，可同时携带多种组合样式；命名链接时 Url 为目标地址，多色高亮时 HighlightColor 为色名。
/// </summary>
public sealed record NoteInline(
    NoteInlineKind Kind,
    string Text,
    NoteInlineStyle Style = NoteInlineStyle.None,
    string? Url = null,
    string? HighlightColor = null);
