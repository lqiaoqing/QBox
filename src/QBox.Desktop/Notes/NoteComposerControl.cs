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
/// Flomo 风格所见即所得卡片输入器（支持顶部新建模式与卡片原位编辑模式）：
/// - 所有工具栏与格式按钮均 Focusable=False，绝不抢占 RichTextBox 焦点或清空选区；
/// - 真·所见即所得：加粗/下划线/荧光高亮/紧凑列表/可勾选待办/视觉代码块/彩色 #标签；
/// - 实时统计总字数，支持 # 标签弹窗联想与 Ctrl+V 直接贴图。
/// </summary>
internal sealed class NoteComposerControl : UserControl
{
    private readonly NotesService _service;
    private readonly bool _compact;
    private readonly bool _inlineEdit;
    private readonly Action? _onCancelInline;
    private readonly Action? _onSavedInline;
    private readonly RichTextBox _editor;
    private readonly TextBlock _placeholder;
    private readonly WrapPanel _attachmentStrip;
    private readonly TextBlock _wordCountText;
    private readonly Button _submitButton;
    private readonly Button _tagButton;
    private readonly Button _formatButton;
    private readonly Button _boldBtn;
    private readonly Button _underlineBtn;
    private readonly Button _highlightBtn;
    private readonly Popup _formatPopup;
    private readonly Popup _tagPopup;
    private readonly StackPanel _tagPopupList;
    private readonly List<string> _pendingAttachments = [];
    private string? _editingCardId;
    private string? _pendingSourceTitle;
    private bool _suppressDraftSync;
    private bool _pendingHighlightTyping;

    public NoteComposerControl(
        NotesService service,
        bool compact,
        bool inlineEdit = false,
        NoteCard? editCard = null,
        Action? onCancelInline = null,
        Action? onSavedInline = null)
    {
        _service = service;
        _compact = compact;
        _inlineEdit = inlineEdit;
        _onCancelInline = onCancelInline;
        _onSavedInline = onSavedInline;

        var outer = new Border
        {
            CornerRadius = new CornerRadius(compact ? 10 : 12),
            BorderThickness = new Thickness(inlineEdit ? 1.5 : 1.2),
            Padding = new Thickness(compact ? 11 : 14, compact ? 9 : 11, compact ? 11 : 14, compact ? 9 : 10),
            Effect = new DropShadowEffect
            {
                BlurRadius = 10,
                ShadowDepth = 2,
                Opacity = 0.065,
                Color = Colors.Black
            }
        };
        outer.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        outer.SetResourceReference(Border.BorderBrushProperty, (compact || inlineEdit) ? "WarmAccent" : "WarmBorder");

        var root = new StackPanel();

        // 所见即所得编辑区 + 精简占位词「随便记点什么...」
        var editorHost = new Grid();
        var doc = new FlowDocument();
        RichNoteSerializer.ApplyDocumentStyles(doc);
        doc.Blocks.Add(RichNoteSerializer.CreateNormalParagraph());

        _editor = new RichTextBox
        {
            Document = doc,
            AcceptsReturn = true,
            AcceptsTab = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MinHeight = compact ? 54 : 70,
            MaxHeight = compact ? 150 : 240,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            FontSize = compact ? 13 : 13.5,
            Padding = new Thickness(0)
        };
        _editor.SetResourceReference(Control.ForegroundProperty, "WarmInk");
        _editor.SetResourceReference(RichTextBox.CaretBrushProperty, "WarmAccent");
        _editor.TextChanged += OnEditorTextChanged;
        _editor.SelectionChanged += (_, _) => UpdateFormatButtonStates();
        _editor.PreviewKeyDown += OnEditorPreviewKeyDown;
        _editor.PreviewTextInput += OnEditorPreviewTextInput;
        _editor.GotKeyboardFocus += (_, _) => outer.SetResourceReference(Border.BorderBrushProperty, "WarmAccent");
        _editor.LostKeyboardFocus += (_, _) => outer.SetResourceReference(Border.BorderBrushProperty, (compact || inlineEdit) ? "WarmAccent" : "WarmBorder");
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

        // 待发送图片附件条
        _attachmentStrip = new WrapPanel { Margin = new Thickness(0, 7, 0, 2), Visibility = Visibility.Collapsed };
        root.Children.Add(_attachmentStrip);

        // 分割线
        var divider = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 7), Opacity = 0.7 };
        divider.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
        root.Children.Add(divider);

        // 底部工具条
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

        if (inlineEdit)
        {
            var cancelBtn = NotesThemeHelpers.CreatePillButton("取消", () => _onCancelInline?.Invoke(), cornerRadius: 7, focusable: false);
            cancelBtn.Padding = new Thickness(10, 5, 10, 5);
            cancelBtn.Margin = new Thickness(0, 0, 6, 0);
            rightZone.Children.Add(cancelBtn);
        }

        _submitButton = new Button
        {
            Content = inlineEdit ? "保存 · Ctrl+Enter" : (compact ? "存入 · Ctrl+Enter" : "存入卡片 · Ctrl+Enter"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(12, 5.5, 12, 5.5),
            Cursor = Cursors.Hand,
            Focusable = false,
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
        _tagButton = NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.TagGlyph, null, "插入 #标签（弹出已有标签列表）", ToggleTagPopup, focusable: false, glyphSize: 13.5);
        tools.Children.Add(_tagButton);
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.ImageGlyph, null, "贴入剪贴板图片 (Ctrl+V)", PasteImageFromClipboard, focusable: false));

        var sep = new Border { Width = 1, Height = 15, Margin = new Thickness(4, 0, 6, 0), Opacity = 0.7 };
        sep.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
        tools.Children.Add(sep);

        _formatButton = NotesThemeHelpers.CreateIconButton(null, "Aa", "文字格式（加粗 / 下划线 / 荧光高亮）", ToggleFormatPopup, focusable: false);
        tools.Children.Add(_formatButton);
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.BulletListGlyph, null, "无序列表", () => ApplyListCommand(EditingCommands.ToggleBullets), focusable: false));
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.OrderedListGlyph, null, "有序列表", () => ApplyListCommand(EditingCommands.ToggleNumbering), focusable: false));
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.TodoGlyph, null, "待办清单（所见即所得）", InsertTodoParagraph, focusable: false));
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.CodeGlyph, null, "代码块（所见即所得）", InsertCodeBlockParagraph, focusable: false));
        footer.Children.Add(tools);

        root.Children.Add(footer);
        outer.Child = root;
        Content = outer;

        // Aa 悬浮格式胶囊 Popup（全部 Focusable=False，绝不抢焦点）
        _boldBtn = NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.BoldGlyph, null, "加粗 (Ctrl+B)", ToggleRichBold, size: 30, focusable: false, glyphSize: 14, glyphThickness: 1.8);
        _underlineBtn = NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.UnderlineGlyph, null, "下划线 (Ctrl+U)", ToggleRichUnderline, size: 30, focusable: false, glyphSize: 14, glyphThickness: 1.55);
        _highlightBtn = NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.HighlighterGlyph, null, "荧光高亮", ToggleRichHighlight, size: 30, focusable: false, glyphSize: 15, glyphThickness: 1.45);
        _highlightBtn.Margin = new Thickness(0);
        _formatPopup = BuildFormatPopup();

        _tagPopupList = new StackPanel();
        _tagPopup = BuildTagPopup(_tagPopupList);

        if (editCard != null)
            LoadCardForEdit(editCard);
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
        if (_inlineEdit || _editingCardId != null) return;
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

    private void LoadCardForEdit(NoteCard card)
    {
        _editingCardId = card.Id;
        _pendingAttachments.Clear();
        _pendingAttachments.AddRange(card.Attachments);
        _suppressDraftSync = true;
        try
        {
            RichNoteSerializer.LoadMarkdown(_editor.Document, card.Content);
            UpdatePlaceholderAndCount();
        }
        finally { _suppressDraftSync = false; }
        RebuildAttachmentStrip();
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
            SubmittedNotice?.Invoke("已保存修改");
            _onSavedInline?.Invoke();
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
        row.Children.Add(_boldBtn);
        row.Children.Add(_underlineBtn);
        row.Children.Add(_highlightBtn);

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
            VerticalOffset = -5,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = border
        };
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
            VerticalOffset = -5,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = border
        };
    }

    private void ToggleFormatPopup()
    {
        _tagPopup.IsOpen = false;
        UpdateFormatButtonStates();
        _formatPopup.IsOpen = !_formatPopup.IsOpen;
    }

    private void ToggleTagPopup()
    {
        _formatPopup.IsOpen = false;
        if (_tagPopup.IsOpen) { _tagPopup.IsOpen = false; return; }
        OpenTagPopup(fromTypedHash: false);
    }

    private void OpenTagPopup(bool fromTypedHash)
    {
        _tagPopupList.Children.Clear();
        var header = new TextBlock { Text = "选择已有标签", FontSize = 11, Margin = new Thickness(8, 2, 8, 4) };
        header.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        _tagPopupList.Children.Add(header);

        var tags = _service.GetTagCounts();
        if (tags.Length == 0)
        {
            var empty = new TextBlock { Text = "暂无已有标签，直接输入 #名称 即可创建", FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 3, 8, 4) };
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
                    Focusable = false,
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
        var tagRun = RichNoteSerializer.CreateTagRun(tagName);
        var spaceRun = RichNoteSerializer.CreatePlainRun(" ");

        var paragraph = caret.Paragraph;
        if (paragraph == null)
        {
            paragraph = RichNoteSerializer.CreateNormalParagraph();
            _editor.Document.Blocks.Add(paragraph);
            paragraph.Inlines.Add(tagRun);
            paragraph.Inlines.Add(spaceRun);
            _editor.CaretPosition = spaceRun.ContentEnd;
        }
        else if (caret.Parent is Run splitRun)
        {
            var nextRun = splitRun.SplitText(caret);
            paragraph.Inlines.InsertBefore(nextRun, tagRun);
            paragraph.Inlines.InsertAfter(tagRun, spaceRun);
            _editor.CaretPosition = spaceRun.ContentEnd;
        }
        else
        {
            paragraph.Inlines.Add(tagRun);
            paragraph.Inlines.Add(spaceRun);
            _editor.CaretPosition = spaceRun.ContentEnd;
        }
        UpdatePlaceholderAndCount();
    }

    private void ToggleRichBold()
    {
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        var current = _editor.Selection.GetPropertyValue(TextElement.FontWeightProperty);
        var isBold = current != DependencyProperty.UnsetValue && current is FontWeight fw && fw >= FontWeights.Bold;
        _editor.Selection.ApplyPropertyValue(TextElement.FontWeightProperty, isBold ? FontWeights.Normal : FontWeights.Bold);
        UpdateFormatButtonStates();
    }

    private void ToggleRichUnderline()
    {
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        var current = _editor.Selection.GetPropertyValue(Inline.TextDecorationsProperty);
        var isUnder = HasUnderline(current);
        _editor.Selection.ApplyPropertyValue(Inline.TextDecorationsProperty, isUnder ? null : TextDecorations.Underline);
        UpdateFormatButtonStates();
    }

    private void ToggleRichHighlight()
    {
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        var current = _editor.Selection.GetPropertyValue(TextElement.BackgroundProperty);
        var isHl = RichNoteSerializer.IsHighlightBrush(current);
        if (_editor.Selection.IsEmpty)
        {
            _pendingHighlightTyping = !_pendingHighlightTyping;
            _editor.Selection.ApplyPropertyValue(TextElement.BackgroundProperty, _pendingHighlightTyping ? RichNoteSerializer.CreateHighlightBrush() : Brushes.Transparent);
        }
        else
        {
            _editor.Selection.ApplyPropertyValue(TextElement.BackgroundProperty, isHl ? Brushes.Transparent : RichNoteSerializer.CreateHighlightBrush());
            _pendingHighlightTyping = !isHl;
        }
        UpdateFormatButtonStates();
    }

    private void UpdateFormatButtonStates()
    {
        var isBold = _editor.Selection.GetPropertyValue(TextElement.FontWeightProperty) is FontWeight fw && fw >= FontWeights.Bold;
        var isUnder = HasUnderline(_editor.Selection.GetPropertyValue(Inline.TextDecorationsProperty));
        var isHl = RichNoteSerializer.IsHighlightBrush(_editor.Selection.GetPropertyValue(TextElement.BackgroundProperty)) || (_editor.Selection.IsEmpty && _pendingHighlightTyping);

        SetFormatButtonVisual(_boldBtn, NotesThemeHelpers.BoldGlyph, isBold, 14, 1.8);
        SetFormatButtonVisual(_underlineBtn, NotesThemeHelpers.UnderlineGlyph, isUnder, 14, 1.55);
        SetFormatButtonVisual(_highlightBtn, NotesThemeHelpers.HighlighterGlyph, isHl, 15, 1.45);
    }

    private static void SetFormatButtonVisual(Button btn, string glyph, bool active, double glyphSize, double thickness)
    {
        if (active)
            btn.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
        else
            btn.Background = Brushes.Transparent;
        btn.Content = NotesThemeHelpers.CreateGlyph(glyph, glyphSize, active ? "WarmSelectedText" : "WarmInk", thickness);
    }

    private static bool HasUnderline(object? prop)
    {
        if (prop is not TextDecorationCollection col) return false;
        foreach (var d in col)
            if (d.Location == TextDecorationLocation.Underline) return true;
        return false;
    }

    private void ApplyListCommand(RoutedUICommand command)
    {
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        command.Execute(null, _editor);
    }

    private void InsertTodoParagraph()
    {
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        var currentPara = _editor.CaretPosition.Paragraph;
        if (currentPara != null && RichNoteSerializer.TryGetTodoCheckBox(currentPara, out _))
        {
            // 已经在待办行中再点一次：取消当前行的待办复选框
            if (currentPara.Inlines.FirstInline is InlineUIContainer container)
                currentPara.Inlines.Remove(container);
            currentPara.Tag = null;
            return;
        }

        var todoPara = RichNoteSerializer.CreateTodoParagraph(false);
        if (currentPara != null && string.IsNullOrWhiteSpace(new TextRange(currentPara.ContentStart, currentPara.ContentEnd).Text) &&
            currentPara.Parent is FlowDocument)
        {
            _editor.Document.Blocks.InsertAfter(currentPara, todoPara);
            _editor.Document.Blocks.Remove(currentPara);
        }
        else if (currentPara?.Parent is FlowDocument)
        {
            _editor.Document.Blocks.InsertAfter(currentPara, todoPara);
        }
        else
        {
            _editor.Document.Blocks.Add(todoPara);
        }
        _editor.CaretPosition = todoPara.ContentEnd;
        UpdatePlaceholderAndCount();
    }

    private void InsertCodeBlockParagraph()
    {
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        var currentPara = _editor.CaretPosition.Paragraph;
        var codePara = RichNoteSerializer.CreateCodeParagraph();
        var afterPara = RichNoteSerializer.CreateNormalParagraph();
        if (currentPara?.Parent is FlowDocument)
        {
            _editor.Document.Blocks.InsertAfter(currentPara, codePara);
            _editor.Document.Blocks.InsertAfter(codePara, afterPara);
        }
        else
        {
            _editor.Document.Blocks.Add(codePara);
            _editor.Document.Blocks.Add(afterPara);
        }
        _editor.CaretPosition = codePara.ContentStart;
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
        if (!_suppressDraftSync && !_inlineEdit && _editingCardId == null)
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

        // 待办行内按 Enter：非空行自动续接下一个复选框，空待办行退出待办模式。
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            var para = _editor.CaretPosition.Paragraph;
            if (para != null && RichNoteSerializer.TryGetTodoCheckBox(para, out _))
            {
                e.Handled = true;
                var lineText = new TextRange(para.ContentStart, para.ContentEnd).Text.Trim();
                if (string.IsNullOrEmpty(lineText))
                {
                    if (para.Inlines.FirstInline is InlineUIContainer c) para.Inlines.Remove(c);
                    para.Tag = null;
                }
                else
                {
                    var nextTodo = RichNoteSerializer.CreateTodoParagraph(false);
                    _editor.Document.Blocks.InsertAfter(para, nextTodo);
                    _editor.CaretPosition = nextTodo.ContentEnd;
                }
                UpdatePlaceholderAndCount();
                return;
            }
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
            if (_inlineEdit)
            {
                e.Handled = true;
                _onCancelInline?.Invoke();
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
                Focusable = false,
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
        var hasSpecialBlock = false;
        foreach (var b in _editor.Document.Blocks)
        {
            if (b is Paragraph p && (RichNoteSerializer.TryGetTodoCheckBox(p, out _) || RichNoteSerializer.IsCodeParagraph(p)))
            {
                hasSpecialBlock = true;
                break;
            }
        }
        var raw = new TextRange(_editor.Document.ContentStart, _editor.Document.ContentEnd).Text.Trim();
        _placeholder.Visibility = string.IsNullOrEmpty(raw) && !hasSpecialBlock ? Visibility.Visible : Visibility.Collapsed;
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
        var next = RichNoteSerializer.CreatePlainRun(tailText);
        if (run.Parent is Paragraph paragraph)
            paragraph.Inlines.InsertAfter(run, next);
        return next;
    }
}
