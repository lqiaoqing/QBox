using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace QBox.Desktop.Notes;

// 仅装饰只读视图，原文、用户荧光笔、链接和标签操作均由原渲染器保留。
internal sealed class NoteSearchHighlight(string[] terms, string query)
{
    private static readonly Brush Mark = new SolidColorBrush(Color.FromRgb(255, 213, 123));
    private static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(83, 40, 9));
    private readonly bool _tagsOnly = query.Trim() is { Length: > 1 } key && key.StartsWith('#');
    public bool Active => terms.Length != 0;

    private (int Start, int Length) Find(string text, int from = 0)
    {
        var start = -1;
        var length = 0;
        foreach (var term in terms)
        {
            if (term.Length == 0) continue;
            var index = text.IndexOf(term, from, StringComparison.OrdinalIgnoreCase);
            if (index >= 0 && (start < 0 || index < start || (index == start && term.Length > length)))
                (start, length) = (index, term.Length);
        }
        return (start, length);
    }

    public string Excerpt(string text, int limit)
    {
        if (text.Length <= limit) return text;
        var (at, length) = _tagsOnly ? (-1, 0) : Find(text);
        var start = Math.Clamp(at - Math.Max(0, (limit - length) / 2), 0, text.Length - limit);
        var end = start + limit;
        if (start > 0 && char.IsLowSurrogate(text[start])) start--;
        if (char.IsHighSurrogate(text[end - 1])) end++;
        return (start > 0 ? "…" : "") + text[start..end] + (end < text.Length ? "…" : "");
    }

    public TextBlock? Preview(string content)
    {
        if (!Active || _tagsOnly || Find(content).Start < 0) return null;
        var line = new TextBlock
        {
            Text = Excerpt(content, 44).Replace('\n', ' ').Replace('\r', ' '),
            Visibility = Visibility.Collapsed, FontSize = 12, Margin = new Thickness(0, 4, 0, 2),
            TextWrapping = TextWrapping.Wrap
        };
        line.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        Apply(line);
        return line;
    }

    public void Apply(DependencyObject node, bool tag = false)
    {
        if (!Active) return;
        switch (node)
        {
            case RichTextBox box:
                Apply(box.Document);
                return;
            case TextBlock text:
                MarkInlines(text.Inlines, tag);
                return;
            case Paragraph paragraph:
                MarkInlines(paragraph.Inlines, tag);
                return;
            case BlockUIContainer { Child: ScrollViewer scroll }:
                Apply(scroll);
                return;
            case BlockUIContainer or Button or Image:
                return;
        }
        // 后续分段会修改共享的 FlowDocument 文本树，先固定当前层子节点。
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>().ToArray())
            Apply(child, tag);
    }

    private void MarkInlines(InlineCollection inlines, bool tag)
    {
        foreach (var inline in inlines.ToArray())
        {
            if (inline is Span span)
            {
                MarkInlines(span.Inlines, tag || (span is Hyperlink && span.Inlines.FirstInline is Run r && r.Text.StartsWith('#')));
                continue;
            }
            if (inline is not Run run || (_tagsOnly && !tag)) continue;
            var text = run.Text;
            var hit = Find(text);
            if (hit.Start < 0) continue;
            // 以 Span 继承原有字体和装饰，避免反复操作 RichTextBox 选区影响复制与焦点。
            var group = new Span
            {
                FontFamily = run.FontFamily, FontSize = run.FontSize, FontStyle = run.FontStyle,
                FontWeight = run.FontWeight, TextDecorations = run.TextDecorations, Background = run.Background
            };
            var offset = 0;
            while (hit.Start >= 0)
            {
                if (hit.Start > offset) group.Inlines.Add(new Run(text[offset..hit.Start]));
                group.Inlines.Add(new Run(text.Substring(hit.Start, hit.Length)) { Background = Mark, Foreground = Ink });
                offset = hit.Start + hit.Length;
                hit = Find(text, offset);
            }
            if (offset < text.Length) group.Inlines.Add(new Run(text[offset..]));
            inlines.InsertBefore(run, group);
            inlines.Remove(run);
        }
    }
}
