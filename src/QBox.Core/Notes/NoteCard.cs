namespace QBox.Core.Notes;

/// <summary>
/// 速记卡片视图筛选类型。
/// </summary>
public enum NoteFilterKind
{
    All,
    Inbox,
    Pinned,
    Todo,
    Image,
    Code,
    Archived
}

/// <summary>
/// 速记卡片查询条件。
/// </summary>
public sealed record NoteQuery(
    string? Text = null,
    NoteFilterKind Filter = NoteFilterKind.All,
    string? Tag = null);

/// <summary>
/// 聚合后的标签计数项。
/// </summary>
public sealed record NoteTagCount(string Tag, int Count);

/// <summary>
/// 速记侧栏各视图的实时计数汇总。
/// </summary>
public sealed record NoteStats(
    int All,
    int Inbox,
    int Pinned,
    int Todo,
    int Image,
    int Code,
    int Archived);

/// <summary>
/// 单张速记卡片的不可变数据模型。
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
    bool HasCodeBlock)
{
    public bool HasImage => Attachments.Length > 0;
}

/// <summary>
/// 速记索引快照（用于 index.json 原子持久化）。
/// </summary>
internal sealed record NotesIndexSnapshot(int Version, NoteCard[] Cards);

/// <summary>
/// Markdown 块级元素类型。
/// </summary>
public enum NoteBlockKind
{
    Paragraph,
    Heading,
    Quote,
    Bullet,
    Todo,
    CodeBlock,
    Divider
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
    string? Language = null);

/// <summary>
/// Markdown 行内元素类型。
/// </summary>
public enum NoteInlineKind
{
    Text,
    Bold,
    Highlight,
    Code,
    Strike,
    Tag,
    Link
}

/// <summary>
/// 解析后的 Markdown 行内片段。
/// </summary>
public sealed record NoteInline(NoteInlineKind Kind, string Text);
