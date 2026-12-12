using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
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
/// - 光标与「随便记点什么...」对齐零重叠；
/// - # 弹窗锚定在光标正下方不遮挡输入，且输入框内手打 #标签 实时着色；
/// - B/U/高亮 支持无选区输入态开关（后续打字含中文 IME 自动生效）；
/// - 待办/无序列表/有序列表/代码块在同行严格互斥，非相邻行不同列表自由共存，待办原地转换且 Enter 自动续接。
/// </summary>
internal sealed class NoteComposerControl : UserControl
{
    private static readonly Regex LiveTagRegex = new(@"https?://[^\s<>()""'）)】]+|(?<![A-Za-z0-9_/#])#([\p{L}\p{N}_/\-]+)", RegexOptions.Compiled);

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
    private bool _applyingInternalFormat;
    private bool _isImeComposing;
    private bool _typingBold;
    private bool _typingUnderline;
    private bool _typingHighlight;
    private bool _userLockedTypingStyle;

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

        // 所见即所得编辑区 + 校准对齐后的「随便记点什么...」占位词
        var editorHost = new Grid();
        var doc = new FlowDocument();
        RichNoteSerializer.ApplyDocumentStyles(doc);
        doc.PagePadding = new Thickness(0, 0, 0, 0);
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
        _editor.SelectionChanged += OnEditorSelectionChanged;
        _editor.PreviewKeyDown += OnEditorPreviewKeyDown;
        _editor.PreviewTextInput += OnEditorPreviewTextInput;
        _editor.PreviewMouseLeftButtonDown += (_, _) => _userLockedTypingStyle = false;
        _editor.GotKeyboardFocus += (_, _) => outer.SetResourceReference(Border.BorderBrushProperty, "WarmAccent");
        _editor.LostKeyboardFocus += (_, _) =>
        {
            outer.SetResourceReference(Border.BorderBrushProperty, (compact || inlineEdit) ? "WarmAccent" : "WarmBorder");
            HighlightTagsInActiveParagraph();
        };
        TextCompositionManager.AddPreviewTextInputStartHandler(_editor, (_, _) => _isImeComposing = true);
        TextCompositionManager.AddPreviewTextInputHandler(_editor, (_, _) => _isImeComposing = false);
        DataObject.AddPastingHandler(_editor, OnEditorPasting);

        // RichTextBox 内置内容宿主左侧有约 6px 内边距，占位词左移对齐后光标干净落在首字之前无重叠。
        _placeholder = new TextBlock
        {
            Text = "随便记点什么...",
            FontSize = compact ? 13 : 13.5,
            IsHitTestVisible = false,
            Opacity = 0.65,
            Margin = new Thickness(8, 2, 0, 0)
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
        _tagButton = NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.TagGlyph, null, "插入 #标签（弹出已有标签列表）", ToggleTagPopupFromToolbar, focusable: false, glyphSize: 13.5);
        tools.Children.Add(_tagButton);
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.ImageGlyph, null, "贴入剪贴板图片 (Ctrl+V)", PasteImageFromClipboard, focusable: false));

        var sep = new Border { Width = 1, Height = 15, Margin = new Thickness(4, 0, 6, 0), Opacity = 0.7 };
        sep.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
        tools.Children.Add(sep);

        _formatButton = NotesThemeHelpers.CreateIconButton(null, "Aa", "文字格式（点击开启后对后续输入生效）", ToggleFormatPopup, focusable: false);
        tools.Children.Add(_formatButton);
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.BulletListGlyph, null, "无序列表", () => ToggleListOnCurrentLine(TextMarkerStyle.Disc), focusable: false));
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.OrderedListGlyph, null, "有序列表", () => ToggleListOnCurrentLine(TextMarkerStyle.Decimal), focusable: false));
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.TodoGlyph, null, "待办清单（当前行原地转换，Enter 自动续接）", ToggleTodoOnCurrentLine, focusable: false));
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.CodeGlyph, null, "代码块（所见即所得）", InsertCodeBlockParagraph, focusable: false));
        footer.Children.Add(tools);

        root.Children.Add(footer);
        outer.Child = root;
        Content = outer;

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
        _applyingInternalFormat = true;
        try
        {
            RichNoteSerializer.LoadMarkdown(_editor.Document, _service.Draft);
            _editor.Document.PagePadding = new Thickness(0);
            UpdatePlaceholderAndCount();
        }
        finally
        {
            _applyingInternalFormat = false;
            _suppressDraftSync = false;
        }
    }

    public void AppendGrabbedText(string text, string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var current = RichNoteSerializer.ToMarkdown(_editor.Document);
        var quoted = text.Contains('\n') ? text : $"> {text}";
        var next = string.IsNullOrWhiteSpace(current) ? quoted : current.TrimEnd() + "\n\n" + quoted;
        _applyingInternalFormat = true;
        try
        {
            RichNoteSerializer.LoadMarkdown(_editor.Document, next);
            _editor.Document.PagePadding = new Thickness(0);
        }
        finally { _applyingInternalFormat = false; }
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
        _applyingInternalFormat = true;
        try
        {
            RichNoteSerializer.LoadMarkdown(_editor.Document, card.Content);
            _editor.Document.PagePadding = new Thickness(0);
            UpdatePlaceholderAndCount();
        }
        finally
        {
            _applyingInternalFormat = false;
            _suppressDraftSync = false;
        }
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
        _typingBold = _typingUnderline = _typingHighlight = _userLockedTypingStyle = false;
        UpdateFormatButtonStates();
        RebuildAttachmentStrip();
        _suppressDraftSync = true;
        _applyingInternalFormat = true;
        try
        {
            RichNoteSerializer.LoadMarkdown(_editor.Document, "");
            _editor.Document.PagePadding = new Thickness(0);
            UpdatePlaceholderAndCount();
        }
        finally
        {
            _applyingInternalFormat = false;
            _suppressDraftSync = false;
        }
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
            Placement = PlacementMode.Bottom,
            VerticalOffset = 4,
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
            Width = 180,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 5, 4, 5),
            Child = scroll,
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.16, Color = Colors.Black }
        };
        border.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        border.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        // 锚定到编辑器光标正下方，向下弹出不遮挡当前输入内容。
        return new Popup
        {
            PlacementTarget = _editor,
            Placement = PlacementMode.Relative,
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

    private void ToggleTagPopupFromToolbar()
    {
        _formatPopup.IsOpen = false;
        if (_tagPopup.IsOpen) { _tagPopup.IsOpen = false; return; }
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        OpenTagPopupAtCaret(fromTypedHash: false);
    }

    private void OpenTagPopupAtCaret(bool fromTypedHash)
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

        // 计算光标矩形，把弹窗精准摆在 # 所在位置的正下方。
        var caretRect = _editor.CaretPosition.GetCharacterRect(LogicalDirection.Forward);
        if (!caretRect.IsEmpty && !double.IsInfinity(caretRect.Left) && !double.IsInfinity(caretRect.Bottom))
        {
            _tagPopup.HorizontalOffset = Math.Max(0, caretRect.Left - 4);
            _tagPopup.VerticalOffset = Math.Max(22, caretRect.Bottom + 4);
        }
        else
        {
            _tagPopup.HorizontalOffset = 6;
            _tagPopup.VerticalOffset = 26;
        }
        _tagPopup.IsOpen = true;
    }

    private void InsertStyledTag(string tagName, bool replacePrecedingHash)
    {
        _tagPopup.IsOpen = false;
        _editor.Focus();
        _applyingInternalFormat = true;
        try
        {
            if (replacePrecedingHash)
            {
                var before = _editor.CaretPosition.GetPositionAtOffset(-1, LogicalDirection.Backward);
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
        }
        finally { _applyingInternalFormat = false; }
        UpdatePlaceholderAndCount();
        SyncDraftIfNeeded();
    }

    // ==================== 字体格式输入态开关（无选区后续打字生效，有选区即时生效） ====================

    private void ToggleRichBold()
    {
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        _typingBold = !_typingBold;
        _userLockedTypingStyle = true;
        if (!_editor.Selection.IsEmpty)
        {
            _applyingInternalFormat = true;
            try { _editor.Selection.ApplyPropertyValue(TextElement.FontWeightProperty, _typingBold ? FontWeights.Bold : FontWeights.Normal); }
            finally { _applyingInternalFormat = false; }
            SyncDraftIfNeeded();
        }
        UpdateFormatButtonStates();
    }

    private void ToggleRichUnderline()
    {
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        _typingUnderline = !_typingUnderline;
        _userLockedTypingStyle = true;
        if (!_editor.Selection.IsEmpty)
        {
            _applyingInternalFormat = true;
            try { _editor.Selection.ApplyPropertyValue(Inline.TextDecorationsProperty, _typingUnderline ? TextDecorations.Underline : null); }
            finally { _applyingInternalFormat = false; }
            SyncDraftIfNeeded();
        }
        UpdateFormatButtonStates();
    }

    private void ToggleRichHighlight()
    {
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        _typingHighlight = !_typingHighlight;
        _userLockedTypingStyle = true;
        if (!_editor.Selection.IsEmpty)
        {
            _applyingInternalFormat = true;
            try { _editor.Selection.ApplyPropertyValue(TextElement.BackgroundProperty, _typingHighlight ? RichNoteSerializer.CreateHighlightBrush() : Brushes.Transparent); }
            finally { _applyingInternalFormat = false; }
            SyncDraftIfNeeded();
        }
        UpdateFormatButtonStates();
    }

    private void OnEditorSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_applyingInternalFormat) return;
        if (!_editor.Selection.IsEmpty || !_userLockedTypingStyle)
        {
            _typingBold = _editor.Selection.GetPropertyValue(TextElement.FontWeightProperty) is FontWeight fw && fw >= FontWeights.Bold;
            _typingUnderline = HasUnderline(_editor.Selection.GetPropertyValue(Inline.TextDecorationsProperty));
            _typingHighlight = RichNoteSerializer.IsHighlightBrush(_editor.Selection.GetPropertyValue(TextElement.BackgroundProperty));
        }
        UpdateFormatButtonStates();
    }

    private void UpdateFormatButtonStates()
    {
        SetFormatButtonVisual(_boldBtn, NotesThemeHelpers.BoldGlyph, _typingBold, 14, 1.8);
        SetFormatButtonVisual(_underlineBtn, NotesThemeHelpers.UnderlineGlyph, _typingUnderline, 14, 1.55);
        SetFormatButtonVisual(_highlightBtn, NotesThemeHelpers.HighlighterGlyph, _typingHighlight, 15, 1.45);

        var anyActive = _typingBold || _typingUnderline || _typingHighlight;
        if (anyActive)
        {
            _formatButton.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
            _formatButton.SetResourceReference(Control.ForegroundProperty, "WarmSelectedText");
        }
        else
        {
            _formatButton.Background = Brushes.Transparent;
            _formatButton.SetResourceReference(Control.ForegroundProperty, "WarmMuted");
        }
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

    // ==================== 列表与待办：同行严格互斥、原地转换、非相邻共存 ====================

    /// <summary>
    /// 把位于 ListItem 内的段落干净拆出列表，保留上下其他列表项不变。
    /// </summary>
    private Paragraph ExtractParagraphFromList(Paragraph para)
    {
        if (para.Parent is not ListItem item || item.Parent is not List list)
            return para;

        var items = new List<ListItem>(list.ListItems);
        var idx = items.IndexOf(item);
        var markerStyle = list.MarkerStyle;

        var beforeList = new List { MarkerStyle = markerStyle };
        var afterList = new List { MarkerStyle = markerStyle };
        for (var i = 0; i < items.Count; i++)
        {
            list.ListItems.Remove(items[i]);
            if (i < idx) beforeList.ListItems.Add(items[i]);
            else if (i > idx) afterList.ListItems.Add(items[i]);
        }

        item.Blocks.Remove(para);
        if (beforeList.ListItems.Count > 0)
            _editor.Document.Blocks.InsertBefore(list, beforeList);
        _editor.Document.Blocks.InsertBefore(list, para);
        if (afterList.ListItems.Count > 0)
            _editor.Document.Blocks.InsertBefore(list, afterList);
        _editor.Document.Blocks.Remove(list);
        return para;
    }

    private static void StripTodoFromParagraph(Paragraph para)
    {
        if (RichNoteSerializer.TryGetTodoCheckBox(para, out _) && para.Inlines.FirstInline is InlineUIContainer container)
            para.Inlines.Remove(container);
        if (Equals(para.Tag, RichNoteSerializer.TodoParagraphTag))
            para.Tag = null;
    }

    private static void StripCodeStyleFromParagraph(Paragraph para)
    {
        if (!RichNoteSerializer.IsCodeParagraph(para)) return;
        para.Tag = null;
        para.ClearValue(TextElement.FontFamilyProperty);
        para.ClearValue(TextElement.FontSizeProperty);
        para.ClearValue(Block.PaddingProperty);
        para.ClearValue(Block.BorderThicknessProperty);
        para.ClearValue(TextElement.BackgroundProperty);
        para.ClearValue(Block.BorderBrushProperty);
        para.Margin = new Thickness(0, 0, 0, 3);
    }

    /// <summary>
    /// 在当前行原地切换待办复选框（绝不另起新行，且先自动退出列表以避免 1. ☐ 重叠）。
    /// </summary>
    private void ToggleTodoOnCurrentLine()
    {
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        var para = _editor.CaretPosition.Paragraph;
        if (para == null)
        {
            para = RichNoteSerializer.CreateNormalParagraph();
            _editor.Document.Blocks.Add(para);
        }

        _applyingInternalFormat = true;
        try
        {
            if (RichNoteSerializer.TryGetTodoCheckBox(para, out _))
            {
                StripTodoFromParagraph(para);
                _editor.CaretPosition = para.ContentEnd;
            }
            else
            {
                // 同行互斥：若当前行在无序/有序列表中，先将其拆出列表再转为待办。
                para = ExtractParagraphFromList(para);
                StripCodeStyleFromParagraph(para);

                var check = new CheckBox
                {
                    Tag = RichNoteSerializer.TodoCheckTag,
                    IsChecked = false,
                    Focusable = false,
                    Cursor = Cursors.Hand,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, -2)
                };
                var container = new InlineUIContainer(check) { BaselineAlignment = BaselineAlignment.Center };
                para.Tag = RichNoteSerializer.TodoParagraphTag;
                para.Margin = new Thickness(0, 2, 0, 3);

                if (para.Inlines.FirstInline != null)
                    para.Inlines.InsertBefore(para.Inlines.FirstInline, container);
                else
                {
                    para.Inlines.Add(container);
                    para.Inlines.Add(RichNoteSerializer.CreatePlainRun(""));
                }
                _editor.CaretPosition = para.ContentEnd;
            }
        }
        finally { _applyingInternalFormat = false; }

        UpdatePlaceholderAndCount();
        SyncDraftIfNeeded();
    }

    /// <summary>
    /// 在当前行切换无序/有序列表：先清除同行待办（彻底杜绝重叠），非相邻行不同列表自由共存。
    /// </summary>
    private void ToggleListOnCurrentLine(TextMarkerStyle targetMarker)
    {
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        var para = _editor.CaretPosition.Paragraph;
        if (para == null)
        {
            para = RichNoteSerializer.CreateNormalParagraph();
            _editor.Document.Blocks.Add(para);
        }

        _applyingInternalFormat = true;
        try
        {
            StripTodoFromParagraph(para);
            StripCodeStyleFromParagraph(para);

            if (para.Parent is ListItem currentItem && currentItem.Parent is List currentList)
            {
                if (currentList.MarkerStyle == targetMarker)
                {
                    // 同类型列表再次点击：退出列表恢复普通段落。
                    para = ExtractParagraphFromList(para);
                    _editor.CaretPosition = para.ContentEnd;
                }
                else
                {
                    // 切换为另一种列表样式：将本行拆出后创建独立目标列表。
                    para = ExtractParagraphFromList(para);
                    WrapParagraphInList(para, targetMarker);
                    _editor.CaretPosition = para.ContentEnd;
                }
            }
            else
            {
                WrapParagraphInList(para, targetMarker);
                _editor.CaretPosition = para.ContentEnd;
            }
        }
        finally { _applyingInternalFormat = false; }

        UpdatePlaceholderAndCount();
        SyncDraftIfNeeded();
    }

    private void WrapParagraphInList(Paragraph para, TextMarkerStyle marker)
    {
        var prevBlock = para.PreviousBlock;
        var nextBlock = para.NextBlock;
        _editor.Document.Blocks.Remove(para);
        var newItem = new ListItem(para);

        // 仅当紧邻上方块是同类型列表时并入，确保非相邻行或不同样式列表彼此完全独立共存。
        if (prevBlock is List prevList && prevList.MarkerStyle == marker)
        {
            prevList.ListItems.Add(newItem);
            if (nextBlock is List nextList && nextList.MarkerStyle == marker)
            {
                foreach (var item in new List<ListItem>(nextList.ListItems))
                {
                    nextList.ListItems.Remove(item);
                    prevList.ListItems.Add(item);
                }
                _editor.Document.Blocks.Remove(nextList);
            }
        }
        else if (nextBlock is List nextList && nextList.MarkerStyle == marker)
        {
            nextList.ListItems.InsertBefore(nextList.ListItems.FirstListItem, newItem);
        }
        else
        {
            var newList = new List { MarkerStyle = marker };
            newList.ListItems.Add(newItem);
            if (prevBlock != null)
                _editor.Document.Blocks.InsertAfter(prevBlock, newList);
            else if (nextBlock != null)
                _editor.Document.Blocks.InsertBefore(nextBlock, newList);
            else
                _editor.Document.Blocks.Add(newList);
        }
    }

    private void InsertCodeBlockParagraph()
    {
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        var currentPara = _editor.CaretPosition.Paragraph;
        _applyingInternalFormat = true;
        try
        {
            if (currentPara != null)
                currentPara = ExtractParagraphFromList(currentPara);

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
        }
        finally { _applyingInternalFormat = false; }
        UpdatePlaceholderAndCount();
        SyncDraftIfNeeded();
    }

    // ==================== 实时输入事件：格式应用、#标签着色与待办回车续接 ====================

    private void OnEditorPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (e.Text == "#")
            Dispatcher.BeginInvoke(() => OpenTagPopupAtCaret(fromTypedHash: true));
    }

    private void OnEditorTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_applyingInternalFormat) return;

        // 1. 将当前开启的输入态字体样式（B/U/高亮）实时套用到新输入的文字（兼容中文 IME 提交）。
        if (!_isImeComposing && (_typingBold || _typingUnderline || _typingHighlight))
        {
            var hasAdded = false;
            foreach (var change in e.Changes)
                if (change.AddedLength > 0) { hasAdded = true; break; }

            if (hasAdded)
            {
                _applyingInternalFormat = true;
                try
                {
                    foreach (var change in e.Changes)
                    {
                        if (change.AddedLength <= 0) continue;
                        var start = _editor.Document.ContentStart.GetPositionAtOffset(change.Offset, LogicalDirection.Forward);
                        var end = _editor.Document.ContentStart.GetPositionAtOffset(change.Offset + change.AddedLength, LogicalDirection.Backward);
                        if (start == null || end == null || start.CompareTo(end) >= 0) continue;
                        var range = new TextRange(start, end);
                        if (string.IsNullOrEmpty(range.Text)) continue;
                        if (_typingBold) range.ApplyPropertyValue(TextElement.FontWeightProperty, FontWeights.Bold);
                        if (_typingUnderline) range.ApplyPropertyValue(Inline.TextDecorationsProperty, TextDecorations.Underline);
                        if (_typingHighlight) range.ApplyPropertyValue(TextElement.BackgroundProperty, RichNoteSerializer.CreateHighlightBrush());
                    }
                }
                finally { _applyingInternalFormat = false; }
            }
        }

        // 2. 输入框内手打 #标签 时实时着色（非 IME 组词期间）。
        if (!_isImeComposing)
            HighlightTagsInActiveParagraph();

        UpdatePlaceholderAndCount();
        SyncDraftIfNeeded();
    }

    private void HighlightTagsInActiveParagraph()
    {
        if (_applyingInternalFormat || _isImeComposing) return;
        var para = _editor.CaretPosition.Paragraph;
        if (para == null || RichNoteSerializer.IsCodeParagraph(para)) return;

        var paraText = new TextRange(para.ContentStart, para.ContentEnd).Text;
        if (!paraText.Contains('#')) return;

        _applyingInternalFormat = true;
        try
        {
            var inkBrush = (Brush)Application.Current.FindResource("WarmInk");
            var accentBrush = (Brush)Application.Current.FindResource("WarmAccent");
            var runs = new List<Run>();
            CollectRuns(para.Inlines, runs);

            foreach (var run in runs)
            {
                var text = run.Text;
                if (string.IsNullOrEmpty(text)) continue;

                var matches = LiveTagRegex.Matches(text);
                var hasAnyTag = false;
                foreach (Match m in matches)
                    if (m.Groups[1].Success) { hasAnyTag = true; break; }

                if (!hasAnyTag)
                {
                    if (Equals(run.Tag, RichNoteSerializer.TagRunTag))
                    {
                        run.Tag = null;
                        run.Foreground = inkBrush;
                    }
                    continue;
                }

                // 整段 Run 恰好就是一个标签：直接着强调色，无需拆节点，零光标抖动。
                if (matches.Count == 1 && matches[0].Groups[1].Success && matches[0].Index == 0 && matches[0].Length == text.Length)
                {
                    run.Tag = RichNoteSerializer.TagRunTag;
                    run.Foreground = accentBrush;
                    continue;
                }

                // 混合文本：利用 TextRange 对匹配的 #标签子区间精确着色，其余重置为正常文字色。
                var fullRange = new TextRange(run.ContentStart, run.ContentEnd);
                fullRange.ApplyPropertyValue(TextElement.ForegroundProperty, inkBrush);
                foreach (Match m in matches)
                {
                    if (!m.Groups[1].Success) continue;
                    var tagStart = run.ContentStart.GetPositionAtOffset(m.Index, LogicalDirection.Forward);
                    var tagEnd = run.ContentStart.GetPositionAtOffset(m.Index + m.Length, LogicalDirection.Backward);
                    if (tagStart != null && tagEnd != null && tagStart.CompareTo(tagEnd) < 0)
                    {
                        var tagRange = new TextRange(tagStart, tagEnd);
                        tagRange.ApplyPropertyValue(TextElement.ForegroundProperty, accentBrush);
                    }
                }
            }
        }
        finally { _applyingInternalFormat = false; }
    }

    private static void CollectRuns(InlineCollection inlines, List<Run> output)
    {
        foreach (var inline in inlines)
        {
            if (inline is Run r) output.Add(r);
            else if (inline is Span s) CollectRuns(s.Inlines, output);
        }
    }

    private void OnEditorPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            Submit();
            return;
        }

        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
            _userLockedTypingStyle = false;

        // 待办行内按 Enter：非空行在光标处拆分并自动续接下一项待办；空待办行按 Enter 退出待办模式。
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            var para = _editor.CaretPosition.Paragraph;
            if (para != null && RichNoteSerializer.TryGetTodoCheckBox(para, out _))
            {
                e.Handled = true;
                _applyingInternalFormat = true;
                try
                {
                    para = ExtractParagraphFromList(para);
                    var container = (InlineUIContainer)para.Inlines.FirstInline;
                    var afterCheckStart = container.ContentEnd;
                    var allText = new TextRange(afterCheckStart, para.ContentEnd).Text.Trim();

                    if (string.IsNullOrEmpty(allText))
                    {
                        StripTodoFromParagraph(para);
                        _editor.CaretPosition = para.ContentStart;
                    }
                    else
                    {
                        var caret = _editor.CaretPosition;
                        var trailingText = caret.CompareTo(afterCheckStart) >= 0
                            ? new TextRange(caret, para.ContentEnd).Text
                            : "";
                        if (!string.IsNullOrEmpty(trailingText))
                            new TextRange(caret, para.ContentEnd).Text = "";

                        var nextTodo = RichNoteSerializer.CreateTodoParagraph(false, trailingText);
                        _editor.Document.Blocks.InsertAfter(para, nextTodo);
                        var nextStart = ((InlineUIContainer)nextTodo.Inlines.FirstInline).ContentEnd;
                        _editor.CaretPosition = string.IsNullOrEmpty(trailingText) ? nextTodo.ContentEnd : nextStart;
                    }
                }
                finally { _applyingInternalFormat = false; }
                UpdatePlaceholderAndCount();
                SyncDraftIfNeeded();
                return;
            }
        }

        // 在待办复选框紧右侧按 Backspace：退出待办恢复为普通段落。
        if (e.Key == Key.Back && _editor.Selection.IsEmpty)
        {
            var para = _editor.CaretPosition.Paragraph;
            if (para != null && RichNoteSerializer.TryGetTodoCheckBox(para, out _) &&
                para.Inlines.FirstInline is InlineUIContainer container)
            {
                var beforeCaret = new TextRange(container.ContentEnd, _editor.CaretPosition).Text;
                if (beforeCaret.Length == 0)
                {
                    e.Handled = true;
                    _applyingInternalFormat = true;
                    try
                    {
                        StripTodoFromParagraph(para);
                        _editor.CaretPosition = para.ContentStart;
                    }
                    finally { _applyingInternalFormat = false; }
                    UpdatePlaceholderAndCount();
                    SyncDraftIfNeeded();
                    return;
                }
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

    private void SyncDraftIfNeeded()
    {
        if (!_suppressDraftSync && !_inlineEdit && _editingCardId == null)
            _service.UpdateDraft(RichNoteSerializer.ToMarkdown(_editor.Document));
    }

    private void UpdatePlaceholderAndCount()
    {
        var hasSpecialBlock = false;
        foreach (var b in _editor.Document.Blocks)
        {
            if (b is List || (b is Paragraph p && (RichNoteSerializer.TryGetTodoCheckBox(p, out _) || RichNoteSerializer.IsCodeParagraph(p))))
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
