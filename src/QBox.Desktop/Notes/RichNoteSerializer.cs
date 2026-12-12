using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// WPF FlowDocument 与标准 Markdown 之间的无损双向转换器，支撑所见即所得输入器。
/// </summary>
internal static class RichNoteSerializer
{
    public static readonly Color HighlightLightColor = Color.FromRgb(0xFF, 0xF0, 0xB3);
    public static readonly Color HighlightDarkColor = Color.FromRgb(0x5F, 0x4C, 0x1E);

    public static SolidColorBrush CreateHighlightBrush()
    {
        var isDark = QBoxTheme.Current["Canvas"].R < 0x80;
        var brush = new SolidColorBrush(isDark ? HighlightDarkColor : HighlightLightColor);
        brush.Freeze();
        return brush;
    }

    public static bool IsHighlightBrush(Brush? brush)
    {
        if (brush is not SolidColorBrush solid) return false;
        return solid.Color == HighlightLightColor || solid.Color == HighlightDarkColor;
    }

    /// <summary>
    /// 将 RichTextBox 的 FlowDocument 序列化为标准 Markdown 正文。
    /// </summary>
    public static string ToMarkdown(FlowDocument document)
    {
        var lines = new List<string>();
        foreach (var block in document.Blocks)
        {
            if (block is Paragraph paragraph)
            {
                lines.Add(SerializeInlines(paragraph.Inlines));
            }
            else if (block is List list)
            {
                var ordered = list.MarkerStyle == TextMarkerStyle.Decimal;
                var idx = 1;
                foreach (var item in list.ListItems)
                {
                    var itemLines = new List<string>();
                    foreach (var child in item.Blocks)
                        if (child is Paragraph p) itemLines.Add(SerializeInlines(p.Inlines));
                    var joined = string.Join(" ", itemLines).Trim();
                    lines.Add(ordered ? $"{idx}. {joined}" : $"- {joined}");
                    idx++;
                }
            }
        }

        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
            lines.RemoveAt(lines.Count - 1);

        return string.Join('\n', lines);
    }

    /// <summary>
    /// 将标准 Markdown 还原为带真实富文本样式的 FlowDocument，供所见即所得编辑。
    /// </summary>
    public static void LoadMarkdown(FlowDocument document, string? markdown)
    {
        document.Blocks.Clear();
        if (string.IsNullOrEmpty(markdown))
        {
            document.Blocks.Add(new Paragraph { Margin = new Thickness(0, 0, 0, 4) });
            return;
        }

        var blocks = NoteMarkdownParser.ParseBlocks(markdown);
        List? currentList = null;
        TextMarkerStyle? currentMarker = null;

        void FlushList()
        {
            if (currentList != null)
            {
                document.Blocks.Add(currentList);
                currentList = null;
                currentMarker = null;
            }
        }

        foreach (var block in blocks)
        {
            if (block.Kind is NoteBlockKind.Bullet or NoteBlockKind.OrderedList)
            {
                var needed = block.Kind == NoteBlockKind.OrderedList ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc;
                if (currentList == null || currentMarker != needed)
                {
                    FlushList();
                    currentList = new List { MarkerStyle = needed, Margin = new Thickness(0, 2, 0, 4), Padding = new Thickness(18, 0, 0, 0) };
                    currentMarker = needed;
                }
                var p = new Paragraph { Margin = new Thickness(0, 0, 0, 2) };
                AppendFormattedInlines(p.Inlines, block.Text);
                currentList.ListItems.Add(new ListItem(p));
                continue;
            }

            FlushList();
            var para = new Paragraph { Margin = new Thickness(0, 0, 0, 4) };
            switch (block.Kind)
            {
                case NoteBlockKind.Todo:
                    AppendFormattedInlines(para.Inlines, (block.IsChecked ? "- [x] " : "- [ ] ") + block.Text);
                    break;
                case NoteBlockKind.Heading:
                    var prefix = new string('#', Math.Clamp(block.Level, 1, 3)) + " ";
                    AppendFormattedInlines(para.Inlines, prefix + block.Text);
                    break;
                case NoteBlockKind.Quote:
                    AppendFormattedInlines(para.Inlines, "> " + block.Text);
                    break;
                case NoteBlockKind.CodeBlock:
                    para.Inlines.Add(new Run($"```{block.Language ?? ""}\n{block.Text}\n```") { FontFamily = new FontFamily("Consolas") });
                    break;
                case NoteBlockKind.Divider:
                    para.Inlines.Add(new Run("---"));
                    break;
                default:
                    AppendFormattedInlines(para.Inlines, block.Text);
                    break;
            }
            document.Blocks.Add(para);
        }

        FlushList();
        if (document.Blocks.Count == 0)
            document.Blocks.Add(new Paragraph { Margin = new Thickness(0, 0, 0, 4) });
    }

    private static void AppendFormattedInlines(InlineCollection target, string text)
    {
        foreach (var inline in NoteMarkdownParser.ParseInlines(text))
        {
            var run = new Run(inline.Kind == NoteInlineKind.Tag ? "#" + inline.Text : inline.Text);
            if (inline.Kind == NoteInlineKind.Tag)
            {
                run.SetResourceReference(TextElement.ForegroundProperty, "WarmAccent");
                run.FontWeight = FontWeights.Medium;
            }
            if ((inline.Style & NoteInlineStyle.Bold) != 0)
                run.FontWeight = FontWeights.Bold;
            if ((inline.Style & NoteInlineStyle.Underline) != 0)
                run.TextDecorations = TextDecorations.Underline;
            if ((inline.Style & NoteInlineStyle.Highlight) != 0)
                run.Background = CreateHighlightBrush();
            if ((inline.Style & NoteInlineStyle.Strike) != 0)
                run.TextDecorations = TextDecorations.Strikethrough;
            if ((inline.Style & NoteInlineStyle.Code) != 0)
            {
                run.FontFamily = new FontFamily("Consolas");
                run.SetResourceReference(TextElement.BackgroundProperty, "WarmResult");
            }
            target.Add(run);
        }
    }

    private static string SerializeInlines(InlineCollection inlines)
    {
        var sb = new StringBuilder();
        foreach (var inline in inlines)
        {
            if (inline is LineBreak)
            {
                sb.Append('\n');
                continue;
            }
            if (inline is Span span)
            {
                sb.Append(SerializeInlines(span.Inlines));
                continue;
            }
            if (inline is not Run run || string.IsNullOrEmpty(run.Text)) continue;

            var text = run.Text;
            var isBold = run.FontWeight >= FontWeights.SemiBold && !text.TrimStart().StartsWith('#');
            var isUnderline = run.TextDecorations != null && HasDecoration(run.TextDecorations, TextDecorationLocation.Underline);
            var isStrike = run.TextDecorations != null && HasDecoration(run.TextDecorations, TextDecorationLocation.Strikethrough);
            var isHighlight = IsHighlightBrush(run.Background);
            var isCode = string.Equals(run.FontFamily?.Source, "Consolas", StringComparison.OrdinalIgnoreCase) && !text.Contains("```", StringComparison.Ordinal);

            if (isCode)
            {
                sb.Append('`').Append(text).Append('`');
                continue;
            }

            if (isBold) sb.Append("**");
            if (isUnderline) sb.Append("<u>");
            if (isHighlight) sb.Append("==");
            if (isStrike) sb.Append("~~");
            sb.Append(text);
            if (isStrike) sb.Append("~~");
            if (isHighlight) sb.Append("==");
            if (isUnderline) sb.Append("</u>");
            if (isBold) sb.Append("**");
        }
        return sb.ToString();
    }

    private static bool HasDecoration(TextDecorationCollection decorations, TextDecorationLocation location)
    {
        foreach (var item in decorations)
            if (item.Location == location) return true;
        return false;
    }
}
