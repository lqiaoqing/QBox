using System.Text;
using System.Text.RegularExpressions;

namespace QBox.Core.Notes;

/// <summary>
/// 轻量 Markdown 与行内标签解析器，供卡片流渲染、标签聚合与待办原地勾选复用。
/// </summary>
public static partial class NoteMarkdownParser
{
    // 仅在行首或空白/常见标点后识别 #标签，避免误把 URL 锚点（如 https://a.com#sec）当成标签。
    [GeneratedRegex(@"(?<=^|[\s，。、；：！？（(\[【])#([\p{L}\p{N}_/\-]+)", RegexOptions.Multiline)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"^(\s*[-*]\s+)\[([ xX])\](\s+.*)$")]
    private static partial Regex TodoLineRegex();

    [GeneratedRegex(@"(==[^=\r\n]+==|\*\*[^*\r\n]+\*\*|`[^`\r\n]+`|~~[^~\r\n]+~~|https?://[^\s<>()""'）)】]+|(?<=^|[\s，。、；：！？（(\[【])#[\p{L}\p{N}_/\-]+)")]
    private static partial Regex InlineTokenRegex();

    /// <summary>
    /// 从正文中提取去重后的 #标签列表（自动跳过围栏代码块内容）。
    /// </summary>
    public static string[] ExtractTags(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return [];
        var normalized = NormalizeLineEndings(markdown);
        var lines = normalized.Split('\n');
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

            foreach (Match match in TagRegex().Matches(line))
            {
                var tag = match.Groups[1].Value.Trim('/');
                if (tag.Length == 0 || tag.Length > 48) continue;
                if (seen.Add(tag)) tags.Add(tag);
            }
        }
        return [.. tags];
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
                if (i < lines.Length) i++; // 跳过闭合围栏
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

            var todo = TodoLineRegex().Match(line);
            if (todo.Success)
            {
                var isChecked = !string.Equals(todo.Groups[2].Value, " ", StringComparison.Ordinal);
                blocks.Add(new NoteBlock(NoteBlockKind.Todo, todo.Groups[3].Value.TrimStart(), i, IsChecked: isChecked));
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
            if ((line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal)) && line.Length > 2)
            {
                blocks.Add(new NoteBlock(NoteBlockKind.Bullet, line[2..], i));
                i++;
                continue;
            }

            blocks.Add(new NoteBlock(NoteBlockKind.Paragraph, line, i));
            i++;
        }

        return blocks;
    }

    /// <summary>
    /// 解析单行文本中的加粗、荧光高亮、行内代码、删除线、链接与 #标签。
    /// </summary>
    public static IReadOnlyList<NoteInline> ParseInlines(string text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var result = new List<NoteInline>();
        var cursor = 0;

        foreach (Match match in InlineTokenRegex().Matches(text))
        {
            if (match.Index > cursor)
                result.Add(new NoteInline(NoteInlineKind.Text, text[cursor..match.Index]));

            var value = match.Value;
            if (value.StartsWith("==", StringComparison.Ordinal) && value.EndsWith("==", StringComparison.Ordinal) && value.Length > 4)
                result.Add(new NoteInline(NoteInlineKind.Highlight, value[2..^2]));
            else if (value.StartsWith("**", StringComparison.Ordinal) && value.EndsWith("**", StringComparison.Ordinal) && value.Length > 4)
                result.Add(new NoteInline(NoteInlineKind.Bold, value[2..^2]));
            else if (value.StartsWith('`') && value.EndsWith('`') && value.Length > 2)
                result.Add(new NoteInline(NoteInlineKind.Code, value[1..^1]));
            else if (value.StartsWith("~~", StringComparison.Ordinal) && value.EndsWith("~~", StringComparison.Ordinal) && value.Length > 4)
                result.Add(new NoteInline(NoteInlineKind.Strike, value[2..^2]));
            else if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                result.Add(new NoteInline(NoteInlineKind.Link, value));
            else if (value.StartsWith('#') && value.Length > 1)
                result.Add(new NoteInline(NoteInlineKind.Tag, value[1..]));
            else
                result.Add(new NoteInline(NoteInlineKind.Text, value));

            cursor = match.Index + match.Length;
        }

        if (cursor < text.Length)
            result.Add(new NoteInline(NoteInlineKind.Text, text[cursor..]));

        return result;
    }

    /// <summary>
    /// 原地翻转指定行号的待办勾选状态；若该行不是待办项则返回原文本。
    /// </summary>
    public static string ToggleTodoAtLine(string markdown, int lineIndex)
    {
        if (string.IsNullOrEmpty(markdown) || lineIndex < 0) return markdown;
        var normalized = NormalizeLineEndings(markdown);
        var lines = normalized.Split('\n');
        if (lineIndex >= lines.Length) return markdown;

        var match = TodoLineRegex().Match(lines[lineIndex]);
        if (!match.Success) return markdown;

        var nextMark = match.Groups[2].Value == " " ? "x" : " ";
        lines[lineIndex] = $"{match.Groups[1].Value}[{nextMark}]{match.Groups[3].Value}";
        return string.Join('\n', lines);
    }

    public static string NormalizeLineEndings(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static bool IsFenceLine(string line) =>
        line.TrimStart().StartsWith("```", StringComparison.Ordinal);
}
