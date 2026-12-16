using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// 将 NoteMarkdownParser 解析出的块与组合行内样式渲染为 WPF 视觉树：
/// - 常规卡片（selectable=true）把全部段落、列表、待办与代码块统一装入单个只读 FlowDocument，
///   支持任意跨行拖选与 Ctrl+C 复制，同时保留待办勾选、#标签点击、链接点击与代码块一键复制；
/// - 卡片附件图片点击后直接以 QBox 贴图浮窗（PinImageWindow）展示原图。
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
        Brush? customAccent = null,
        bool selectable = true,
        FontFamily? customFont = null)
    {
        var panel = new StackPanel();
        var blocks = NoteMarkdownParser.ParseBlocks(card.Content);

        if (selectable)
        {
            if (blocks.Count > 0)
                panel.Children.Add(BuildUnifiedSelectableDocument(blocks, service, onToggleTodo, onSelectTag, onCopyCode, customInk, customMuted, customAccent, customFont));
        }
        else
        {
            BuildStaticBlocks(panel, blocks, service, onToggleTodo, onSelectTag, onCopyCode, customInk, customMuted, customAccent, customFont);
        }

        if (card.Attachments.Length > 0)
            panel.Children.Add(BuildAttachmentStrip(card.Attachments, service));

        return panel;
    }

    /// <summary>
    /// 构建整张卡片共享的单一只读 RichTextBox，彻底解决跨行文字无法拖选的问题。
    /// </summary>
    private static UIElement BuildUnifiedSelectableDocument(
        IReadOnlyList<NoteBlock> blocks,
        NotesService service,
        Action<int>? onToggleTodo,
        Action<string>? onSelectTag,
        Action<string>? onCopyCode,
        Brush? customInk,
        Brush? customMuted,
        Brush? customAccent,
        FontFamily? customFont)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(0),
            FontSize = 13.5,
            LineHeight = 21.5
        };
        if (customFont != null) doc.FontFamily = customFont;

        foreach (var block in blocks)
        {
            if (block.Kind is NoteBlockKind.Bullet or NoteBlockKind.OrderedList)
            {
                // 子项前后的父级编号沿用原文，避免 FlowDocument 从 1 重新计数。
                var item = new Paragraph { Margin = new Thickness(18 * block.ListDepth + 4, 1, 0, 2), LineHeight = 21.5 };
                item.Inlines.Add(new Run(block.Kind == NoteBlockKind.Bullet ? "•  " : $"{block.OrderNumber}. "));
                PopulateInlines(item.Inlines, block.Text, 13.5, onSelectTag, customAccent);
                doc.Blocks.Add(item);
                continue;
            }

            switch (block.Kind)
            {
                case NoteBlockKind.Divider:
                    var sepLine = new Border { Height = 1, Margin = new Thickness(0, 6, 0, 6), Opacity = 0.65 };
                    if (customMuted != null) sepLine.Background = customMuted;
                    else sepLine.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
                    doc.Blocks.Add(new BlockUIContainer(sepLine) { Margin = new Thickness(0) });
                    break;

                case NoteBlockKind.Image:
                    if (!string.IsNullOrWhiteSpace(block.ImagePath))
                        doc.Blocks.Add(new BlockUIContainer(BuildInlineImageBox(block.ImagePath, service, block.ImageWidth)) { Margin = new Thickness(0, 4, 0, 6) });
                    break;

                case NoteBlockKind.CodeBlock:
                    doc.Blocks.Add(BuildFlowCodeSection(block, onCopyCode));
                    break;

                case NoteBlockKind.Todo:
                    var todoPara = new Paragraph { Margin = new Thickness(18 * block.ListDepth, 2, 0, 3), LineHeight = 21.5 };
                    var check = new CheckBox
                    {
                        IsChecked = block.IsChecked,
                        Focusable = false,
                        Cursor = Cursors.Hand,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 7, -2)
                    };
                    if (onToggleTodo != null)
                    {
                        var lineIdx = block.LineIndex;
                        check.Click += (_, _) => onToggleTodo(lineIdx);
                    }
                    else
                    {
                        check.IsEnabled = false;
                    }
                    todoPara.Inlines.Add(new InlineUIContainer(check) { BaselineAlignment = BaselineAlignment.Center });
                    var textSpan = new Span();
                    if (block.IsChecked)
                    {
                        textSpan.TextDecorations = TextDecorations.Strikethrough;
                        if (customMuted != null) textSpan.Foreground = customMuted;
                        else textSpan.SetResourceReference(TextElement.ForegroundProperty, "WarmMuted");
                    }
                    PopulateInlines(textSpan.Inlines, block.Text, 13.5, onSelectTag, customAccent);
                    todoPara.Inlines.Add(textSpan);
                    doc.Blocks.Add(todoPara);
                    break;

                case NoteBlockKind.Quote:
                    var quotePara = new Paragraph
                    {
                        BorderThickness = new Thickness(3, 0, 0, 0),
                        Padding = new Thickness(9, 2, 4, 2),
                        Margin = new Thickness(0, 2, 0, 4),
                        FontSize = 13,
                        LineHeight = 20.5
                    };
                    if (customAccent != null) quotePara.BorderBrush = customAccent;
                    else quotePara.SetResourceReference(Block.BorderBrushProperty, "WarmAccent");
                    if (customMuted != null) quotePara.Foreground = customMuted;
                    else quotePara.SetResourceReference(TextElement.ForegroundProperty, "WarmMuted");
                    PopulateInlines(quotePara.Inlines, block.Text, 13, onSelectTag, customAccent);
                    doc.Blocks.Add(quotePara);
                    break;

                case NoteBlockKind.Heading:
                    var size = block.Level switch { 1 => 17.5, 2 => 15.5, _ => 14.0 };
                    var headPara = new Paragraph
                    {
                        FontSize = size,
                        FontWeight = block.Level == 1 ? FontWeights.Bold : FontWeights.SemiBold,
                        Margin = new Thickness(0, 4, 0, 5),
                        LineHeight = size * 1.48
                    };
                    PopulateInlines(headPara.Inlines, block.Text, size, onSelectTag, customAccent);
                    doc.Blocks.Add(headPara);
                    break;

                case NoteBlockKind.Table:
                    if (block.TableRows is { Length: > 0 } rows)
                    {
                        // 宽表单独横向滚动，避免撑开整张卡片；普通表格仍参与正文跨段选择。
                        if (rows[0].Length > 5)
                            doc.Blocks.Add(new BlockUIContainer(BuildStaticTable(rows, block.ColumnAlignments, onSelectTag, customInk, customAccent, customFont)));
                        else
                            doc.Blocks.Add(BuildFlowTable(rows, block.ColumnAlignments, onSelectTag, customAccent));
                    }
                    break;

                default:
                    var para = new Paragraph { Margin = new Thickness(0, 0, 0, 4), LineHeight = 21.5 };
                    PopulateInlines(para.Inlines, block.Text, 13.5, onSelectTag, customAccent);
                    doc.Blocks.Add(para);
                    break;
            }
        }

        var rtb = new RichTextBox(doc)
        {
            IsReadOnly = true,
            IsDocumentEnabled = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            Margin = new Thickness(-2, 0, 0, 0),
            FontSize = 13.5,
            IsTabStop = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        if (customFont != null) rtb.FontFamily = customFont;
        if (customInk != null) rtb.Foreground = customInk;
        else rtb.SetResourceReference(Control.ForegroundProperty, "WarmInk");
        // 普通短表仍可跨段选中。窄窗口按可用宽度压缩长列，避免固定列宽裁掉右侧文字。
        var flowTables = doc.Blocks.OfType<Table>().Select(t =>
            (Table: t, Widths: t.Columns.Select(c => c.Width.Value).ToArray())).ToArray();
        if (flowTables.Length > 0)
        {
            rtb.SizeChanged += (_, e) =>
            {
                if (!e.WidthChanged || e.NewSize.Width <= 8) return;
                foreach (var (table, widths) in flowTables)
                {
                    var scale = Math.Min(1, (e.NewSize.Width - 8) / widths.Sum());
                    for (var i = 0; i < widths.Length; i++)
                        table.Columns[i].Width = new GridLength(Math.Floor(widths[i] * scale));
                }
            };
        }
        ForwardMouseWheel(rtb);
        return rtb;
    }

    private static Section BuildFlowCodeSection(NoteBlock block, Action<string>? onCopyCode)
    {
        var section = new Section
        {
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 5, 0, 6),
            Padding = new Thickness(0)
        };
        section.SetResourceReference(TextElement.BackgroundProperty, "WarmCanvas");
        section.SetResourceReference(Block.BorderBrushProperty, "WarmBorder");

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

        var headerBorder = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = header };
        headerBorder.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        section.Blocks.Add(new BlockUIContainer(headerBorder) { Margin = new Thickness(0) });

        var codePara = new Paragraph(new Run(block.Text))
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            LineHeight = 19,
            Padding = new Thickness(10, 7, 10, 8),
            Margin = new Thickness(0)
        };
        codePara.SetResourceReference(TextElement.ForegroundProperty, "WarmInk");
        section.Blocks.Add(codePara);

        return section;
    }

    private static TextAlignment Alignment(string[]? alignments, int column) =>
        alignments != null && column < alignments.Length ? alignments[column] switch
        {
            "center" => TextAlignment.Center,
            "right" => TextAlignment.Right,
            _ => TextAlignment.Left
        } : TextAlignment.Left;

    private static Table BuildFlowTable(string[][] rows, string[]? alignments, Action<string>? onSelectTag, Brush? customAccent)
    {
        var table = new Table
        {
            CellSpacing = 0,
            Margin = new Thickness(0, 5, 0, 6),
            BorderThickness = new Thickness(1, 1, 0, 0)
        };
        table.SetResourceReference(Table.BorderBrushProperty, "WarmBorder");

        var colCount = rows[0].Length;
        for (var c = 0; c < colCount; c++)
            table.Columns.Add(new TableColumn { Width = new GridLength(ColumnWidth(rows, c)) });

        var group = new TableRowGroup();
        for (var r = 0; r < rows.Length; r++)
        {
            var tr = new TableRow();
            var isHeader = r == 0;
            if (isHeader)
                tr.SetResourceReference(TableRow.BackgroundProperty, "WarmResult");
            for (var c = 0; c < colCount; c++)
            {
                var p = new Paragraph
                {
                    Margin = new Thickness(0),
                    FontSize = 12.5,
                    TextAlignment = Alignment(alignments, c),
                    FontWeight = isHeader ? FontWeights.SemiBold : FontWeights.Normal,
                    LineHeight = 19
                };
                var cellText = c < rows[r].Length ? rows[r][c] : "";
                PopulateInlines(p.Inlines, cellText, 12.5, onSelectTag, customAccent);
                var cell = new TableCell(p)
                {
                    Padding = new Thickness(8, 4, 8, 4),
                    BorderThickness = new Thickness(0, 0, 1, 1)
                };
                cell.SetResourceReference(TableCell.BorderBrushProperty, "WarmBorder");
                tr.Cells.Add(cell);
            }
            group.Rows.Add(tr);
        }
        table.RowGroups.Add(group);
        return table;
    }

    // ==================== 静态渲染路径（专供悬浮卡片 2× 高清图片导出） ====================

    private static void BuildStaticBlocks(
        StackPanel panel,
        IReadOnlyList<NoteBlock> blocks,
        NotesService service,
        Action<int>? onToggleTodo,
        Action<string>? onSelectTag,
        Action<string>? onCopyCode,
        Brush? customInk,
        Brush? customMuted,
        Brush? customAccent,
        FontFamily? customFont)
    {
        foreach (var block in blocks)
        {
            switch (block.Kind)
            {
                case NoteBlockKind.Divider:
                    var divider = new Border { Height = 1, Margin = new Thickness(0, 7, 0, 7), Opacity = 0.6 };
                    if (customMuted != null) divider.Background = customMuted;
                    else divider.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
                    panel.Children.Add(divider);
                    break;

                case NoteBlockKind.Image:
                    if (!string.IsNullOrWhiteSpace(block.ImagePath))
                        panel.Children.Add(BuildInlineImageBox(block.ImagePath, service, block.ImageWidth));
                    break;

                case NoteBlockKind.CodeBlock:
                    panel.Children.Add(BuildStaticCodeBlock(block, onCopyCode));
                    break;

                case NoteBlockKind.Todo:
                    panel.Children.Add(BuildStaticTodoRow(block, onToggleTodo, onSelectTag, customInk, customMuted, customAccent, customFont));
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
                    quoteBorder.Child = CreateStaticTextBlock(block.Text, 13, "WarmMuted", onSelectTag, customMuted, customAccent, customFont);
                    panel.Children.Add(quoteBorder);
                    break;

                case NoteBlockKind.Heading:
                    var size = block.Level switch { 1 => 17.5, 2 => 15.5, _ => 14.0 };
                    var heading = CreateStaticTextBlock(block.Text, size, "WarmInk", onSelectTag, customInk, customAccent, customFont, block.Level == 1 ? FontWeights.Bold : FontWeights.SemiBold);
                    heading.Margin = new Thickness(0, 4, 0, 5);
                    panel.Children.Add(heading);
                    break;

                case NoteBlockKind.Table:
                    if (block.TableRows is { Length: > 0 } staticRows)
                        panel.Children.Add(BuildStaticTable(staticRows, block.ColumnAlignments, onSelectTag, customInk, customAccent, customFont));
                    break;

                case NoteBlockKind.Bullet:
                    panel.Children.Add(BuildStaticListRow(block.ListDepth, "•", block.Text, onSelectTag, customInk, customAccent, customFont));
                    break;

                case NoteBlockKind.OrderedList:
                    panel.Children.Add(BuildStaticListRow(block.ListDepth, $"{block.OrderNumber}.", block.Text, onSelectTag, customInk, customAccent, customFont));
                    break;

                default:
                    var paragraph = CreateStaticTextBlock(block.Text, 13.5, "WarmInk", onSelectTag, customInk, customAccent, customFont);
                    paragraph.Margin = new Thickness(0, 0, 0, 4);
                    panel.Children.Add(paragraph);
                    break;
            }
        }
    }

    private static UIElement BuildStaticListRow(int depth, string marker, string text, Action<string>? onSelectTag, Brush? customInk, Brush? customAccent, FontFamily? customFont)
    {
        var grid = new Grid { Margin = new Thickness(depth * 18, 1.5, 0, 2.5) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var markerText = new TextBlock { Text = marker, FontSize = 13, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(2, 1, 7, 0) };
        if (customAccent != null) markerText.Foreground = customAccent;
        else markerText.SetResourceReference(TextBlock.ForegroundProperty, "WarmAccent");
        var body = CreateStaticTextBlock(text, 13.5, "WarmInk", onSelectTag, customInk, customAccent, customFont);
        Grid.SetColumn(body, 1);
        grid.Children.Add(markerText);
        grid.Children.Add(body);
        return grid;
    }

    private static UIElement BuildStaticTodoRow(NoteBlock block, Action<int>? onToggleTodo, Action<string>? onSelectTag, Brush? customInk, Brush? customMuted, Brush? customAccent, FontFamily? customFont)
    {
        var grid = new Grid { Margin = new Thickness(block.ListDepth * 18, 2, 0, 2.5) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var check = new CheckBox { IsChecked = block.IsChecked, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 7, 0), Cursor = Cursors.Hand, Focusable = false };
        if (onToggleTodo != null) { var lineIdx = block.LineIndex; check.Click += (_, _) => onToggleTodo(lineIdx); }
        else check.IsEnabled = false;
        var text = CreateStaticTextBlock(block.Text, 13.5, block.IsChecked ? "WarmMuted" : "WarmInk", onSelectTag, block.IsChecked ? customMuted : customInk, customAccent, customFont, strikethrough: block.IsChecked);
        if (block.IsChecked) text.Opacity = 0.68;
        Grid.SetColumn(text, 1);
        grid.Children.Add(check);
        grid.Children.Add(text);
        return grid;
    }

    // 阅读态按中西文字宽估算，限制长列宽度，避免为每个单元格重复进行字体测量。
    private static double ColumnWidth(string[][] rows, int column)
    {
        var width = 80;
        foreach (var row in rows)
        {
            if (column >= row.Length) continue;
            var pixels = 18;
            foreach (var ch in row[column])
            {
                pixels += ch < 128 ? 7 : 13;
                if (pixels >= 320) return 320;
            }
            width = Math.Max(width, pixels);
        }
        return width;
    }

    private static UIElement BuildStaticTable(string[][] rows, string[]? alignments, Action<string>? onSelectTag, Brush? customInk, Brush? customAccent, FontFamily? customFont)
    {
        var outer = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1, 1, 0, 0),
            Margin = new Thickness(0, 5, 0, 6)
        };
        outer.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var grid = new Grid();
        var colCount = rows[0].Length;
        for (var c = 0; c < colCount; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ColumnWidth(rows, c)) });
        for (var r = 0; r < rows.Length; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var r = 0; r < rows.Length; r++)
        {
            var isHeader = r == 0;
            for (var c = 0; c < colCount; c++)
            {
                var cellBorder = new Border
                {
                    BorderThickness = new Thickness(0, 0, 1, 1),
                    Padding = new Thickness(8, 4, 8, 4)
                };
                cellBorder.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
                if (isHeader) cellBorder.SetResourceReference(Border.BackgroundProperty, "WarmResult");

                var cellText = c < rows[r].Length ? rows[r][c] : "";
                cellBorder.Child = CreateStaticTextBlock(cellText, 12.5, "WarmInk", onSelectTag, customInk, customAccent, customFont, isHeader ? FontWeights.SemiBold : FontWeights.Normal);
                ((TextBlock)cellBorder.Child).TextAlignment = Alignment(alignments, c);
                Grid.SetRow(cellBorder, r);
                Grid.SetColumn(cellBorder, c);
                grid.Children.Add(cellBorder);
            }
        }
        outer.Child = grid;
        outer.HorizontalAlignment = HorizontalAlignment.Left;
        return new ScrollViewer
        {
            Content = outer, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
        };
    }

    private static UIElement BuildInlineImageBox(string relativePath, NotesService service, int? width)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 3, 0, 5),
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = Cursors.Hand,
            ClipToBounds = true,
            ToolTip = "点击以贴图浮窗查看原图"
        };
        border.SetResourceReference(Border.BackgroundProperty, "WarmCanvas");
        border.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        if (width.HasValue)
        {
            border.HorizontalAlignment = HorizontalAlignment.Stretch;
            border.MaxWidth = width > 0 ? width.Value + 2 : double.PositiveInfinity;
        }
        var thumb = service.LoadThumbnail(relativePath, width switch
        {
            null => 520, 0 => 1280, _ => Math.Clamp(width.Value * 2, 128, 1600)
        });
        if (thumb != null)
        {
            border.Child = new Image
            {
                Source = thumb,
                MaxHeight = width.HasValue ? double.PositiveInfinity : 220,
                Stretch = Stretch.Uniform,
                StretchDirection = width.HasValue ? StretchDirection.Both : StretchDirection.DownOnly
            };
        }
        else
        {
            var missing = new TextBlock { Text = "图片文件已丢失", FontSize = 11.5, Padding = new Thickness(10, 6, 10, 6) };
            missing.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            border.Child = missing;
        }

        var path = relativePath;
        border.MouseLeftButtonUp += (_, _) => service.PreviewAttachmentAsPin(path);
        return border;
    }

    private static UIElement BuildStaticCodeBlock(NoteBlock block, Action<string>? onCopyCode)
    {
        var container = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Margin = new Thickness(0, 5, 0, 6) };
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
        var lang = new TextBlock { Text = string.IsNullOrWhiteSpace(block.Language) ? "code" : block.Language, FontFamily = new FontFamily("Consolas"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        lang.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        header.Children.Add(lang);
        stack.Children.Add(header);
        var sep = new Border { Height = 1 };
        sep.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
        stack.Children.Add(sep);
        var codeBlock = new TextBlock { Text = block.Text, FontFamily = new FontFamily("Consolas"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(10, 7, 10, 8) };
        codeBlock.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
        stack.Children.Add(codeBlock);
        container.Child = stack;
        return container;
    }

    private static TextBlock CreateStaticTextBlock(
        string text, double fontSize, string foregroundKey, Action<string>? onSelectTag,
        Brush? customForeground, Brush? customAccent, FontFamily? customFont, FontWeight? fontWeight = null, bool strikethrough = false)
    {
        var tb = new TextBlock { FontSize = fontSize, TextWrapping = TextWrapping.Wrap, LineHeight = fontSize * 1.58 };
        if (customFont != null) tb.FontFamily = customFont;
        if (fontWeight.HasValue) tb.FontWeight = fontWeight.Value;
        if (strikethrough) tb.TextDecorations = TextDecorations.Strikethrough;
        if (customForeground != null) tb.Foreground = customForeground;
        else tb.SetResourceReference(TextBlock.ForegroundProperty, foregroundKey);
        PopulateInlines(tb.Inlines, text, fontSize, onSelectTag, customAccent);
        return tb;
    }

    private static UIElement BuildAttachmentStrip(string[] attachments, NotesService service)
    {
        var wrap = new WrapPanel { Margin = new Thickness(0, 7, 0, 2) };
        foreach (var attachment in attachments)
        {
            var thumb = service.LoadThumbnail(attachment, 320);
            var border = new Border
            {
                Width = 136,
                Height = 84,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 7, 6),
                ClipToBounds = true,
                Cursor = Cursors.Hand,
                ToolTip = "点击以贴图浮窗展示原图"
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
            // 统一复用 QBox 贴图浮窗预览原图（支持滚轮缩放、拖动、双击关闭与 OCR）。
            border.MouseLeftButtonUp += (_, _) => service.PreviewAttachmentAsPin(path);
            wrap.Children.Add(border);
        }
        return wrap;
    }

    private static void PopulateInlines(
        InlineCollection target,
        string text,
        double fontSize,
        Action<string>? onSelectTag,
        Brush? customAccent)
    {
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
                target.Add(tagLink);
                continue;
            }

            if (inline.Kind == NoteInlineKind.Link)
            {
                var url = string.IsNullOrWhiteSpace(inline.Url) ? inline.Text : inline.Url;
                var link = new Hyperlink(new Run(inline.Text));
                if (customAccent != null) link.Foreground = customAccent;
                else link.SetResourceReference(TextElement.ForegroundProperty, "WarmAccent");
                link.Click += (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                    catch { }
                };
                target.Add(link);
                continue;
            }

            var run = new Run(inline.Text);
            if ((inline.Style & NoteInlineStyle.Bold) != 0)
                run.FontWeight = FontWeights.Bold;
            if ((inline.Style & NoteInlineStyle.Italic) != 0)
                run.FontStyle = FontStyles.Italic;

            var decorations = new TextDecorationCollection();
            if ((inline.Style & NoteInlineStyle.Underline) != 0)
                decorations.Add(TextDecorations.Underline);
            if ((inline.Style & NoteInlineStyle.Strike) != 0)
                decorations.Add(TextDecorations.Strikethrough);
            if (decorations.Count > 0)
                run.TextDecorations = decorations;

            if ((inline.Style & NoteInlineStyle.Highlight) != 0)
                run.Background = RichNoteSerializer.GetHighlightBrush(inline.HighlightColor);

            if ((inline.Style & NoteInlineStyle.Code) != 0)
            {
                run.FontFamily = new FontFamily("Consolas");
                run.FontSize = Math.Max(11.5, fontSize - 1);
                run.SetResourceReference(TextElement.BackgroundProperty, "WarmResult");
            }

            target.Add(run);
        }
    }

    private static void ForwardMouseWheel(UIElement element)
    {
        element.PreviewMouseWheel += (sender, e) =>
        {
            if (e.Handled || sender is not DependencyObject dep) return;
            e.Handled = true;
            var parent = VisualTreeHelper.GetParent(dep) as UIElement;
            if (parent == null) return;
            var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent,
                Source = sender
            };
            parent.RaiseEvent(forwarded);
        };
    }
}
