using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// Flomo 风格所见即所得卡片输入器：
/// 支持富文本加粗/下划线/荧光高亮/有序无序列表/待办/代码块/贴图、# 标签弹出联想与实时总字数统计。
/// </summary>
internal sealed class NoteComposerControl : UserControl
{
    private readonly NotesService _service;
    private readonly bool _compact;
    private readonly RichTextBox _editor;
    private readonly TextBlock _placeholder;
    private readonly WrapPanel _attachmentStrip;
    private readonly DockPanel _editingBannerRow;
    private readonly TextBlock _wordCountText;
    private readonly Button _submitButton;
    private readonly Button _tagButton;
    private readonly Button _formatButton;
    private readonly Popup _formatPopup;
    private readonly Popup _tagPopup;
    private readonly StackPanel _tagPopupList;
    private readonly List<string> _pendingAttachments = [];
    private string? _editingCardId;
    private string? _pendingSourceTitle;
    private bool _suppressDraftSync;

    public NoteComposerControl(NotesService service, bool compact)
    {
        _service = service;
        _compact = compact;

        var outer = new Border
        {
            CornerRadius = new CornerRadius(compact ? 10 : 12),
            BorderThickness = new Thickness(1.2),
            Padding = new Thickness(compact ? 11 : 14, compact ? 9 : 11, compact ? 11 : 14, compact ? 9 : 10),
            Effect = new DropShadowEffect
            {
                BlurRadius = 10,
                ShadowDepth = 2,
                Opacity = 0.06,
                Color = Colors.Black
            }
        };
        outer.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        outer.SetResourceReference(Border.BorderBrushProperty, compact ? "WarmAccent" : "WarmBorder");

        var root = new StackPanel();

        // 编辑模式横幅
        _editingBannerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6), Visibility = Visibility.Collapsed };
        var cancelBtn = NotesThemeHelpers.CreatePillButton("取消编辑", CancelEdit, cornerRadius: 5);
        cancelBtn.FontSize = 11.5;
        cancelBtn.Padding = new Thickness(8, 2.5, 8, 2.5);
        cancelBtn.Margin = new Thickness(0);
        DockPanel.SetDock(cancelBtn, Dock.Right);
        _editingBannerRow.Children.Add(cancelBtn);

        var editingLabel = new TextBlock
        {
            Text = "正在编辑卡片",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        editingLabel.SetResourceReference(TextBlock.ForegroundProperty, "WarmAccent");
        _editingBannerRow.Children.Add(editingLabel);
        root.Children.Add(_editingBannerRow);

        // 所见即所得富文本输入区 + 精简占位提示
        var editorHost = new Grid();
        _editor = new RichTextBox
        {
            Document = new FlowDocument { PagePadding = new Thickness(0), LineHeight = 21 },
            AcceptsReturn = true,
            AcceptsTab = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MinHeight = compact ? 54 : 70,
            MaxHeight = compact ? 140 : 200,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            FontSize = compact ? 13 : 13.5,
            Padding = new Thickness(0)
        };
        _editor.Document.Blocks.Add(new Paragraph { Margin = new Thickness(0, 0, 0, 4) });
        _editor.SetResourceReference(Control.ForegroundProperty, "WarmInk");
        _editor.SetResourceReference(RichTextBox.CaretBrushProperty, "WarmAccent");
        _editor.TextChanged += OnEditorTextChanged;
        _editor.PreviewKeyDown += OnEditorPreviewKeyDown;
        _editor.PreviewTextInput += OnEditorPreviewTextInput;
        _editor.GotKeyboardFocus += (_, _) => outer.SetResourceReference(Border.BorderBrushProperty, "WarmAccent");
        _editor.LostKeyboardFocus += (_, _) => outer.SetResourceReference(Border.BorderBrushProperty, compact ? "WarmAccent" : "WarmBorder");
        DataObject.AddPastingHandler(_editor, OnEditorPasting);

        _placeholder = new TextBlock
        {
            Text = "随便记点什么...",
            FontSize = compact ? 13 : 13.5,
            IsHitTestVisible = false,
            Opacity = 0.68,
            Margin = new Thickness(2, 1, 0, 0)
        };
        _placeholder.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");

        editorHost.Children.Add(_editor);
        editorHost.Children.Add(_placeholder);
        root.Children.Add(editorHost);

        // 待发送图片附件预览条
        _attachmentStrip = new WrapPanel { Margin = new Thickness(0, 7, 0, 2), Visibility = Visibility.Collapsed };
        root.Children.Add(_attachmentStrip);

        // 分割线
        var divider = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 7), Opacity = 0.7 };
        divider.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
        root.Children.Add(divider);

        // 底部工具条：左侧矢量图标，右侧实时字数 + 保留原有样式的「存入卡片 · Ctrl+Enter」按钮
        var footer = new DockPanel { LastChildFill = true };

        var rightZone = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _wordCountText = new TextBlock
        {
            Text = "0",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        _wordCountText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        rightZone.Children.Add(_wordCountText);

        _submitButton = new Button
        {
            Content = compact ? "存入 · Ctrl+Enter" : "存入卡片 · Ctrl+Enter",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(12, 5.5, 12, 5.5),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0),
            Template = NotesThemeHelpers.CreateFlatButtonTemplate(7)
        };
        _submitButton.SetResourceReference(Control.BackgroundProperty, "WarmAccent");
        _submitButton.SetResourceReference(Control.ForegroundProperty, "WarmOnAccent");
        _submitButton.Click += (_, _) => Submit();
        rightZone.Children.Add(_submitButton);
        DockPanel.SetDock(rightZone, Dock.Right);
        footer.Children.Add(rightZone);

        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _tagButton = NotesThemeHelpers.CreateIconButton(null, "#", "插入 #标签（弹出已有标签列表）", ToggleTagPopup);
        tools.Children.Add(_tagButton);
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.ImageGlyph, null, "贴入剪贴板图片 (Ctrl+V)", PasteImageFromClipboard));

        var sep = new Border { Width = 1, Height = 15, Margin = new Thickness(4, 0, 6, 0), Opacity = 0.7 };
        sep.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
        tools.Children.Add(sep);

        _formatButton = NotesThemeHelpers.CreateIconButton(null, "Aa", "文字格式（加粗 / 下划线 / 荧光高亮）", ToggleFormatPopup);
        tools.Children.Add(_formatButton);
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.BulletListGlyph, null, "无序列表", () => ApplyListCommand(EditingCommands.ToggleBullets)));
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.OrderedListGlyph, null, "有序列表", () => ApplyListCommand(EditingCommands.ToggleNumbering)));
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.TodoGlyph, null, "插入待办项", InsertTodoItem));
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.CodeGlyph, null, "插入代码块", InsertCodeFence));
        footer.Children.Add(tools);

        root.Children.Add(footer);
        outer.Child = root;
        Content = outer;

        // Aa 悬浮格式胶囊 Popup（B / U / 高亮）
        _formatPopup = BuildFormatPopup();

        // # 标签联想下拉 Popup
        _tagPopupList = new StackPanel();
        _tagPopup = BuildTagPopup(_tagPopupList);
    }

    public event Action<string>? SubmittedNotice;

    public bool IsEditing => _editingCardId != null;

    public void FocusInput()
    {
        _editor.Focus();
        _editor.CaretPosition = _editor.Document.ContentEnd;
    }

    public void LoadDraft()
    {
        if (_editingCardId != null) return;
        _suppressDraftSync = true;
        try
        {
            RichNoteSerializer.LoadMarkdown(_editor.Document, _service.Draft);
            UpdatePlaceholderAndCount();
        }
        finally { _suppressDraftSync = false; }
    }

    public void AppendGrabbedText(string text, string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var current = RichNoteSerializer.ToMarkdown(_editor.Document);
        var quoted = text.Contains('\n') ? text : $"> {text}";
        var next = string.IsNullOrWhiteSpace(current) ? quoted : current.TrimEnd() + "\n\n" + quoted;
        RichNoteSerializer.LoadMarkdown(_editor.Document, next);
        if (!string.IsNullOrWhiteSpace(windowTitle))
            _pendingSourceTitle = windowTitle;
        UpdatePlaceholderAndCount();
        FocusInput();
    }

    public void BeginEdit(NoteCard card)
    {
        _editingCardId = card.Id;
        _pendingSourceTitle = null;
        _pendingAttachments.Clear();
        _pendingAttachments.AddRange(card.Attachments);
        _suppressDraftSync = true;
        try
        {
            RichNoteSerializer.LoadMarkdown(_editor.Document, card.Content);
            UpdatePlaceholderAndCount();
        }
        finally { _suppressDraftSync = false; }

        _editingBannerRow.Visibility = Visibility.Visible;
        _submitButton.Content = "保存修改 · Ctrl+Enter";
        RebuildAttachmentStrip();
        FocusInput();
    }

    public void CancelEdit()
    {
        if (_editingCardId == null) return;
        _editingCardId = null;
        _pendingSourceTitle = null;
        _pendingAttachments.Clear();
        _editingBannerRow.Visibility = Visibility.Collapsed;
        _submitButton.Content = _compact ? "存入 · Ctrl+Enter" : "存入卡片 · Ctrl+Enter";
        RebuildAttachmentStrip();
        LoadDraft();
    }

    public bool Submit()
    {
        _formatPopup.IsOpen = false;
        _tagPopup.IsOpen = false;

        var markdown = RichNoteSerializer.ToMarkdown(_editor.Document).TrimEnd();
        if (string.IsNullOrWhiteSpace(markdown) && _pendingAttachments.Count == 0)
        {
            SubmittedNotice?.Invoke("请输入内容或贴入图片后再存入");
            return false;
        }

        if (_editingCardId != null)
        {
            _service.Update(_editingCardId, markdown, _pendingAttachments);
            _editingCardId = null;
            _pendingAttachments.Clear();
            _editingBannerRow.Visibility = Visibility.Collapsed;
            _submitButton.Content = _compact ? "存入 · Ctrl+Enter" : "存入卡片 · Ctrl+Enter";
            RebuildAttachmentStrip();
            LoadDraft();
            SubmittedNotice?.Invoke("已更新卡片并同步本地 .md");
            return true;
        }

        var source = _pendingSourceTitle ?? (_compact ? "快捷浮窗" : "工作台速记");
        _service.Create(markdown, source, _pendingAttachments);
        _pendingSourceTitle = null;
        _pendingAttachments.Clear();
        RebuildAttachmentStrip();
        _suppressDraftSync = true;
        try
        {
            RichNoteSerializer.LoadMarkdown(_editor.Document, "");
            UpdatePlaceholderAndCount();
        }
        finally { _suppressDraftSync = false; }
        _service.UpdateDraft("");
        SubmittedNotice?.Invoke("已存入新卡片");
        return true;
    }

    private Popup BuildFormatPopup()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };

        var boldBtn = CreatePopupFormatButton("B", FontWeights.Bold, null, "加粗 (Ctrl+B)", () => ToggleRichBold());
        var underlineBtn = CreatePopupFormatButton("U", FontWeights.SemiBold, TextDecorations.Underline, "下划线 (Ctrl+U)", () => ToggleRichUnderline());
        var hlBtn = NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.HighlightGlyph, null, "荧光高亮", () => ToggleRichHighlight(), size: 28);
        hlBtn.Margin = new Thickness(0);

        row.Children.Add(boldBtn);
        row.Children.Add(underlineBtn);
        row.Children.Add(hlBtn);

        var border = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(5, 4, 5, 4),
            Child = row,
            Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.14, Color = Colors.Black }
        };
        border.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        border.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        return new Popup
        {
            PlacementTarget = _formatButton,
            Placement = PlacementMode.Top,
            VerticalOffset = -4,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = border
        };
    }

    private static Button CreatePopupFormatButton(string text, FontWeight weight, TextDecorationCollection? dec, string tooltip, Action onClick)
    {
        var tb = new TextBlock { Text = text, FontSize = 13, FontWeight = weight, TextDecorations = dec, VerticalAlignment = VerticalAlignment.Center };
        var btn = new Button
        {
            Width = 28,
            Height = 28,
            Content = tb,
            ToolTip = tooltip,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Margin = new Thickness(0, 0, 2, 0),
            Template = NotesThemeHelpers.CreateFlatButtonTemplate(6)
        };
        btn.SetResourceReference(Control.ForegroundProperty, "WarmInk");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private Popup BuildTagPopup(StackPanel listHost)
    {
        var scroll = new ScrollViewer
        {
            MaxHeight = 200,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = listHost
        };
        var border = new Border
        {
            Width = 176,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 5, 4, 5),
            Child = scroll,
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.16, Color = Colors.Black }
        };
        border.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        border.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        return new Popup
        {
            PlacementTarget = _tagButton,
            Placement = PlacementMode.Top,
            VerticalOffset = -4,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = border
        };
    }

    private void ToggleFormatPopup()
    {
        _tagPopup.IsOpen = false;
        _formatPopup.IsOpen = !_formatPopup.IsOpen;
    }

    private void ToggleTagPopup()
    {
        _formatPopup.IsOpen = false;
        if (_tagPopup.IsOpen)
        {
            _tagPopup.IsOpen = false;
            return;
        }
        OpenTagPopup(fromTypedHash: false);
    }

    private void OpenTagPopup(bool fromTypedHash)
    {
        _tagPopupList.Children.Clear();
        var header = new TextBlock
        {
            Text = "选择已有标签",
            FontSize = 11,
            Margin = new Thickness(8, 2, 8, 4)
        };
        header.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        _tagPopupList.Children.Add(header);

        var tags = _service.GetTagCounts();
        if (tags.Length == 0)
        {
            var empty = new TextBlock
            {
                Text = "暂无已有标签，可直接输入 #名称",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8, 3, 8, 4)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            _tagPopupList.Children.Add(empty);
        }
        else
        {
            foreach (var item in tags)
            {
                var tagName = item.Tag;
                var rowDock = new DockPanel { LastChildFill = true };
                var cnt = new TextBlock { Text = item.Count.ToString(), FontSize = 11, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(cnt, Dock.Right);
                rowDock.Children.Add(cnt);
                rowDock.Children.Add(new TextBlock { Text = "#" + tagName, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis });

                var btn = new Button
                {
                    Content = rowDock,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(8, 5, 8, 5),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Cursor = Cursors.Hand,
                    Template = NotesThemeHelpers.CreateFlatButtonTemplate(6, HorizontalAlignment.Stretch)
                };
                btn.SetResourceReference(Control.ForegroundProperty, "WarmInk");
                btn.Click += (_, _) => InsertStyledTag(tagName, replacePrecedingHash: fromTypedHash);
                _tagPopupList.Children.Add(btn);
            }
        }

        _tagPopup.IsOpen = true;
    }

    private void InsertStyledTag(string tagName, bool replacePrecedingHash)
    {
        _tagPopup.IsOpen = false;
        _editor.Focus();

        if (replacePrecedingHash)
        {
            var before = _editor.CaretPosition.GetPositionAtOffset(-1);
            if (before != null)
            {
                var range = new TextRange(before, _editor.CaretPosition);
                if (range.Text == "#") range.Text = "";
            }
        }

        var caret = _editor.CaretPosition;
        var tagRun = new Run("#" + tagName) { FontWeight = FontWeights.Medium };
        tagRun.SetResourceReference(TextElement.ForegroundProperty, "WarmAccent");

        var paragraph = caret.Paragraph;
        if (paragraph == null)
        {
            paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 4) };
            _editor.Document.Blocks.Add(paragraph);
            paragraph.Inlines.Add(tagRun);
            var tail = new Run(" ");
            paragraph.Inlines.Add(tail);
            _editor.CaretPosition = tail.ContentEnd;
        }
        else
        {
            if (caret.Parent is Run splitRun)
            {
                var nextRun = splitRun.SplitText(caret);
                paragraph.Inlines.InsertBefore(nextRun, tagRun);
                var spaceRun = new Run(" ");
                paragraph.Inlines.InsertAfter(tagRun, spaceRun);
                _editor.CaretPosition = spaceRun.ContentEnd;
            }
            else
            {
                paragraph.Inlines.Add(tagRun);
                var spaceRun = new Run(" ");
                paragraph.Inlines.Add(spaceRun);
                _editor.CaretPosition = spaceRun.ContentEnd;
            }
        }
        UpdatePlaceholderAndCount();
    }

    private void ToggleRichBold()
    {
        _editor.Focus();
        EditingCommands.ToggleBold.Execute(null, _editor);
        _formatPopup.IsOpen = false;
    }

    private void ToggleRichUnderline()
    {
        _editor.Focus();
        EditingCommands.ToggleUnderline.Execute(null, _editor);
        _formatPopup.IsOpen = false;
    }

    private void ToggleRichHighlight()
    {
        _editor.Focus();
        var selection = _editor.Selection;
        if (!selection.IsEmpty)
        {
            var current = selection.GetPropertyValue(TextElement.BackgroundProperty) as Brush;
            if (RichNoteSerializer.IsHighlightBrush(current))
                selection.ApplyPropertyValue(TextElement.BackgroundProperty, Brushes.Transparent);
            else
                selection.ApplyPropertyValue(TextElement.BackgroundProperty, RichNoteSerializer.CreateHighlightBrush());
        }
        _formatPopup.IsOpen = false;
    }

    private void ApplyListCommand(RoutedUICommand command)
    {
        _editor.Focus();
        command.Execute(null, _editor);
    }

    private void InsertTodoItem()
    {
        _editor.Focus();
        _editor.CaretPosition.InsertTextInRun("- [ ] ");
        UpdatePlaceholderAndCount();
    }

    private void InsertCodeFence()
    {
        _editor.Focus();
        var para = new Paragraph(new Run("```\n\n```") { FontFamily = new FontFamily("Consolas") }) { Margin = new Thickness(0, 2, 0, 4) };
        _editor.Document.Blocks.Add(para);
        _editor.CaretPosition = para.ContentEnd;
        UpdatePlaceholderAndCount();
    }

    private void OnEditorPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (e.Text == "#" && _service.GetTagCounts().Length > 0)
            Dispatcher.BeginInvoke(() => OpenTagPopup(fromTypedHash: true));
    }

    private void OnEditorTextChanged(object sender, TextChangedEventArgs e)
    {
        UpdatePlaceholderAndCount();
        if (!_suppressDraftSync && _editingCardId == null)
            _service.UpdateDraft(RichNoteSerializer.ToMarkdown(_editor.Document));
    }

    private void OnEditorPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            Submit();
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (_tagPopup.IsOpen || _formatPopup.IsOpen)
            {
                _tagPopup.IsOpen = false;
                _formatPopup.IsOpen = false;
                e.Handled = true;
                return;
            }
            if (_editingCardId != null)
            {
                e.Handled = true;
                CancelEdit();
            }
        }
    }

    private void OnEditorPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetDataPresent(DataFormats.Text) || e.DataObject.GetDataPresent(DataFormats.UnicodeText))
            return;
        if (!System.Windows.Clipboard.ContainsImage()) return;
        var relative = _service.TrySaveClipboardImage();
        if (string.IsNullOrEmpty(relative)) return;
        e.CancelCommand();
        if (!_pendingAttachments.Contains(relative))
            _pendingAttachments.Add(relative);
        RebuildAttachmentStrip();
        SubmittedNotice?.Invoke("已贴入截图附件");
    }

    private void PasteImageFromClipboard()
    {
        var relative = _service.TrySaveClipboardImage();
        if (string.IsNullOrEmpty(relative))
        {
            SubmittedNotice?.Invoke("当前剪贴板中没有图片");
            return;
        }
        if (!_pendingAttachments.Contains(relative))
            _pendingAttachments.Add(relative);
        RebuildAttachmentStrip();
        SubmittedNotice?.Invoke("已添加图片附件");
    }

    private void RebuildAttachmentStrip()
    {
        _attachmentStrip.Children.Clear();
        if (_pendingAttachments.Count == 0)
        {
            _attachmentStrip.Visibility = Visibility.Collapsed;
            return;
        }
        _attachmentStrip.Visibility = Visibility.Visible;
        foreach (var path in _pendingAttachments)
        {
            var grid = new Grid { Width = 78, Height = 54, Margin = new Thickness(0, 0, 6, 4) };
            var border = new Border { CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), ClipToBounds = true };
            border.SetResourceReference(Border.BackgroundProperty, "WarmResult");
            border.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
            var thumb = _service.LoadThumbnail(path, 160);
            if (thumb != null) border.Child = new Image { Source = thumb, Stretch = Stretch.UniformToFill };
            grid.Children.Add(border);

            var currentPath = path;
            var remove = new Button
            {
                Content = "×",
                Width = 18,
                Height = 18,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Cursor = Cursors.Hand,
                Template = NotesThemeHelpers.CreateFlatButtonTemplate(4)
            };
            remove.SetResourceReference(Control.BackgroundProperty, "WarmSurface");
            remove.SetResourceReference(Control.ForegroundProperty, "WarmInk");
            remove.Click += (_, _) =>
            {
                _pendingAttachments.Remove(currentPath);
                RebuildAttachmentStrip();
            };
            grid.Children.Add(remove);
            _attachmentStrip.Children.Add(grid);
        }
    }

    private void UpdatePlaceholderAndCount()
    {
        var raw = new TextRange(_editor.Document.ContentStart, _editor.Document.ContentEnd).Text.Trim();
        _placeholder.Visibility = string.IsNullOrEmpty(raw) ? Visibility.Visible : Visibility.Collapsed;
        var count = 0;
        foreach (var ch in raw)
            if (!char.IsWhiteSpace(ch)) count++;
        _wordCountText.Text = count.ToString();
    }
}

internal static class RunExtensions
{
    public static Run SplitText(this Run run, TextPointer splitPoint)
    {
        var tailText = new TextRange(splitPoint, run.ContentEnd).Text;
        new TextRange(splitPoint, run.ContentEnd).Text = "";
        var next = new Run(tailText);
        if (run.Parent is Paragraph paragraph)
            paragraph.Inlines.InsertAfter(run, next);
        return next;
    }
}
