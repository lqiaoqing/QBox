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
/// Flomo 风格所见即所得卡片输入器（顶部新建模式 & 卡片原位编辑模式）：
/// - 单一事实来源的输入态字体开关（开启即对后续所有输入生效，关闭即刻恢复正常字体，绝不串味）；
/// - 完整支持 Ctrl+B / Ctrl+U、# 光标下方弹窗与实时着色、待办/列表同行互斥与自动续接、代码块空行退出；
/// - 贴图缩略图零白角缺口，悬停展示暗色圆形删除徽章，点击直接以 QBox 贴图浮窗展示原图。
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
    // 用户点击 B/U/高亮 或连续打字期间锁定输入态，仅当用鼠标/方向键移到其他已有文字处时才反向同步。
    private bool _typingStyleLocked;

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

        var editorHost = new Grid();
        var doc = new FlowDocument();
        RichNoteSerializer.ApplyDocumentStyles(doc);
        doc.PagePadding = new Thickness(0);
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
        _editor.PreviewMouseLeftButtonDown += (_, _) => _typingStyleLocked = false;
        _editor.GotKeyboardFocus += (_, _) => outer.SetResourceReference(Border.BorderBrushProperty, "WarmAccent");
        _editor.LostKeyboardFocus += (_, _) =>
        {
            outer.SetResourceReference(Border.BorderBrushProperty, (compact || inlineEdit) ? "WarmAccent" : "WarmBorder");
            HighlightTagsInActiveParagraph();
        };
        TextCompositionManager.AddPreviewTextInputStartHandler(_editor, (_, _) => _isImeComposing = true);
        TextCompositionManager.AddPreviewTextInputHandler(_editor, (_, _) => _isImeComposing = false);
        DataObject.AddPastingHandler(_editor, OnEditorPasting);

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

        _attachmentStrip = new WrapPanel { Margin = new Thickness(0, 7, 0, 2), Visibility = Visibility.Collapsed };
        root.Children.Add(_attachmentStrip);

        var divider = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 7), Opacity = 0.7 };
        divider.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
        root.Children.Add(divider);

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

        _formatButton = NotesThemeHelpers.CreateIconButton(null, "Aa", "文字格式（选中后对后续输入生效，再次点击取消）", ToggleFormatPopup, focusable: false);
        tools.Children.Add(_formatButton);
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.BulletListGlyph, null, "无序列表", () => ToggleListOnCurrentLine(TextMarkerStyle.Disc), focusable: false));
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.OrderedListGlyph, null, "有序列表", () => ToggleListOnCurrentLine(TextMarkerStyle.Decimal), focusable: false));
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.TodoGlyph, null, "待办清单（当前行原地转换，Enter 自动续接）", ToggleTodoOnCurrentLine, focusable: false));
        tools.Children.Add(NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.CodeGlyph, null, "代码块（空行按 Enter 退出）", InsertCodeBlockParagraph, focusable: false));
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
        else if (!inlineEdit)
            _service.DraftChanged += OnExternalDraftChanged;
    }

    public event Action<string>? SubmittedNotice;

    public bool IsEditing => _editingCardId != null;

    public void Detach()
    {
        if (!_inlineEdit)
            _service.DraftChanged -= OnExternalDraftChanged;
    }

    public void FocusInput()
    {
        _editor.Focus();
        _editor.CaretPosition = _editor.Document.ContentEnd;
    }

    public void LoadDraft()
    {
        if (_inlineEdit || _editingCardId != null) return;
        var draft = _service.CurrentDraft;
        _suppressDraftSync = true;
        _applyingInternalFormat = true;
        try
        {
            _pendingAttachments.Clear();
            _pendingAttachments.AddRange(draft.Attachments);
            RichNoteSerializer.LoadMarkdown(_editor.Document, draft.Text);
            _editor.Document.PagePadding = new Thickness(0);
            RebuildAttachmentStrip();
            UpdatePlaceholderAndCount();
        }
        finally
        {
            _applyingInternalFormat = false;
            _suppressDraftSync = false;
        }
    }

    private void OnExternalDraftChanged(object? source)
    {
        if (ReferenceEquals(source, this) || _inlineEdit || _editingCardId != null) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnExternalDraftChanged(source)); return; }
        LoadDraft();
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
        SyncDraftIfNeeded();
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
        _typingBold = _typingUnderline = _typingHighlight = _typingStyleLocked = false;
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
        _service.UpdateDraft("", [], this, immediate: true);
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

        var popup = new Popup
        {
            PlacementTarget = _formatButton,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 4,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = border
        };
        NotesThemeHelpers.TrackPopup(popup);
        return popup;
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

        var popup = new Popup
        {
            PlacementTarget = _editor,
            Placement = PlacementMode.Relative,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = border
        };
        NotesThemeHelpers.TrackPopup(popup);
        return popup;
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

    // ==================== 单一事实来源的字体输入态状态机 ====================

    private void ToggleRichBold()
    {
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        _typingBold = !_typingBold;
        _typingStyleLocked = true;
        if (!_editor.Selection.IsEmpty)
        {
            ApplyTypingStylesToRange(_editor.Selection, onlyBold: true);
            SyncDraftIfNeeded();
        }
        UpdateFormatButtonStates();
    }

    private void ToggleRichUnderline()
    {
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        _typingUnderline = !_typingUnderline;
        _typingStyleLocked = true;
        if (!_editor.Selection.IsEmpty)
        {
            ApplyTypingStylesToRange(_editor.Selection, onlyUnderline: true);
            SyncDraftIfNeeded();
        }
        UpdateFormatButtonStates();
    }

    private void ToggleRichHighlight()
    {
        if (!_editor.IsKeyboardFocusWithin) _editor.Focus();
        _typingHighlight = !_typingHighlight;
        _typingStyleLocked = true;
        if (!_editor.Selection.IsEmpty)
        {
            ApplyTypingStylesToRange(_editor.Selection, onlyHighlight: true);
            SyncDraftIfNeeded();
        }
        UpdateFormatButtonStates();
    }

    private void ApplyTypingStylesToRange(TextRange range, bool onlyBold = false, bool onlyUnderline = false, bool onlyHighlight = false)
    {
        _applyingInternalFormat = true;
        try
        {
            var applyAll = !onlyBold && !onlyUnderline && !onlyHighlight;
            if (applyAll || onlyBold)
                range.ApplyPropertyValue(TextElement.FontWeightProperty, _typingBold ? FontWeights.Bold : FontWeights.Normal);
            if (applyAll || onlyUnderline)
                range.ApplyPropertyValue(Inline.TextDecorationsProperty, _typingUnderline ? TextDecorations.Underline : null);
            if (applyAll || onlyHighlight)
                range.ApplyPropertyValue(TextElement.BackgroundProperty, _typingHighlight ? RichNoteSerializer.HighlightBrush : Brushes.Transparent);
        }
        finally { _applyingInternalFormat = false; }
    }

    private void OnEditorSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_applyingInternalFormat) return;
        // 仅在用户主动框选文字，或鼠标/方向键移动到别处时才从文档同步状态；
        // 用户点完 B/U/高亮 开关继续连续打字期间绝不反向覆盖用户的开关。
        if (!_editor.Selection.IsEmpty || !_typingStyleLocked)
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

    // ==================== 列表、待办与代码块 ====================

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
        foreach (var inline in para.Inlines)
            if (inline is Run r) r.ClearValue(TextElement.FontFamilyProperty);
    }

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
                    para = ExtractParagraphFromList(para);
                    _editor.CaretPosition = para.ContentEnd;
                }
                else
                {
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

    // ==================== 输入事件：强制同步三项输入态样式、#标签着色与回车规则 ====================

    private void OnEditorPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (e.Text == "#")
            Dispatcher.BeginInvoke(() => OpenTagPopupAtCaret(fromTypedHash: true));
    }

    private void OnEditorTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_applyingInternalFormat) return;

        // 1. 对每一次新输入的文字（无论开关是开还是关！）显式写入 B/U/高亮 三项状态，
        //    彻底杜绝取消开关后仍继承前一个 Run 的旧样式。
        if (!_isImeComposing)
        {
            var activePara = _editor.CaretPosition.Paragraph;
            var inCode = activePara != null && RichNoteSerializer.IsCodeParagraph(activePara);
            if (!inCode)
            {
                foreach (var change in e.Changes)
                {
                    if (change.AddedLength <= 0) continue;
                    var start = _editor.Document.ContentStart.GetPositionAtOffset(change.Offset, LogicalDirection.Forward);
                    var end = _editor.Document.ContentStart.GetPositionAtOffset(change.Offset + change.AddedLength, LogicalDirection.Backward);
                    if (start == null || end == null || start.CompareTo(end) >= 0) continue;
                    var range = new TextRange(start, end);
                    if (string.IsNullOrEmpty(range.Text)) continue;
                    // 若处于锁定的输入态（或任何样式开关开启），强制覆盖全部三项属性确保所见即所选。
                    if (_typingStyleLocked || _typingBold || _typingUnderline || _typingHighlight)
                        ApplyTypingStylesToRange(range);
                }
            }

            // 2. 输入框内手打 #标签 时实时着色。
            HighlightTagsInActiveParagraph();
        }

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

                if (matches.Count == 1 && matches[0].Groups[1].Success && matches[0].Index == 0 && matches[0].Length == text.Length)
                {
                    run.Tag = RichNoteSerializer.TagRunTag;
                    run.Foreground = accentBrush;
                    continue;
                }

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
        // 统一接管 Ctrl+B / Ctrl+U 走输入态状态机，避免绕开开关状态。
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Submit();
                return;
            }
            if (e.Key == Key.B)
            {
                e.Handled = true;
                ToggleRichBold();
                return;
            }
            if (e.Key == Key.U)
            {
                e.Handled = true;
                ToggleRichUnderline();
                return;
            }
        }

        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
            _typingStyleLocked = false;

        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            var para = _editor.CaretPosition.Paragraph;

            // 代码块回车：非空行继续代码行；空代码行按回车自动退出代码块恢复普通段落。
            if (para != null && RichNoteSerializer.IsCodeParagraph(para))
            {
                e.Handled = true;
                _applyingInternalFormat = true;
                try
                {
                    var lineText = new TextRange(para.ContentStart, para.ContentEnd).Text.Trim();
                    if (string.IsNullOrEmpty(lineText))
                    {
                        StripCodeStyleFromParagraph(para);
                        _editor.CaretPosition = para.ContentStart;
                    }
                    else
                    {
                        var caret = _editor.CaretPosition;
                        var tail = new TextRange(caret, para.ContentEnd).Text;
                        if (!string.IsNullOrEmpty(tail)) new TextRange(caret, para.ContentEnd).Text = "";
                        var nextCode = RichNoteSerializer.CreateCodeParagraph(tail);
                        _editor.Document.Blocks.InsertAfter(para, nextCode);
                        _editor.CaretPosition = nextCode.ContentStart;
                    }
                }
                finally { _applyingInternalFormat = false; }
                UpdatePlaceholderAndCount();
                SyncDraftIfNeeded();
                return;
            }

            // 待办回车：非空行拆分并自动续接下一项待办；空待办行退出待办模式。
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

        if (e.Key == Key.Back && _editor.Selection.IsEmpty)
        {
            var para = _editor.CaretPosition.Paragraph;
            if (para != null && RichNoteSerializer.IsCodeParagraph(para) &&
                string.IsNullOrEmpty(new TextRange(para.ContentStart, para.ContentEnd).Text))
            {
                e.Handled = true;
                _applyingInternalFormat = true;
                try { StripCodeStyleFromParagraph(para); }
                finally { _applyingInternalFormat = false; }
                UpdatePlaceholderAndCount();
                SyncDraftIfNeeded();
                return;
            }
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
        SyncDraftIfNeeded();
        SubmittedNotice?.Invoke("已贴入截图附件（点击缩略图可贴图预览）");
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
        SyncDraftIfNeeded();
        SubmittedNotice?.Invoke("已添加图片附件（点击缩略图可贴图预览）");
    }

    /// <summary>
    /// 渲染待发送图片缩略图：默认 100% 完整展示零白角缺口，点击弹出 QBox 贴图浮窗，悬停右上角显示半透明深色圆形删除键。
    /// </summary>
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
            var currentPath = path;
            var host = new Grid { Width = 92, Height = 62, Margin = new Thickness(0, 0, 7, 5), Cursor = Cursors.Hand };

            var border = new Border
            {
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                ToolTip = "点击以贴图浮窗查看原图"
            };
            border.SetResourceReference(Border.BackgroundProperty, "WarmResult");
            border.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

            var thumb = _service.LoadThumbnail(currentPath, 200);
            if (thumb != null)
                border.Child = new Image { Source = thumb, Stretch = Stretch.UniformToFill };
            border.MouseLeftButtonUp += (_, _) => _service.PreviewAttachmentAsPin(currentPath);
            host.Children.Add(border);

            // 悬停才出现的半透明深色圆形删除键，不遮挡缩略图原貌。
            var remove = new Button
            {
                Content = new TextBlock
                {
                    Text = "×",
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, -1, 0, 0)
                },
                Width = 18,
                Height = 18,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 3, 3, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x22, 0x1E, 0x1B)),
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Focusable = false,
                ToolTip = "移除此图片附件",
                Visibility = Visibility.Hidden,
                Template = NotesThemeHelpers.CreateFlatButtonTemplate(9)
            };
            remove.Click += (_, e) =>
            {
                e.Handled = true;
                _pendingAttachments.Remove(currentPath);
                RebuildAttachmentStrip();
                SyncDraftIfNeeded();
            };
            host.Children.Add(remove);

            host.MouseEnter += (_, _) => remove.Visibility = Visibility.Visible;
            host.MouseLeave += (_, _) => remove.Visibility = Visibility.Hidden;

            _attachmentStrip.Children.Add(host);
        }
    }

    private void SyncDraftIfNeeded()
    {
        if (!_suppressDraftSync && !_inlineEdit && _editingCardId == null)
            _service.UpdateDraft(RichNoteSerializer.ToMarkdown(_editor.Document), _pendingAttachments, this);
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
