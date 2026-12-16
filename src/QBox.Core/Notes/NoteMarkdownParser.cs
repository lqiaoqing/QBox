using System.Text;
using System.Text.RegularExpressions;

namespace QBox.Core.Notes;

/// <summary>
/// 轻量 Markdown 与行内标签解析器：支持嵌套组合样式、有序/无序列表、待办原地翻转与可读字数统计。
/// </summary>
public static partial class NoteMarkdownParser
{
    // 统一标签匹配边界：跳过 URL 锚点（https://...#sec）与代码块，支持行首、空白、标点、格式符号或中文后紧跟 #标签。
    [GeneratedRegex(@"https?://[^\s<>()""'）)】]+|(?<![A-Za-z0-9_/#])#([\p{L}\p{N}_/\-]+)", RegexOptions.Multiline)]
    private static partial Regex TagOrUrlRegex();

    [GeneratedRegex(@"^(\s*[-*]\s+)\[([ xX])\](\s+.*)$")]
    private static partial Regex TodoLineRegex();

    [GeneratedRegex(@"^(\s*)(\d+)\.\s+(.*)$")]
    private static partial Regex OrderedLineRegex();

    [GeneratedRegex(@"(https?://[^\s<>()""'）)】]+|(?<![A-Za-z0-9_/#])#[\p{L}\p{N}_/\-]+)")]
    private static partial Regex LeafTokenRegex();

    // 匹配独立行内本地图片语法：![alt](assets/xxxx.png)
    [GeneratedRegex(@"^!\[([^\]]*)\]\((assets/[A-Za-z0-9_\-./]+)\)$")]
    private static partial Regex InlineImageLineRegex();

    [GeneratedRegex(@"!\[[^\]]*\]\((assets/[A-Za-z0-9_\-./]+)\)")]
    private static partial Regex InlineImageAnyRegex();

    /// <summary>
    /// 提取正文中引用的所有本地行内图片相对路径（assets/...，自动跳过围栏代码块）。
    /// </summary>
    public static string[] ExtractInlineImagePaths(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown) || !markdown.Contains("assets/", StringComparison.Ordinal)) return [];
        var lines = NormalizeLineEndings(markdown).Split('\n');
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inCode = false;

        foreach (var line in lines)
        {
            if (IsFenceLine(line))
            {
                inCode = !inCode;
                continue;
            }
            if (inCode) continue;
            foreach (Match match in InlineImageAnyRegex().Matches(line))
            {
                var rel = match.Groups[1].Value.Trim().Replace('\\', '/');
                if (rel.Length > 0 && !rel.Contains("..", StringComparison.Ordinal) && seen.Add(rel))
                    paths.Add(rel);
            }
        }
        return [.. paths];
    }

    public static bool HasInlineImage(string? markdown) => ExtractInlineImagePaths(markdown).Length > 0;

    /// <summary>
    /// 从正文中提取去重后的 #标签列表（自动跳过围栏代码块与 URL 锚点）。
    /// </summary>
    public static string[] ExtractTags(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return [];
        var lines = NormalizeLineEndings(markdown).Split('\n');
        var tags = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inCode = false;

        foreach (var line in lines)
        {
            if (IsFenceLine(line))
            {
                inCode = !inCode;
                continue;
            }
            if (inCode) continue;

            foreach (Match match in TagOrUrlRegex().Matches(line))
            {
                if (!match.Groups[1].Success) continue;
                var tag = match.Groups[1].Value.Trim('/');
                if (tag.Length == 0 || tag.Length > 48) continue;
                if (seen.Add(tag)) tags.Add(tag);
            }
        }
        return [.. tags];
    }

    /// <summary>
    /// 使用与 ExtractTags 完全一致的边界规则替换正文中的 #oldTag 为 #newTag（自动跳过代码块与 URL 锚点）。
    /// </summary>
    public static string ReplaceTag(string markdown, string oldTag, string newTag)
    {
        if (string.IsNullOrEmpty(markdown)) return markdown;
        var src = oldTag.Trim().TrimStart('#').Trim('/');
        var dst = newTag.Trim().TrimStart('#').Trim('/');
        if (src.Length == 0 || dst.Length == 0) return markdown;

        var lines = NormalizeLineEndings(markdown).Split('\n');
        var inCode = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (IsFenceLine(lines[i]))
            {
                inCode = !inCode;
                continue;
            }
            if (inCode) continue;
            lines[i] = TagOrUrlRegex().Replace(lines[i], match =>
            {
                if (!match.Groups[1].Success) return match.Value;
                var matched = match.Groups[1].Value.Trim('/');
                return string.Equals(matched, src, StringComparison.OrdinalIgnoreCase)
                    ? "#" + dst
                    : match.Value;
            });
        }
        return string.Join('\n', lines);
    }

    /// <summary>
    /// 使用与 ExtractTags 完全一致的边界规则移除正文中的 #tag（自动跳过代码块与 URL 锚点）。
    /// </summary>
    public static string RemoveTag(string markdown, string tag)
    {
        if (string.IsNullOrEmpty(markdown)) return markdown;
        var target = tag.Trim().TrimStart('#').Trim('/');
        if (target.Length == 0) return markdown;

        var lines = NormalizeLineEndings(markdown).Split('\n');
        var inCode = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (IsFenceLine(lines[i]))
            {
                inCode = !inCode;
                continue;
            }
            if (inCode) continue;
            var replaced = TagOrUrlRegex().Replace(lines[i], match =>
            {
                if (!match.Groups[1].Success) return match.Value;
                var matched = match.Groups[1].Value.Trim('/');
                return string.Equals(matched, target, StringComparison.OrdinalIgnoreCase)
                    ? ""
                    : match.Value;
            });
            while (replaced.Contains("  ", StringComparison.Ordinal))
                replaced = replaced.Replace("  ", " ", StringComparison.Ordinal);
            lines[i] = replaced.TrimEnd();
        }
        return string.Join('\n', lines).Trim();
    }

    /// <summary>
    /// 将 Markdown 正文转换为去除格式标记（**、<u>、==、~~、`、```）的干净纯文本，
    /// 保留换行、列表前缀、待办状态与 #标签，适用于常规「复制」与「回贴」。
    /// </summary>
    public static string ToPlainText(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return "";
        var blocks = ParseBlocks(markdown);
        if (blocks.Count == 0) return "";
        var lines = new List<string>(blocks.Count);
        foreach (var block in blocks)
        {
            switch (block.Kind)
            {
                case NoteBlockKind.Divider:
                    lines.Add("---");
                    break;
                case NoteBlockKind.Image:
                    if (!string.IsNullOrWhiteSpace(block.Text))
                        lines.Add($"[图片: {block.Text}]");
                    break;
                case NoteBlockKind.CodeBlock:
                    lines.Add(block.Text);
                    break;
                case NoteBlockKind.Todo:
                    lines.Add(new string(' ', block.ListDepth * 2) + (block.IsChecked ? "[x] " : "[ ] ") + FlattenInlines(block.Text));
                    break;
                case NoteBlockKind.Bullet:
                    lines.Add(new string(' ', block.ListDepth * 2) + "• " + FlattenInlines(block.Text));
                    break;
                case NoteBlockKind.OrderedList:
                    lines.Add(new string(' ', block.ListDepth * 2) + $"{block.OrderNumber}. " + FlattenInlines(block.Text));
                    break;
                case NoteBlockKind.Quote:
                    lines.Add(FlattenInlines(block.Text));
                    break;
                case NoteBlockKind.Table:
                    if (block.TableRows != null)
                    {
                        foreach (var row in block.TableRows)
                            lines.Add(string.Join(" | ", row.Select(FlattenInlines)));
                    }
                    break;
                default:
                    lines.Add(FlattenInlines(block.Text));
                    break;
            }
        }
        return string.Join('\n', lines);
    }

    private static string FlattenInlines(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var inline in ParseInlines(text))
        {
            if (inline.Kind == NoteInlineKind.Tag) sb.Append('#').Append(inline.Text);
            else sb.Append(inline.Text);
        }
        return sb.ToString();
    }

    /// <summary>
    /// 统计去除 Markdown 语法标记与空白后的可读字数。
    /// </summary>
    public static int CountWords(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return 0;
        var count = 0;
        foreach (var block in ParseBlocks(markdown))
        {
            if (block.Kind is NoteBlockKind.Divider or NoteBlockKind.Image) continue;
            if (block.Kind == NoteBlockKind.CodeBlock)
            {
                foreach (var ch in block.Text)
                    if (!char.IsWhiteSpace(ch)) count++;
                continue;
            }
            if (block.Kind == NoteBlockKind.Table)
            {
                if (block.TableRows != null)
                {
                    foreach (var row in block.TableRows)
                    {
                        foreach (var cell in row)
                        {
                            foreach (var inline in ParseInlines(cell))
                                foreach (var ch in inline.Text)
                                    if (!char.IsWhiteSpace(ch)) count++;
                        }
                    }
                }
                continue;
            }
            foreach (var inline in ParseInlines(block.Text))
            {
                foreach (var ch in inline.Text)
                    if (!char.IsWhiteSpace(ch)) count++;
            }
        }
        return count;
    }

    /// <summary>
    /// 统计正文中的待办与代码块特征，用于卡片筛选角标与分类过滤。
    /// </summary>
    public static (bool HasTodo, bool HasUnfinishedTodo, bool HasCodeBlock) AnalyzeFeatures(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return (false, false, false);
        var lines = NormalizeLineEndings(markdown).Split('\n');
        var inCode = false;
        var hasTodo = false;
        var hasUnfinished = false;
        var hasCode = false;

        foreach (var line in lines)
        {
            if (IsFenceLine(line))
            {
                inCode = !inCode;
                hasCode = true;
                continue;
            }
            if (inCode) continue;

            var todo = TodoLineRegex().Match(line);
            if (!todo.Success) continue;
            hasTodo = true;
            if (todo.Groups[2].Value == " ") hasUnfinished = true;
        }
        return (hasTodo, hasUnfinished, hasCode);
    }

    /// <summary>
    /// 将 Markdown 正文解析为块级节点列表，保留精确行号以支持待办点击回写。
    /// </summary>
    public static IReadOnlyList<NoteBlock> ParseBlocks(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return [];
        var lines = NormalizeLineEndings(markdown).Split('\n');
        var blocks = new List<NoteBlock>();
        // 用实际缩进列识别层级，兼容两空格、三空格及多位序号。
        var indents = new Stack<int>();
        int Depth(string raw, int index)
        {
            if (blocks.Count == 0 || blocks[^1].LineIndex != index - 1 ||
                blocks[^1].Kind is not (NoteBlockKind.Todo or NoteBlockKind.OrderedList or NoteBlockKind.Bullet))
                indents.Clear();
            var width = raw[..(raw.Length - raw.TrimStart().Length)].Replace("\t", "    ").Length;
            while (indents.Count > 0 && indents.Peek() > width) indents.Pop();
            if (indents.Count == 0 || indents.Peek() < width) indents.Push(width);
            return indents.Count - 1;
        }

        var i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            if (IsFenceLine(line))
            {
                var startLine = i;
                var language = line.TrimStart()[3..].Trim();
                var buffer = new StringBuilder();
                i++;
                while (i < lines.Length && !IsFenceLine(lines[i]))
                {
                    if (buffer.Length > 0) buffer.Append('\n');
                    buffer.Append(lines[i]);
                    i++;
                }
                if (i < lines.Length) i++;
                blocks.Add(new NoteBlock(NoteBlockKind.CodeBlock, buffer.ToString(), startLine, Language: language));
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                i++;
                continue;
            }

            var trimmed = line.Trim();
            if (trimmed is "---" or "***" or "___")
            {
                blocks.Add(new NoteBlock(NoteBlockKind.Divider, "", i));
                i++;
                continue;
            }

            var imgMatch = InlineImageLineRegex().Match(trimmed);
            if (imgMatch.Success)
            {
                var rel = imgMatch.Groups[2].Value.Trim().Replace('\\', '/');
                if (!rel.Contains("..", StringComparison.Ordinal))
                {
                    // 宽度写在替代文本末尾，附件路径保持不变。0 表示随正文宽度适配。
                    var alt = imgMatch.Groups[1].Value;
                    var split = alt.LastIndexOf('|');
                    int? width = null;
                    if (split >= 0)
                    {
                        var suffix = alt[(split + 1)..];
                        if (suffix == "100%") width = 0;
                        else if (suffix.Length is >= 2 and <= 4 && suffix.All(char.IsAsciiDigit) &&
                                 int.TryParse(suffix, out var size) && size is >= 48 and <= 4096) width = size;
                        if (width.HasValue) alt = alt[..split];
                    }
                    blocks.Add(new NoteBlock(NoteBlockKind.Image, alt.Trim(), i, ImagePath: rel, ImageWidth: width));
                    i++;
                    continue;
                }
            }

            var todo = TodoLineRegex().Match(line);
            if (todo.Success)
            {
                var isChecked = !string.Equals(todo.Groups[2].Value, " ", StringComparison.Ordinal);
                blocks.Add(new NoteBlock(NoteBlockKind.Todo, todo.Groups[3].Value.TrimStart(), i, IsChecked: isChecked, ListDepth: Depth(line, i)));
                i++;
                continue;
            }

            var ordered = OrderedLineRegex().Match(line);
            if (ordered.Success && int.TryParse(ordered.Groups[2].Value, out var orderNum))
            {
                blocks.Add(new NoteBlock(NoteBlockKind.OrderedList, ordered.Groups[3].Value, i, OrderNumber: orderNum, ListDepth: Depth(line, i)));
                i++;
                continue;
            }

            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                blocks.Add(new NoteBlock(NoteBlockKind.Heading, line[4..].Trim(), i, Level: 3));
                i++;
                continue;
            }
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                blocks.Add(new NoteBlock(NoteBlockKind.Heading, line[3..].Trim(), i, Level: 2));
                i++;
                continue;
            }
            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                blocks.Add(new NoteBlock(NoteBlockKind.Heading, line[2..].Trim(), i, Level: 1));
                i++;
                continue;
            }
            if (line.StartsWith("> ", StringComparison.Ordinal) || trimmed == ">")
            {
                var quoteText = line.Length > 2 ? line[2..] : "";
                blocks.Add(new NoteBlock(NoteBlockKind.Quote, quoteText, i));
                i++;
                continue;
            }
            // GFM 管道表格：首行表头 + 次行 --- 分隔行 + 后续数据行
            if (i + 1 < lines.Length && TrySplitTableRow(line, out var headerCells) && TryTableAlignments(lines[i + 1], headerCells.Length, out var alignments))
            {
                var startLine = i;
                var rows = new List<string[]> { headerCells };
                i += 2;
                while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]) && TrySplitTableRow(lines[i], out var dataCells))
                {
                    rows.Add(dataCells);
                    i++;
                }
                var colCount = rows.Max(r => r.Length);
                for (var r = 0; r < rows.Count; r++)
                {
                    if (rows[r].Length < colCount)
                    {
                        var padded = new string[colCount];
                        Array.Copy(rows[r], padded, rows[r].Length);
                        for (var c = rows[r].Length; c < colCount; c++) padded[c] = "";
                        rows[r] = padded;
                    }
                }
                blocks.Add(new NoteBlock(NoteBlockKind.Table, "", startLine, TableRows: [.. rows], ColumnAlignments: alignments));
                continue;
            }

            var bullet = line.TrimStart();
            if (bullet.StartsWith("- ", StringComparison.Ordinal) || bullet.StartsWith("* ", StringComparison.Ordinal))
            {
                blocks.Add(new NoteBlock(NoteBlockKind.Bullet, bullet[2..], i, ListDepth: Depth(line, i)));
                i++;
                continue;
            }

            blocks.Add(new NoteBlock(NoteBlockKind.Paragraph, line, i));
            i++;
        }

        return blocks;
    }

    /// <summary>
    /// 递归解析单行文本，支持加粗、下划线、荧光高亮、删除线任意嵌套组合以及行内代码、链接与 #标签。
    /// </summary>
    public static IReadOnlyList<NoteInline> ParseInlines(string text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var result = new List<NoteInline>();
        ParseInlineRecursive(text, NoteInlineStyle.None, null, result);
        return result;
    }

    private static void ParseInlineRecursive(string text, NoteInlineStyle inherited, string? highlightColor, List<NoteInline> output)
    {
        var i = 0;
        var plainStart = 0;

        void FlushPlain(int end)
        {
            if (end <= plainStart) return;
            EmitLeafTokens(text[plainStart..end], inherited, highlightColor, output);
        }

        while (i < text.Length)
        {
            // 行内代码内部不做嵌套解析
            if (text[i] == '`')
            {
                var close = text.IndexOf('`', i + 1);
                if (close > i + 1)
                {
                    FlushPlain(i);
                    output.Add(new NoteInline(NoteInlineKind.Text, text[(i + 1)..close], inherited | NoteInlineStyle.Code, HighlightColor: highlightColor));
                    i = close + 1;
                    plainStart = i;
                    continue;
                }
            }

            if (TryMatchNamedLink(text, i, out var linkLabel, out var linkUrl, out var linkNext))
            {
                FlushPlain(i);
                output.Add(new NoteInline(NoteInlineKind.Link, linkLabel, inherited, linkUrl, highlightColor));
                i = linkNext;
                plainStart = i;
                continue;
            }

            // 与编辑器的序列化顺序一致，先识别整组粗斜体，避免单个星号落入正文。
            if (TryMatchDelimited(text, i, "***", "***", out var innerEnd, out var nextIndex))
            {
                FlushPlain(i);
                ParseInlineRecursive(text[(i + 3)..innerEnd], inherited | NoteInlineStyle.Bold | NoteInlineStyle.Italic, highlightColor, output);
                i = nextIndex;
                plainStart = i;
                continue;
            }
            if (TryMatchDelimited(text, i, "**", "**", out innerEnd, out nextIndex))
            {
                FlushPlain(i);
                ParseInlineRecursive(text[(i + 2)..innerEnd], inherited | NoteInlineStyle.Bold, highlightColor, output);
                i = nextIndex;
                plainStart = i;
                continue;
            }
            if (TryMatchSingleAsteriskItalic(text, i, out innerEnd, out nextIndex))
            {
                FlushPlain(i);
                ParseInlineRecursive(text[(i + 1)..innerEnd], inherited | NoteInlineStyle.Italic, highlightColor, output);
                i = nextIndex;
                plainStart = i;
                continue;
            }
            if (TryMatchDelimited(text, i, "==", "==", out innerEnd, out nextIndex))
            {
                FlushPlain(i);
                var rawInner = text[(i + 2)..innerEnd];
                var hlColor = "yellow";
                var innerContent = ExtractHighlightColorPrefix(rawInner, out var parsedColor)
                    ? rawInner[(parsedColor.Length + 2)..]
                    : rawInner;
                if (!string.IsNullOrEmpty(parsedColor)) hlColor = parsedColor;
                ParseInlineRecursive(innerContent, inherited | NoteInlineStyle.Highlight, hlColor, output);
                i = nextIndex;
                plainStart = i;
                continue;
            }
            if (TryMatchDelimited(text, i, "<u>", "</u>", out innerEnd, out nextIndex))
            {
                FlushPlain(i);
                ParseInlineRecursive(text[(i + 3)..innerEnd], inherited | NoteInlineStyle.Underline, highlightColor, output);
                i = nextIndex;
                plainStart = i;
                continue;
            }
            if (TryMatchDelimited(text, i, "~~", "~~", out innerEnd, out nextIndex))
            {
                FlushPlain(i);
                ParseInlineRecursive(text[(i + 2)..innerEnd], inherited | NoteInlineStyle.Strike, highlightColor, output);
                i = nextIndex;
                plainStart = i;
                continue;
            }

            i++;
        }

        FlushPlain(text.Length);
    }

    private static bool ExtractHighlightColorPrefix(string raw, out string colorName)
    {
        colorName = "";
        if (raw.Length < 4 || raw[0] != '[') return false;
        var close = raw.IndexOf(']', 1);
        if (close <= 1 || close >= raw.Length - 1) return false;
        var candidate = raw[1..close].ToLowerInvariant();
        if (candidate is "yellow" or "green" or "blue" or "pink" or "purple")
        {
            colorName = candidate;
            return true;
        }
        return false;
    }

    private static bool TryMatchDelimited(string text, int start, string open, string close, out int innerEnd, out int nextIndex)
    {
        innerEnd = -1;
        nextIndex = -1;
        if (!text.AsSpan(start).StartsWith(open, StringComparison.Ordinal)) return false;
        var searchFrom = start + open.Length;
        var closeIdx = text.IndexOf(close, searchFrom, StringComparison.Ordinal);
        if (closeIdx <= searchFrom) return false;
        innerEnd = closeIdx;
        nextIndex = closeIdx + close.Length;
        return true;
    }

    private static void EmitLeafTokens(string segment, NoteInlineStyle style, string? highlightColor, List<NoteInline> output)
    {
        var cursor = 0;
        foreach (Match match in LeafTokenRegex().Matches(segment))
        {
            if (match.Index > cursor)
                output.Add(new NoteInline(NoteInlineKind.Text, segment[cursor..match.Index], style, HighlightColor: highlightColor));

            var val = match.Value;
            if (val.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || val.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                output.Add(new NoteInline(NoteInlineKind.Link, val, style, HighlightColor: highlightColor));
            else if (val.StartsWith('#') && val.Length > 1)
                output.Add(new NoteInline(NoteInlineKind.Tag, val[1..], style, HighlightColor: highlightColor));
            else
                output.Add(new NoteInline(NoteInlineKind.Text, val, style, HighlightColor: highlightColor));

            cursor = match.Index + match.Length;
        }
        if (cursor < segment.Length)
            output.Add(new NoteInline(NoteInlineKind.Text, segment[cursor..], style, HighlightColor: highlightColor));
    }

    /// <summary>
    /// 原地翻转指定行号的待办勾选状态；若该行不是待办项则返回原文本。
    /// </summary>
    public static string ToggleTodoAtLine(string markdown, int lineIndex)
    {
        if (string.IsNullOrEmpty(markdown) || lineIndex < 0) return markdown;
        var lines = NormalizeLineEndings(markdown).Split('\n');
        if (lineIndex >= lines.Length) return markdown;

        var match = TodoLineRegex().Match(lines[lineIndex]);
        if (!match.Success) return markdown;

        var nextMark = match.Groups[2].Value == " " ? "x" : " ";
        lines[lineIndex] = $"{match.Groups[1].Value}[{nextMark}]{match.Groups[3].Value}";
        return string.Join('\n', lines);
    }

    public static string NormalizeLineEndings(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static bool TryMatchSingleAsteriskItalic(string text, int start, out int innerEnd, out int nextIndex)
    {
        innerEnd = -1;
        nextIndex = -1;
        if (text[start] != '*') return false;
        if (start + 2 >= text.Length) return false;
        // 跳过 ** 与开星号后紧跟空白的情况，避免误匹配加粗或乘号。
        if (text[start + 1] == '*' || char.IsWhiteSpace(text[start + 1])) return false;

        for (var j = start + 1; j < text.Length; j++)
        {
            if (text[j] != '*') continue;
            if (j + 1 < text.Length && text[j + 1] == '*') { j++; continue; }
            if (char.IsWhiteSpace(text[j - 1])) continue;
            innerEnd = j;
            nextIndex = j + 1;
            return true;
        }
        return false;
    }

    private static bool TryMatchNamedLink(string text, int start, out string label, out string url, out int nextIndex)
    {
        label = "";
        url = "";
        nextIndex = -1;
        if (text[start] != '[') return false;
        var closeBracket = text.IndexOf("](", start + 1, StringComparison.Ordinal);
        if (closeBracket <= start + 1) return false;
        var urlStart = closeBracket + 2;
        var closeParen = text.IndexOf(')', urlStart);
        if (closeParen <= urlStart) return false;

        var candidateUrl = text[urlStart..closeParen].Trim();
        if (!candidateUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !candidateUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return false;
        if (candidateUrl.IndexOfAny([' ', '\t', '\r', '\n']) >= 0) return false;

        label = text[(start + 1)..closeBracket];
        url = candidateUrl;
        nextIndex = closeParen + 1;
        return true;
    }

    private static bool TrySplitTableRow(string line, out string[] cells)
    {
        cells = [];
        var trimmed = line.Trim();
        if (!trimmed.Contains('|')) return false;
        // 仅未转义的竖线分列，保留普通反斜杠及首尾空单元格。
        var parts = new List<string>();
        var cell = new StringBuilder();
        var outer = trimmed.StartsWith('|');
        var closed = false;
        for (int i = outer ? 1 : 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (ch == '\\' && i + 1 < trimmed.Length && trimmed[i + 1] is '|' or '\\')
                cell.Append(trimmed[++i]);
            else if (ch == '|')
            {
                parts.Add(cell.ToString().Trim());
                cell.Clear();
                closed = i == trimmed.Length - 1;
            }
            else cell.Append(ch);
        }
        if (!closed) parts.Add(cell.ToString().Trim());
        cells = parts.ToArray();
        return cells.Length >= 2 || (outer && closed && cells.Length == 1);
    }

    private static bool TryTableAlignments(string line, int columns, out string[] alignments)
    {
        alignments = [];
        if (!TrySplitTableRow(line, out var cells) || cells.Length != columns) return false;
        foreach (var cell in cells)
            if (!Regex.IsMatch(cell, @"^:?-{2,}:?$")) return false;
        alignments = cells.Select(c => c.EndsWith(':') ? (c.StartsWith(':') ? "center" : "right")
            : c.StartsWith(':') ? "left" : "").ToArray();
        return true;
    }

    private static bool IsFenceLine(string line) =>
        line.TrimStart().StartsWith("```", StringComparison.Ordinal);
}
