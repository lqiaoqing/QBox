using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// WebView2 双视图速记输入器（顶部新建模式 & 卡片原位编辑模式）：
/// - 支持「所见即所得排版视图」与「Obsidian 源码高亮视图」两种视图直接编辑，Ctrl+/ 或点击图标一键无损互切；
/// - 完整支持标题、加粗、斜体、下划线、删除线、荧光高亮、无序/有序列表、待办、引用、代码块与 #标签 联想；
/// - 保持 WarmTheme 暖纸外观、图片附件缩略图条（点击原图贴图）与 400ms 防抖草稿跨窗口同步。
/// </summary>
internal sealed class NoteComposerControl : UserControl
{
    private readonly NotesService _service;
    private readonly bool _compact;
    private readonly bool _inlineEdit;
    private readonly Action? _onCancelInline;
    private readonly Action? _onSavedInline;
    private readonly NoteWebEditorHost _editor;
    private readonly WrapPanel _attachmentStrip;
    private readonly TextBlock _wordCountText;
    private readonly Button _submitButton;
    private readonly Button _headingBtn;
    private readonly Button _boldBtn;
    private readonly Button _italicBtn;
    private readonly Button _underlineBtn;
    private readonly Button _strikeBtn;
    private readonly Button _highlightBtn;
    private readonly Button _modeToggleBtn;
    private readonly List<string> _pendingAttachments = [];
    private string? _editingCardId;
    private string? _pendingSourceTitle;
    private bool _suppressDraftSync;
    private bool _detached;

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

        _editor = new NoteWebEditorHost(service.StorageDirectory, compact);
        _editor.MarkdownChanged += OnEditorMarkdownChanged;
        _editor.ActiveFormatChanged += UpdateFormatButtonStates;
        _editor.ModeChanged += _ => UpdateModeToggleVisual();
        _editor.EditorFocusChanged += focused =>
            outer.SetResourceReference(Border.BorderBrushProperty, (focused || compact || inlineEdit) ? "WarmAccent" : "WarmBorder");
        _editor.SubmitRequested += () => Submit();
        _editor.EscapeRequested += OnEditorEscapeRequested;
        _editor.PasteImageRequested += PasteImageFromClipboard;
        root.Children.Add(_editor);

        _attachmentStrip = new WrapPanel { Margin = new Thickness(0, 7, 0, 2), Visibility = Visibility.Collapsed };
        root.Children.Add(_attachmentStrip);

        var divider = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 7), Opacity = 0.7 };
        divider.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
        root.Children.Add(divider);

        var footer = new DockPanel { LastChildFill = true };

        var rightZone = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var toolBtnSize = compact ? 24.0 : 27.0;
        var toolGlyphSize = compact ? 12.5 : 13.5;

        _modeToggleBtn = NotesThemeHelpers.CreateIconButton(
            NotesThemeHelpers.SourceModeGlyph,
            null,
            "切换排版视图 / Obsidian 源码视图 (Ctrl+/)",
            () => _editor.ToggleMode(),
            size: toolBtnSize,
            focusable: false,
            glyphSize: compact ? 13.5 : 14.5,
            glyphThickness: 1.4);
        _modeToggleBtn.Margin = new Thickness(0, 0, 6, 0);
        rightZone.Children.Add(_modeToggleBtn);

        _wordCountText = new TextBlock
        {
            Text = "0",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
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
            Padding = new Thickness(compact ? 10 : 12, 5.5, compact ? 10 : 12, 5.5),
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
        var btnMargin = compact ? new Thickness(0, 0, 1, 0) : new Thickness(0, 0, 2, 0);

        Button AddTool(string glyph, string tooltip, Action onClick, double? glyphSizeOverride = null, double thickness = 1.45)
        {
            var btn = NotesThemeHelpers.CreateIconButton(glyph, null, tooltip, onClick, size: toolBtnSize, focusable: false, glyphSize: glyphSizeOverride ?? toolGlyphSize, glyphThickness: thickness);
            btn.Margin = btnMargin;
            tools.Children.Add(btn);
            return btn;
        }

        void AddSep()
        {
            var sep = new Border { Width = 1, Height = 14, Margin = new Thickness(compact ? 3 : 4, 0, compact ? 4 : 6, 0), Opacity = 0.7 };
            sep.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
            tools.Children.Add(sep);
        }

        AddTool(NotesThemeHelpers.TagGlyph, "插入 #标签（弹出已有标签列表）", () => _editor.ExecuteCommand("tag"), toolGlyphSize);
        AddTool(NotesThemeHelpers.ImageGlyph, "贴入剪贴板图片 (Ctrl+V)", PasteImageFromClipboard);
        AddSep();

        _headingBtn = AddTool(NotesThemeHelpers.HeadingGlyph, "标题层级（循环切换 H1 / H2 / H3 / 正文）", () => _editor.ExecuteCommand("heading"), toolGlyphSize, 1.55);
        _boldBtn = AddTool(NotesThemeHelpers.BoldGlyph, "加粗 (Ctrl+B)", () => _editor.ExecuteCommand("bold"), toolGlyphSize, 1.8);
        _italicBtn = AddTool(NotesThemeHelpers.ItalicGlyph, "斜体 (Ctrl+I)", () => _editor.ExecuteCommand("italic"), toolGlyphSize, 1.5);
        _underlineBtn = AddTool(NotesThemeHelpers.UnderlineGlyph, "下划线 (Ctrl+U)", () => _editor.ExecuteCommand("underline"), toolGlyphSize, 1.55);
        _strikeBtn = AddTool(NotesThemeHelpers.StrikeGlyph, "删除线 (Ctrl+Shift+X)", () => _editor.ExecuteCommand("strike"), toolGlyphSize, 1.45);
        _highlightBtn = AddTool(NotesThemeHelpers.HighlighterGlyph, "荧光高亮 (Ctrl+Shift+H)", () => _editor.ExecuteCommand("highlight"), toolGlyphSize + 0.8, 1.45);
        AddSep();

        AddTool(NotesThemeHelpers.BulletListGlyph, "无序列表（行首 - + 空格）", () => _editor.ExecuteCommand("bullet"));
        AddTool(NotesThemeHelpers.OrderedListGlyph, "有序列表（行首 1. + 空格）", () => _editor.ExecuteCommand("ordered"));
        AddTool(NotesThemeHelpers.TodoGlyph, "待办清单（行首 [] + 空格）", () => _editor.ExecuteCommand("todo"));
        AddTool(NotesThemeHelpers.QuoteGlyph, "引用块（行首 > + 空格）", () => _editor.ExecuteCommand("quote"));
        AddTool(NotesThemeHelpers.CodeGlyph, "代码块（``` + 回车）", () => _editor.ExecuteCommand("codeblock"));

        footer.Children.Add(tools);
        root.Children.Add(footer);
        outer.Child = root;
        Content = outer;

        _service.Changed += RefreshTagList;
        RefreshTagList();
        UpdateModeToggleVisual();

        if (editCard != null)
            LoadCardForEdit(editCard);
        else if (!inlineEdit)
            _service.DraftChanged += OnExternalDraftChanged;

        Unloaded += (_, _) =>
        {
            // 原位编辑卡片在关闭或刷新列表移出视觉树时及时释放 WebView2，避免进程泄漏。
            if (_inlineEdit) Detach();
        };
    }

    public event Action<string>? SubmittedNotice;

    public bool IsEditing => _editingCardId != null;

    public void Detach()
    {
        if (_detached) return;
        _detached = true;
        _service.Changed -= RefreshTagList;
        if (!_inlineEdit)
            _service.DraftChanged -= OnExternalDraftChanged;
        _editor.Dispose();
    }

    public void FocusInput() => _editor.FocusEditor(toEnd: true);

    public void LoadDraft()
    {
        if (_inlineEdit || _editingCardId != null) return;
        var draft = _service.CurrentDraft;
        _suppressDraftSync = true;
        try
        {
            _pendingAttachments.Clear();
            _pendingAttachments.AddRange(draft.Attachments);
            _editor.SetMarkdown(draft.Text);
            _wordCountText.Text = NoteMarkdownParser.CountWords(draft.Text).ToString();
            RebuildAttachmentStrip();
        }
        finally
        {
            _suppressDraftSync = false;
        }
    }

    public void AppendGrabbedText(string text, string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var current = _editor.CurrentMarkdown;
        var quoted = text.Contains('\n') ? text : $"> {text}";
        var next = string.IsNullOrWhiteSpace(current) ? quoted : current.TrimEnd() + "\n\n" + quoted;
        _editor.SetMarkdown(next);
        _wordCountText.Text = NoteMarkdownParser.CountWords(next).ToString();
        if (!string.IsNullOrWhiteSpace(windowTitle))
            _pendingSourceTitle = windowTitle;
        SyncDraftIfNeeded();
        FocusInput();
    }

    public bool Submit()
    {
        var markdown = _editor.CurrentMarkdown.TrimEnd();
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
            _editor.SetMarkdown("");
            _wordCountText.Text = "0";
        }
        finally
        {
            _suppressDraftSync = false;
        }
        _service.UpdateDraft("", [], this, immediate: true);
        SubmittedNotice?.Invoke("已存入新卡片");
        return true;
    }

    private void LoadCardForEdit(NoteCard card)
    {
        _editingCardId = card.Id;
        _pendingAttachments.Clear();
        _pendingAttachments.AddRange(card.Attachments);
        _suppressDraftSync = true;
        try
        {
            _editor.SetMarkdown(card.Content);
            _wordCountText.Text = NoteMarkdownParser.CountWords(card.Content).ToString();
        }
        finally
        {
            _suppressDraftSync = false;
        }
        RebuildAttachmentStrip();
    }

    private void OnExternalDraftChanged(object? source)
    {
        if (ReferenceEquals(source, this) || _inlineEdit || _editingCardId != null) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnExternalDraftChanged(source)); return; }
        LoadDraft();
    }

    private void RefreshTagList()
    {
        if (_detached) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(RefreshTagList); return; }
        _editor.SetTags(_service.GetTagCounts());
    }

    private void OnEditorMarkdownChanged(string markdown, int wordCount)
    {
        _wordCountText.Text = wordCount.ToString();
        SyncDraftIfNeeded();
    }

    private void OnEditorEscapeRequested()
    {
        if (_inlineEdit)
        {
            _onCancelInline?.Invoke();
            return;
        }
        // 快捷浮窗内按 Esc 时交由父窗口收起。
        if (_compact && Window.GetWindow(this) is NotesQuickWindow quick)
            quick.Hide();
    }

    private void SyncDraftIfNeeded()
    {
        if (_suppressDraftSync || _inlineEdit || _editingCardId != null) return;
        _service.UpdateDraft(_editor.CurrentMarkdown, _pendingAttachments, this);
    }

    private void UpdateFormatButtonStates(NoteEditorFormatState state)
    {
        var glyphSize = _compact ? 12.5 : 13.5;
        SetButtonActive(_headingBtn, NotesThemeHelpers.HeadingGlyph, state.HeadingLevel > 0, glyphSize, 1.55);
        SetButtonActive(_boldBtn, NotesThemeHelpers.BoldGlyph, state.Bold, glyphSize, 1.8);
        SetButtonActive(_italicBtn, NotesThemeHelpers.ItalicGlyph, state.Italic, glyphSize, 1.5);
        SetButtonActive(_underlineBtn, NotesThemeHelpers.UnderlineGlyph, state.Underline, glyphSize, 1.55);
        SetButtonActive(_strikeBtn, NotesThemeHelpers.StrikeGlyph, state.Strike, glyphSize, 1.45);
        SetButtonActive(_highlightBtn, NotesThemeHelpers.HighlighterGlyph, state.Highlight, glyphSize + 0.8, 1.45);
    }

    private void UpdateModeToggleVisual()
    {
        var active = _editor.IsSourceMode;
        SetButtonActive(_modeToggleBtn, NotesThemeHelpers.SourceModeGlyph, active, _compact ? 13.5 : 14.5, 1.4);
        _modeToggleBtn.ToolTip = active
            ? "当前：Obsidian 源码视图（点击或按 Ctrl+/ 切回排版视图）"
            : "当前：排版视图（点击或按 Ctrl+/ 切到 Obsidian 源码视图）";
    }

    private static void SetButtonActive(Button btn, string glyph, bool active, double glyphSize, double thickness)
    {
        if (active)
            btn.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
        else
            btn.Background = Brushes.Transparent;
        btn.Content = NotesThemeHelpers.CreateGlyph(glyph, glyphSize, active ? "WarmSelectedText" : "WarmMuted", thickness);
    }

    private void PasteImageFromClipboard()
    {
        var relPath = _service.TrySaveClipboardImage();
        if (relPath == null)
        {
            SubmittedNotice?.Invoke("剪贴板中没有图片");
            return;
        }
        if (!_pendingAttachments.Contains(relPath, StringComparer.OrdinalIgnoreCase))
            _pendingAttachments.Add(relPath);
        RebuildAttachmentStrip();
        SyncDraftIfNeeded();
        SubmittedNotice?.Invoke("已贴入图片附件");
    }

    private void RebuildAttachmentStrip()
    {
        _attachmentStrip.Children.Clear();
        _attachmentStrip.Visibility = _pendingAttachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var relPath in _pendingAttachments)
        {
            var path = relPath;
            var thumb = _service.LoadThumbnail(path, 168);

            var cardGrid = new Grid { Width = 78, Height = 58 };
            var imgBorder = new Border
            {
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Cursor = Cursors.Hand,
                ToolTip = "点击以贴图浮窗查看原图"
            };
            imgBorder.SetResourceReference(Border.BackgroundProperty, "WarmResult");
            imgBorder.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

            if (thumb != null)
            {
                imgBorder.Child = new Image { Source = thumb, Stretch = Stretch.UniformToFill };
            }
            else
            {
                var label = new TextBlock
                {
                    Text = "图片",
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                label.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
                imgBorder.Child = label;
            }
            imgBorder.MouseLeftButtonUp += (_, _) => _service.PreviewAttachmentAsPin(path);
            cardGrid.Children.Add(imgBorder);

            var removeBtn = new Button
            {
                Content = "×",
                Width = 18,
                Height = 18,
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(0, -1, 0, 0),
                Foreground = Brushes.White,
                Background = new SolidColorBrush(Color.FromArgb(190, 32, 26, 22)),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 3, 3, 0),
                Cursor = Cursors.Hand,
                Focusable = false,
                ToolTip = "移除此图片附件",
                Visibility = Visibility.Collapsed,
                Template = NotesThemeHelpers.CreateFlatButtonTemplate(9)
            };
            removeBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _pendingAttachments.Remove(path);
                RebuildAttachmentStrip();
                SyncDraftIfNeeded();
            };
            cardGrid.Children.Add(removeBtn);

            cardGrid.MouseEnter += (_, _) => removeBtn.Visibility = Visibility.Visible;
            cardGrid.MouseLeave += (_, _) => removeBtn.Visibility = Visibility.Collapsed;

            var wrap = new Border { Margin = new Thickness(0, 0, 8, 4), Child = cardGrid };
            _attachmentStrip.Children.Add(wrap);
        }
    }
}
