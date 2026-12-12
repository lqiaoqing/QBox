using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// 将 NoteMarkdownParser 解析出的块与组合行内样式渲染为轻量 WPF 视觉树，同时支持默认 WarmTheme 与悬浮卡片主题色。
/// </summary>
internal static class CardMarkdownRenderer
{
    public static UIElement Render(
        NoteCard card,
        NotesService service,
        Action<int>? onToggleTodo,
        Action<string>? onSelectTag,
        Action<string>? onCopyCode,
        Brush? customInk = null,
        Brush? customMuted = null,
        Brush? customAccent = null)
    {
        var panel = new StackPanel();
        var blocks = NoteMarkdownParser.ParseBlocks(card.Content);

        foreach (var block in blocks)
        {
            switch (block.Kind)
            {
                case NoteBlockKind.Divider:
                    var divider = new Border { Height = 1, Margin = new Thickness(0, 7, 0, 7), Opacity = 0.65 };
                    if (customMuted != null) divider.Background = customMuted;
                    else divider.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
                    panel.Children.Add(divider);
                    break;

                case NoteBlockKind.CodeBlock:
                    panel.Children.Add(BuildCodeBlock(block, onCopyCode));
                    break;

                case NoteBlockKind.Todo:
                    panel.Children.Add(BuildTodoRow(block, onToggleTodo, onSelectTag, customInk, customMuted, customAccent));
                    break;

                case NoteBlockKind.Quote:
                    var quoteBorder = new Border
                    {
                        BorderThickness = new Thickness(3, 0, 0, 0),
                        Padding = new Thickness(9, 2, 4, 2),
                        Margin = new Thickness(0, 2, 0, 4)
                    };
                    if (customAccent != null) quoteBorder.BorderBrush = customAccent;
                    else quoteBorder.SetResourceReference(Border.BorderBrushProperty, "WarmAccent");
                    quoteBorder.Child = CreateInlineTextBlock(block.Text, 13, "WarmMuted", onSelectTag, customMuted, customAccent);
                    panel.Children.Add(quoteBorder);
                    break;

                case NoteBlockKind.Heading:
                    var size = block.Level switch { 1 => 16.0, 2 => 14.5, _ => 13.5 };
                    var heading = CreateInlineTextBlock(block.Text, size, "WarmInk", onSelectTag, customInk, customAccent);
                    heading.FontWeight = FontWeights.SemiBold;
                    heading.Margin = new Thickness(0, 3, 0, 4);
                    panel.Children.Add(heading);
                    break;

                case NoteBlockKind.Bullet:
                    panel.Children.Add(BuildListRow("•", block.Text, onSelectTag, customInk, customAccent));
                    break;

                case NoteBlockKind.OrderedList:
                    panel.Children.Add(BuildListRow($"{block.OrderNumber}.", block.Text, onSelectTag, customInk, customAccent));
                    break;

                default:
                    var paragraph = CreateInlineTextBlock(block.Text, 13.5, "WarmInk", onSelectTag, customInk, customAccent);
                    paragraph.Margin = new Thickness(0, 0, 0, 4);
                    panel.Children.Add(paragraph);
                    break;
            }
        }

        if (card.Attachments.Length > 0)
            panel.Children.Add(BuildAttachmentStrip(card.Attachments, service));

        return panel;
    }

    private static UIElement BuildListRow(string marker, string text, Action<string>? onSelectTag, Brush? customInk, Brush? customAccent)
    {
        var grid = new Grid { Margin = new Thickness(0, 1.5, 0, 2.5) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var markerText = new TextBlock { Text = marker, FontSize = 13, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(2, 0, 0, 0) };
        if (customAccent != null) markerText.Foreground = customAccent;
        else markerText.SetResourceReference(TextBlock.ForegroundProperty, "WarmAccent");

        var body = CreateInlineTextBlock(text, 13.5, "WarmInk", onSelectTag, customInk, customAccent);
        Grid.SetColumn(body, 1);
        grid.Children.Add(markerText);
        grid.Children.Add(body);
        return grid;
    }

    private static UIElement BuildTodoRow(
        NoteBlock block,
        Action<int>? onToggleTodo,
        Action<string>? onSelectTag,
        Brush? customInk,
        Brush? customMuted,
        Brush? customAccent)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2.5) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var check = new CheckBox
        {
            IsChecked = block.IsChecked,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 7, 0),
            Cursor = Cursors.Hand
        };
        if (onToggleTodo != null)
        {
            var lineIndex = block.LineIndex;
            check.Click += (_, _) => onToggleTodo(lineIndex);
        }
        else
        {
            check.IsEnabled = false;
        }

        var text = CreateInlineTextBlock(
            block.Text,
            13.5,
            block.IsChecked ? "WarmMuted" : "WarmInk",
            onSelectTag,
            block.IsChecked ? customMuted : customInk,
            customAccent);
        if (block.IsChecked)
        {
            text.TextDecorations = TextDecorations.Strikethrough;
            text.Opacity = 0.68;
        }

        Grid.SetColumn(text, 1);
        grid.Children.Add(check);
        grid.Children.Add(text);
        return grid;
    }

    private static UIElement BuildCodeBlock(NoteBlock block, Action<string>? onCopyCode)
    {
        var container = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 5, 0, 6)
        };
        container.SetResourceReference(Border.BackgroundProperty, "WarmCanvas");
        container.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var stack = new StackPanel();
        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(10, 4, 7, 4) };
        if (onCopyCode != null)
        {
            var copyBtn = NotesThemeHelpers.CreatePillButton("复制代码", () => onCopyCode(block.Text), cornerRadius: 5);
            copyBtn.FontSize = 11;
            copyBtn.Padding = new Thickness(7, 2, 7, 2);
            copyBtn.Margin = new Thickness(0);
            DockPanel.SetDock(copyBtn, Dock.Right);
            header.Children.Add(copyBtn);
        }

        var lang = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(block.Language) ? "code" : block.Language,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        lang.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        header.Children.Add(lang);
        stack.Children.Add(header);

        var sep = new Border { Height = 1 };
        sep.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
        stack.Children.Add(sep);

        var codeBox = new TextBlock
        {
            Text = block.Text,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(10, 7, 10, 8)
        };
        codeBox.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
        stack.Children.Add(codeBox);

        container.Child = stack;
        return container;
    }

    private static UIElement BuildAttachmentStrip(string[] attachments, NotesService service)
    {
        var wrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 2) };
        foreach (var attachment in attachments)
        {
            var thumb = service.LoadThumbnail(attachment, 320);
            var border = new Border
            {
                Width = 132,
                Height = 82,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 7, 6),
                ClipToBounds = true,
                Cursor = Cursors.Hand,
                ToolTip = "点击打开原图"
            };
            border.SetResourceReference(Border.BackgroundProperty, "WarmResult");
            border.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

            if (thumb != null)
            {
                border.Child = new Image { Source = thumb, Stretch = Stretch.UniformToFill };
            }
            else
            {
                var fallback = new TextBlock
                {
                    Text = "图片附件",
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                fallback.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
                border.Child = fallback;
            }

            var path = attachment;
            border.MouseLeftButtonUp += (_, _) => service.OpenAttachmentFile(path);
            wrap.Children.Add(border);
        }
        return wrap;
    }

    private static TextBlock CreateInlineTextBlock(
        string text,
        double fontSize,
        string foregroundKey,
        Action<string>? onSelectTag,
        Brush? customForeground,
        Brush? customAccent)
    {
        var block = new TextBlock
        {
            FontSize = fontSize,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = fontSize * 1.54
        };
        if (customForeground != null) block.Foreground = customForeground;
        else block.SetResourceReference(TextBlock.ForegroundProperty, foregroundKey);

        foreach (var inline in NoteMarkdownParser.ParseInlines(text))
        {
            if (inline.Kind == NoteInlineKind.Tag)
            {
                var tagName = inline.Text;
                var tagRun = new Run("#" + tagName) { FontWeight = FontWeights.Medium };
                var tagLink = new Hyperlink(tagRun) { TextDecorations = null };
                if (customAccent != null) tagLink.Foreground = customAccent;
                else tagLink.SetResourceReference(TextElement.ForegroundProperty, "WarmAccent");
                if (onSelectTag != null) tagLink.Click += (_, _) => onSelectTag(tagName);
                block.Inlines.Add(tagLink);
                continue;
            }

            if (inline.Kind == NoteInlineKind.Link)
            {
                var url = inline.Text;
                var link = new Hyperlink(new Run(url));
                if (customAccent != null) link.Foreground = customAccent;
                else link.SetResourceReference(TextElement.ForegroundProperty, "WarmAccent");
                link.Click += (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                    catch { }
                };
                block.Inlines.Add(link);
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
                run.Background = RichNoteSerializer.CreateHighlightBrush();

            if ((inline.Style & NoteInlineStyle.Code) != 0)
            {
                run.FontFamily = new FontFamily("Consolas");
                run.FontSize = Math.Max(11.5, fontSize - 1);
                run.SetResourceReference(TextElement.BackgroundProperty, "WarmResult");
            }

            block.Inlines.Add(run);
        }

        return block;
    }
}
