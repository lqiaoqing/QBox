using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// WPF FlowDocument 与标准 Markdown 之间的无损双向转换器：
/// - 使用动态响应浅/深色主题的共享高亮画刷；
/// - 使用显式 Tag 区分行内代码与代码块，杜绝代码块换行后被误包反引号；
/// - 完整继承 Span/Run 组合样式，支持紧凑列表与真·所见即所得待办/代码块。
/// </summary>
internal static class RichNoteSerializer
{
    public const string TodoParagraphTag = "note-todo";
    public const string TodoCheckTag = "note-todo-check";
    public const string CodeParagraphTag = "note-code";
    public const string InlineCodeRunTag = "note-inline-code";
    public const string TagRunTag = "note-tag";

    public static readonly Color HighlightLightColor = Color.FromRgb(0xFF, 0xEC, 0x99);
    public static readonly Color HighlightDarkColor = Color.FromRgb(0x9A, 0x74, 0x18);

    private static readonly Dictionary<string, (Color Light, Color Dark)> HighlightPalette = new(StringComparer.OrdinalIgnoreCase)
    {
        ["yellow"] = (Color.FromRgb(0xFF, 0xEC, 0x99), Color.FromRgb(0x9A, 0x74, 0x18)),
        ["green"] = (Color.FromRgb(0xD3, 0xF9, 0xD8), Color.FromRgb(0x24, 0x73, 0x48)),
        ["blue"] = (Color.FromRgb(0xD0, 0xEB, 0xFF), Color.FromRgb(0x1E, 0x65, 0x9B)),
        ["pink"] = (Color.FromRgb(0xFF, 0xD6, 0xE7), Color.FromRgb(0x96, 0x33, 0x5E)),
        ["purple"] = (Color.FromRgb(0xE5, 0xDB, 0xFF), Color.FromRgb(0x63, 0x40, 0xA1))
    };

    private static readonly Dictionary<string, SolidColorBrush> SharedHighlightBrushes = InitHighlightBrushes();

    public static SolidColorBrush HighlightBrush => SharedHighlightBrushes["yellow"];

    public static SolidColorBrush GetHighlightBrush(string? colorName)
    {
        if (!string.IsNullOrWhiteSpace(colorName) && SharedHighlightBrushes.TryGetValue(colorName, out var brush))
            return brush;
        return SharedHighlightBrushes["yellow"];
    }

    public static Color GetHighlightColor(string colorName, bool isDark)
    {
        if (HighlightPalette.TryGetValue(colorName, out var pair))
            return isDark ? pair.Dark : pair.Light;
        return isDark ? HighlightDarkColor : HighlightLightColor;
    }

    private static Dictionary<string, SolidColorBrush> InitHighlightBrushes()
    {
        var isDark = QBoxTheme.Current["Canvas"].R < 0x80;
        var map = new Dictionary<string, SolidColorBrush>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, pair) in HighlightPalette)
            map[key] = new SolidColorBrush(isDark ? pair.Dark : pair.Light);

        QBoxTheme.Current.PropertyChanged += (_, _) =>
        {
            var darkNow = QBoxTheme.Current["Canvas"].R < 0x80;
            void Update()
            {
                foreach (var (k, p) in HighlightPalette)
                    map[k].Color = darkNow ? p.Dark : p.Light;
            }
            if (Application.Current?.Dispatcher is { HasShutdownStarted: false } dispatcher)
            {
                if (dispatcher.CheckAccess()) Update();
                else dispatcher.BeginInvoke(Update);
            }
        };
        return map;
    }

    public static bool IsHighlightBrush(object? value)
    {
        if (value is not SolidColorBrush solid) return false;
        foreach (var b in SharedHighlightBrushes.Values)
            if (ReferenceEquals(value, b)) return true;
        foreach (var pair in HighlightPalette.Values)
            if (solid.Color == pair.Light || solid.Color == pair.Dark) return true;
        return false;
    }

    public static void ApplyDocumentStyles(FlowDocument document)
    {
        document.PagePadding = new Thickness(0);
        document.LineHeight = 22;

        var listStyle = new Style(typeof(List));
        listStyle.Setters.Add(new Setter(Block.MarginProperty, new Thickness(0, 2, 0, 4)));
        listStyle.Setters.Add(new Setter(Block.PaddingProperty, new Thickness(18, 0, 0, 0)));
        listStyle.Setters.Add(new Setter(List.MarkerOffsetProperty, 6.0));
        document.Resources[typeof(List)] = listStyle;

        var paraStyle = new Style(typeof(Paragraph));
        paraStyle.Setters.Add(new Setter(Block.MarginProperty, new Thickness(0, 0, 0, 3)));
        document.Resources[typeof(Paragraph)] = paraStyle;
    }

    public static Paragraph CreateNormalParagraph() => new() { Margin = new Thickness(0, 0, 0, 3) };

    public static Paragraph CreateTodoParagraph(bool isChecked, string text = "")
    {
        var para = new Paragraph
        {
            Tag = TodoParagraphTag,
            Margin = new Thickness(0, 2, 0, 3)
        };
        var check = new CheckBox
        {
            Tag = TodoCheckTag,
            IsChecked = isChecked,
            Focusable = false,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, -2)
        };
        para.Inlines.Add(new InlineUIContainer(check) { BaselineAlignment = BaselineAlignment.Center });
        if (!string.IsNullOrEmpty(text))
            AppendFormattedInlines(para.Inlines, text);
        else
            para.Inlines.Add(CreatePlainRun(""));
        return para;
    }

    public static Paragraph CreateCodeParagraph(string code = "", string? language = null)
    {
        var para = new Paragraph
        {
            Tag = CodeParagraphTag,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12.5,
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 3, 0, 3),
            BorderThickness = new Thickness(1)
        };
        para.SetResourceReference(TextElement.BackgroundProperty, "WarmCanvas");
        para.SetResourceReference(Block.BorderBrushProperty, "WarmBorder");
        para.SetResourceReference(TextElement.ForegroundProperty, "WarmInk");
        para.Inlines.Add(new Run(code));
        return para;
    }

    public static Run CreatePlainRun(string text)
    {
        var run = new Run(text)
        {
            FontWeight = FontWeights.Normal,
            TextDecorations = null,
            Background = Brushes.Transparent
        };
        run.SetResourceReference(TextElement.ForegroundProperty, "WarmInk");
        return run;
    }

    public static Run CreateTagRun(string tagName)
    {
        var clean = tagName.Trim().TrimStart('#');
        var run = new Run("#" + clean)
        {
            Tag = TagRunTag,
            FontWeight = FontWeights.Medium
        };
        run.SetResourceReference(TextElement.ForegroundProperty, "WarmAccent");
        return run;
    }

    public static bool TryGetTodoCheckBox(Paragraph paragraph, out CheckBox checkBox)
    {
        checkBox = null!;
        if (paragraph.Inlines.FirstInline is InlineUIContainer { Child: CheckBox cb } &&
            Equals(cb.Tag, TodoCheckTag))
        {
            checkBox = cb;
            return true;
        }
        return false;
    }

    public static bool IsCodeParagraph(Paragraph paragraph) => Equals(paragraph.Tag, CodeParagraphTag);

    public static string ToMarkdown(FlowDocument document)
    {
        var lines = new List<string>();
        var blocks = new List<Block>(document.Blocks);
        var i = 0;

        while (i < blocks.Count)
        {
            var block = blocks[i];
            if (block is Paragraph codePara && IsCodeParagraph(codePara))
            {
                var codeLines = new List<string>();
                while (i < blocks.Count && blocks[i] is Paragraph cp && IsCodeParagraph(cp))
                {
                    codeLines.Add(new TextRange(cp.ContentStart, cp.ContentEnd).Text.TrimEnd('\r', '\n'));
                    i++;
                }
                lines.Add("```");
                lines.AddRange(codeLines);
                lines.Add("```");
                continue;
            }

            if (block is Paragraph paragraph)
            {
                if (TryGetTodoCheckBox(paragraph, out var cb))
                {
                    var mark = cb.IsChecked == true ? "x" : " ";
                    var body = SerializeParagraphInlines(paragraph, skipFirstContainer: true).TrimStart();
                    lines.Add($"- [{mark}] {body}");
                }
                else
                {
                    lines.Add(SerializeParagraphInlines(paragraph, skipFirstContainer: false));
                }
            }
            else if (block is List list)
            {
                var ordered = list.MarkerStyle == TextMarkerStyle.Decimal;
                var idx = 1;
                foreach (var item in list.ListItems)
                {
                    var itemLines = new List<string>();
                    foreach (var child in item.Blocks)
                    {
                        if (child is Paragraph p)
                            itemLines.Add(SerializeParagraphInlines(p, skipFirstContainer: false));
                    }
                    var joined = string.Join(" ", itemLines).Trim();
                    lines.Add(ordered ? $"{idx}. {joined}" : $"- {joined}");
                    idx++;
                }
            }
            i++;
        }

        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
            lines.RemoveAt(lines.Count - 1);

        return string.Join('\n', lines);
    }

    public static void LoadMarkdown(FlowDocument document, string? markdown)
    {
        ApplyDocumentStyles(document);
        document.Blocks.Clear();
        if (string.IsNullOrEmpty(markdown))
        {
            document.Blocks.Add(CreateNormalParagraph());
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
                    currentList = new List { MarkerStyle = needed };
                    currentMarker = needed;
                }
                var p = CreateNormalParagraph();
                AppendFormattedInlines(p.Inlines, block.Text);
                currentList.ListItems.Add(new ListItem(p));
                continue;
            }

            FlushList();
            switch (block.Kind)
            {
                case NoteBlockKind.Todo:
                    document.Blocks.Add(CreateTodoParagraph(block.IsChecked, block.Text));
                    break;
                case NoteBlockKind.CodeBlock:
                    var codeLines = NoteMarkdownParser.NormalizeLineEndings(block.Text).Split('\n');
                    foreach (var cl in codeLines)
                        document.Blocks.Add(CreateCodeParagraph(cl, block.Language));
                    break;
                case NoteBlockKind.Heading:
                    var hPara = CreateNormalParagraph();
                    AppendFormattedInlines(hPara.Inlines, new string('#', Math.Clamp(block.Level, 1, 3)) + " " + block.Text);
                    document.Blocks.Add(hPara);
                    break;
                case NoteBlockKind.Quote:
                    var qPara = CreateNormalParagraph();
                    AppendFormattedInlines(qPara.Inlines, "> " + block.Text);
                    document.Blocks.Add(qPara);
                    break;
                case NoteBlockKind.Divider:
                    var dPara = CreateNormalParagraph();
                    dPara.Inlines.Add(CreatePlainRun("---"));
                    document.Blocks.Add(dPara);
                    break;
                default:
                    var p = CreateNormalParagraph();
                    AppendFormattedInlines(p.Inlines, block.Text);
                    document.Blocks.Add(p);
                    break;
            }
        }

        FlushList();
        if (document.Blocks.Count == 0)
            document.Blocks.Add(CreateNormalParagraph());
    }

    public static void AppendFormattedInlines(InlineCollection target, string text)
    {
        foreach (var inline in NoteMarkdownParser.ParseInlines(text))
        {
            if (inline.Kind == NoteInlineKind.Tag)
            {
                target.Add(CreateTagRun(inline.Text));
                continue;
            }

            var run = new Run(inline.Text);
            if ((inline.Style & NoteInlineStyle.Bold) != 0)
                run.FontWeight = FontWeights.Bold;

            var decorations = new TextDecorationCollection();
            if ((inline.Style & NoteInlineStyle.Underline) != 0)
                decorations.Add(TextDecorations.Underline);
            if ((inline.Style & NoteInlineStyle.Strike) != 0)
                decorations.Add(TextDecorations.Strikethrough);
            if (decorations.Count > 0)
                run.TextDecorations = decorations;

            if ((inline.Style & NoteInlineStyle.Highlight) != 0)
                run.Background = HighlightBrush;

            if ((inline.Style & NoteInlineStyle.Code) != 0)
            {
                run.Tag = InlineCodeRunTag;
                run.FontFamily = new FontFamily("Consolas");
                run.SetResourceReference(TextElement.BackgroundProperty, "WarmResult");
            }
            target.Add(run);
        }
    }

    private static string SerializeParagraphInlines(Paragraph paragraph, bool skipFirstContainer)
    {
        var segments = new List<(string Text, NoteInlineStyle Style)>();
        var skipped = false;
        foreach (var inline in paragraph.Inlines)
        {
            if (skipFirstContainer && !skipped && inline is InlineUIContainer)
            {
                skipped = true;
                continue;
            }
            CollectStyledSegments(inline, NoteInlineStyle.None, segments);
        }

        var merged = new List<(string Text, NoteInlineStyle Style)>();
        foreach (var seg in segments)
        {
            if (string.IsNullOrEmpty(seg.Text)) continue;
            if (merged.Count > 0 && merged[^1].Style == seg.Style)
                merged[^1] = (merged[^1].Text + seg.Text, seg.Style);
            else
                merged.Add(seg);
        }

        var sb = new StringBuilder();
        foreach (var (text, style) in merged)
        {
            if (style == NoteInlineStyle.None || string.IsNullOrWhiteSpace(text))
            {
                sb.Append(text);
                continue;
            }
            if ((style & NoteInlineStyle.Code) != 0)
            {
                sb.Append('`').Append(text).Append('`');
                continue;
            }

            var leadLen = 0;
            while (leadLen < text.Length && char.IsWhiteSpace(text[leadLen])) leadLen++;
            var trailLen = 0;
            while (trailLen < text.Length - leadLen && char.IsWhiteSpace(text[text.Length - 1 - trailLen])) trailLen++;
            var core = text.Substring(leadLen, text.Length - leadLen - trailLen);
            if (leadLen > 0) sb.Append(text, 0, leadLen);

            if ((style & NoteInlineStyle.Bold) != 0) sb.Append("**");
            if ((style & NoteInlineStyle.Underline) != 0) sb.Append("<u>");
            if ((style & NoteInlineStyle.Highlight) != 0) sb.Append("==");
            if ((style & NoteInlineStyle.Strike) != 0) sb.Append("~~");
            sb.Append(core);
            if ((style & NoteInlineStyle.Strike) != 0) sb.Append("~~");
            if ((style & NoteInlineStyle.Highlight) != 0) sb.Append("==");
            if ((style & NoteInlineStyle.Underline) != 0) sb.Append("</u>");
            if ((style & NoteInlineStyle.Bold) != 0) sb.Append("**");

            if (trailLen > 0) sb.Append(text, text.Length - trailLen, trailLen);
        }
        return sb.ToString();
    }

    private static void CollectStyledSegments(Inline inline, NoteInlineStyle inherited, List<(string Text, NoteInlineStyle Style)> output)
    {
        if (inline is LineBreak)
        {
            output.Add(("\n", NoteInlineStyle.None));
            return;
        }

        var combined = inherited | ExtractElementStyle(inline);

        if (inline is Span span)
        {
            if (span is Bold) combined |= NoteInlineStyle.Bold;
            if (span is Underline) combined |= NoteInlineStyle.Underline;
            foreach (var child in span.Inlines)
                CollectStyledSegments(child, combined, output);
            return;
        }

        if (inline is Run run && !string.IsNullOrEmpty(run.Text))
        {
            if (Equals(run.Tag, TagRunTag) || run.Text.TrimStart().StartsWith('#'))
                combined &= ~NoteInlineStyle.Bold;
            output.Add((run.Text, combined));
        }
    }

    private static NoteInlineStyle ExtractElementStyle(Inline element)
    {
        var style = NoteInlineStyle.None;
        if (element.FontWeight >= FontWeights.Bold)
            style |= NoteInlineStyle.Bold;
        if (element.TextDecorations != null)
        {
            foreach (var dec in element.TextDecorations)
            {
                if (dec.Location == TextDecorationLocation.Underline) style |= NoteInlineStyle.Underline;
                else if (dec.Location == TextDecorationLocation.Strikethrough) style |= NoteInlineStyle.Strike;
            }
        }
        if (IsHighlightBrush(element.Background))
            style |= NoteInlineStyle.Highlight;
        // 仅明确标记为行内代码的 Run 才序列化反引号，彻底杜绝代码块或普通等宽行误包 `...`。
        if (Equals(element.Tag, InlineCodeRunTag))
            style |= NoteInlineStyle.Code;
        return style;
    }
}
