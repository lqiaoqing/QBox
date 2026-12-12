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
/// 将 NoteMarkdownParser 解析出的块与行内片段渲染为绑定 WarmTheme 的轻量 WPF 视觉树。
/// </summary>
internal static class CardMarkdownRenderer
{
    public static UIElement Render(
        NoteCard card,
        NotesService service,
        Action<int>? onToggleTodo,
        Action<string>? onSelectTag,
        Action<string>? onCopyCode)
    {
        var panel = new StackPanel();
        var blocks = NoteMarkdownParser.ParseBlocks(card.Content);

        foreach (var block in blocks)
        {
            switch (block.Kind)
            {
                case NoteBlockKind.Divider:
                    var divider = new Border { Height = 1, Margin = new Thickness(0, 6, 0, 6) };
                    divider.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
                    panel.Children.Add(divider);
                    break;

                case NoteBlockKind.CodeBlock:
                    panel.Children.Add(BuildCodeBlock(block, onCopyCode));
                    break;

                case NoteBlockKind.Todo:
                    panel.Children.Add(BuildTodoRow(block, onToggleTodo, onSelectTag));
                    break;

                case NoteBlockKind.Quote:
                    var quoteBorder = new Border
                    {
                        BorderThickness = new Thickness(3, 0, 0, 0),
                        Padding = new Thickness(8, 2, 4, 2),
                        Margin = new Thickness(0, 2, 0, 3)
                    };
                    quoteBorder.SetResourceReference(Border.BorderBrushProperty, "WarmAccent");
                    var quoteText = CreateInlineTextBlock(block.Text, 13, "WarmMuted", onSelectTag);
                    quoteBorder.Child = quoteText;
                    panel.Children.Add(quoteBorder);
                    break;

                case NoteBlockKind.Heading:
                    var size = block.Level switch { 1 => 16.0, 2 => 14.5, _ => 13.5 };
                    var heading = CreateInlineTextBlock(block.Text, size, "WarmInk", onSelectTag);
                    heading.FontWeight = FontWeights.SemiBold;
                    heading.Margin = new Thickness(0, 2, 0, 3);
                    panel.Children.Add(heading);
                    break;

                case NoteBlockKind.Bullet:
                    var bulletGrid = new Grid { Margin = new Thickness(0, 1, 0, 2) };
                    bulletGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
                    bulletGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    var dot = new TextBlock { Text = "•", FontSize = 13.5, VerticalAlignment = VerticalAlignment.Top };
                    dot.SetResourceReference(TextBlock.ForegroundProperty, "WarmAccent");
                    var bulletBody = CreateInlineTextBlock(block.Text, 13.5, "WarmInk", onSelectTag);
                    Grid.SetColumn(bulletBody, 1);
                    bulletGrid.Children.Add(dot);
                    bulletGrid.Children.Add(bulletBody);
                    panel.Children.Add(bulletGrid);
                    break;

                default:
                    var paragraph = CreateInlineTextBlock(block.Text, 13.5, "WarmInk", onSelectTag);
                    paragraph.Margin = new Thickness(0, 0, 0, 3);
                    panel.Children.Add(paragraph);
                    break;
            }
        }

        if (card.Attachments.Length > 0)
            panel.Children.Add(BuildAttachmentStrip(card.Attachments, service));

        return panel;
    }

    private static UIElement BuildTodoRow(NoteBlock block, Action<int>? onToggleTodo, Action<string>? onSelectTag)
    {
        var grid = new Grid { Margin = new Thickness(0, 1.5, 0, 1.5) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var check = new CheckBox
        {
            IsChecked = block.IsChecked,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 6, 0),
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

        var text = CreateInlineTextBlock(block.Text, 13.5, block.IsChecked ? "WarmMuted" : "WarmInk", onSelectTag);
        if (block.IsChecked)
        {
            text.TextDecorations = TextDecorations.Strikethrough;
            text.Opacity = 0.72;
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
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 4, 0, 5)
        };
        container.SetResourceReference(Border.BackgroundProperty, "WarmCanvas");
        container.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var stack = new StackPanel();
        var header = new DockPanel
        {
            LastChildFill = true,
            Margin = new Thickness(8, 4, 6, 4)
        };
        var copyBtn = CreateMiniActionButton("复制代码", () => onCopyCode?.Invoke(block.Text));
        DockPanel.SetDock(copyBtn, Dock.Right);
        header.Children.Add(copyBtn);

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
            Padding = new Thickness(9, 7, 9, 8)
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
            var thumb = service.LoadThumbnail(attachment, 280);
            var border = new Border
            {
                Width = 128,
                Height = 80,
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 6, 6),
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

    private static TextBlock CreateInlineTextBlock(string text, double fontSize, string foregroundKey, Action<string>? onSelectTag)
    {
        var block = new TextBlock
        {
            FontSize = fontSize,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = fontSize * 1.48
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, foregroundKey);

        foreach (var inline in NoteMarkdownParser.ParseInlines(text))
        {
            switch (inline.Kind)
            {
                case NoteInlineKind.Bold:
                    block.Inlines.Add(new Run(inline.Text) { FontWeight = FontWeights.SemiBold });
                    break;

                case NoteInlineKind.Highlight:
                    var hl = new Run($" {inline.Text} ");
                    hl.SetResourceReference(TextElement.BackgroundProperty, "WarmSelected");
                    hl.SetResourceReference(TextElement.ForegroundProperty, "WarmSelectedText");
                    block.Inlines.Add(hl);
                    break;

                case NoteInlineKind.Code:
                    var code = new Run($" {inline.Text} ")
                    {
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = Math.Max(11.5, fontSize - 1)
                    };
                    code.SetResourceReference(TextElement.BackgroundProperty, "WarmResult");
                    block.Inlines.Add(code);
                    break;

                case NoteInlineKind.Strike:
                    var strike = new Run(inline.Text) { TextDecorations = TextDecorations.Strikethrough };
                    strike.SetResourceReference(TextElement.ForegroundProperty, "WarmMuted");
                    block.Inlines.Add(strike);
                    break;

                case NoteInlineKind.Tag:
                    var tagName = inline.Text;
                    var tagLink = new Hyperlink(new Run("#" + tagName)) { TextDecorations = null };
                    tagLink.SetResourceReference(TextElement.ForegroundProperty, "WarmAccent");
                    tagLink.FontWeight = FontWeights.Medium;
                    if (onSelectTag != null) tagLink.Click += (_, _) => onSelectTag(tagName);
                    block.Inlines.Add(tagLink);
                    break;

                case NoteInlineKind.Link:
                    var url = inline.Text;
                    var link = new Hyperlink(new Run(url));
                    link.SetResourceReference(TextElement.ForegroundProperty, "WarmAccent");
                    link.Click += (_, _) =>
                    {
                        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                        catch { }
                    };
                    block.Inlines.Add(link);
                    break;

                default:
                    block.Inlines.Add(new Run(inline.Text));
                    break;
            }
        }
        return block;
    }

    internal static Button CreateMiniActionButton(string label, Action onClick, bool accent = false)
    {
        var button = new Button
        {
            Content = label,
            FontSize = 11.5,
            Padding = new Thickness(7, 2.5, 7, 2.5),
            Margin = new Thickness(4, 0, 0, 0),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(1)
        };
        if (accent)
        {
            button.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
            button.SetResourceReference(Control.ForegroundProperty, "WarmSelectedText");
            button.SetResourceReference(Control.BorderBrushProperty, "WarmSelected");
        }
        else
        {
            button.SetResourceReference(Control.BackgroundProperty, "WarmResult");
            button.SetResourceReference(Control.ForegroundProperty, "WarmInk");
            button.SetResourceReference(Control.BorderBrushProperty, "WarmBorder");
        }
        button.Click += (_, _) => onClick();
        return button;
    }
}
