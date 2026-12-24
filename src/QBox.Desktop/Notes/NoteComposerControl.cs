using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// WebView2 双视图速记输入器（顶部新建模式 & 卡片原位编辑模式）：
/// - 支持「所见即所得排版视图」与「Obsidian 源码高亮视图」两种视图直接编辑，Ctrl+/ 或点击图标一键无损互切；
/// - 完整支持标题、加粗、斜体、下划线、删除线、5 色荧光高亮（含一键清除）、无序/有序列表、待办、引用与代码块；
/// - 使用 WPF 顶层 Popup 锚定光标位置弹出 #标签 联想与高亮色板，彻底避免被 WebView2 视口高度裁剪。
/// </summary>
internal sealed class NoteComposerControl : UserControl
{
    private static readonly (string Key, string Label)[] HighlightSwatches =
    [
        ("yellow", "暖黄高亮"),
        ("green", "柔绿高亮"),
        ("blue", "浅蓝高亮"),
        ("pink", "淡粉高亮"),
        ("purple", "浅紫高亮")
    ];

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
    private readonly Button? _expandBtn;
    private readonly RowDefinition _editorRow;
    private bool _isExpanded;
    private readonly Popup _tagPopup;
    private readonly StackPanel _tagPopupList;
    private readonly Popup _highlightPopup;
    private readonly Popup _headingPopup;
    private readonly Popup _insertPopup;
    private readonly List<(int Level, Button Button)> _headingButtons = [];
    private int _currentHeadingLevel;
    private readonly List<string> _pendingAttachments = [];
    private NoteTagCount[] _filteredTags = [];
    private int _tagSelectedIndex;
    private bool _tagFromTypedHash;
    private string? _editingCardId;
    private NoteCard? _original;
    private string _directory;
    private string? _pendingSourceTitle;
    private string? _pendingSubmitOpId;
    private string? _pendingSubmitCardId;
    private string? _pendingSubmitFingerprint;
    private bool _suppressDraftSync;
    private bool _detached;

    public NoteComposerControl(
        NotesService service,
        bool compact,
        bool inlineEdit = false,
        Action? onCancelInline = null,
        Action? onSavedInline = null)
    {
        _service = service;
        _directory = service.StorageDirectory;
        _compact = compact;
        _inlineEdit = inlineEdit;
        _onCancelInline = onCancelInline;
        _onSavedInline = onSavedInline;

        var outer = new Border
        {
            CornerRadius = new CornerRadius(compact ? 10 : 12),
            BorderThickness = new Thickness(inlineEdit ? 1.5 : 1.2),
            Padding = new Thickness(11, compact ? 9 : 10, 11, compact ? 9 : 9)
        };
        outer.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        outer.SetResourceReference(Border.BorderBrushProperty, (compact || inlineEdit) ? "WarmAccent" : "WarmBorder");

        var root = new Grid();
        _editorRow = new RowDefinition { Height = GridLength.Auto };
        root.RowDefinitions.Add(_editorRow);
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _editor = new NoteWebEditorHost(service.StorageDirectory, compact, inlineEdit);
        _editor.MarkdownChanged += OnEditorMarkdownChanged;
        _editor.LiveWordCountChanged += wc => { if (_wordCountText != null) _wordCountText.Text = wc.ToString(); };
        _editor.ActiveFormatChanged += UpdateFormatButtonStates;
        _editor.ModeChanged += _ => UpdateModeToggleVisual();
        _editor.EditorFocusChanged += focused =>
            outer.SetResourceReference(Border.BorderBrushProperty, (focused || compact || inlineEdit) ? "WarmAccent" : "WarmBorder");
        _editor.TagPopupRequested += OnTagPopupRequested;
        _editor.TagPopupNavigationKey += OnTagPopupNavKey;
        _editor.SubmitRequested += () => Submit();
        _editor.EscapeRequested += OnEditorEscapeRequested;
        _editor.PasteImageRequested += PasteImageFromClipboard;
        _editor.PreviewImageRequested += path => _service.PreviewAttachmentAsPin(path);
        _editor.ExpandToggleRequested += ToggleExpandedMode;
        _editor.SearchRequested += () => SearchRequested?.Invoke();
        var fallbackBanner = new Border
        {
            Visibility = Visibility.Collapsed,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 0, 0, 6)
        };
        fallbackBanner.SetResourceReference(Border.BackgroundProperty, "WarmCanvas");
        var fallbackRow = new DockPanel { LastChildFill = true };
        var retryButton = NotesThemeHelpers.CreatePillButton("重试富文本", () => _editor.RetryWebEditor(), cornerRadius: 5, focusable: false);
        retryButton.Padding = new Thickness(7, 2, 7, 2);
        retryButton.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(retryButton, Dock.Right);
        fallbackRow.Children.Add(retryButton);
        var fallbackText = new TextBlock
        {
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        fallbackText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        fallbackRow.Children.Add(fallbackText);
        fallbackBanner.Child = fallbackRow;

        var editorStack = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(fallbackBanner, Dock.Top);
        editorStack.Children.Add(fallbackBanner);
        editorStack.Children.Add(_editor);
        Grid.SetRow(editorStack, 0);
        root.Children.Add(editorStack);

        _editor.FallbackStateChanged += (active, reason, _) =>
        {
            if (!active)
            {
                fallbackBanner.Visibility = Visibility.Collapsed;
                return;
            }
            var label = reason switch
            {
                NoteWebEditorFailureReason.RuntimeMissing => "未检测到 WebView2 运行时，已启用基础编辑器",
                NoteWebEditorFailureReason.ReadyTimeout => "富文本编辑器加载超时，已启用基础编辑器",
                NoteWebEditorFailureReason.NavigationFailed => "富文本编辑器页面加载失败，已启用基础编辑器",
                NoteWebEditorFailureReason.ProcessExited => "富文本编辑器进程已退出，已启用基础编辑器",
                _ => "富文本编辑器暂不可用，已启用基础编辑器"
            };
            fallbackText.Text = label;
            retryButton.Visibility = reason == NoteWebEditorFailureReason.RuntimeMissing ? Visibility.Collapsed : Visibility.Visible;
            fallbackBanner.Visibility = Visibility.Visible;
        };

        _attachmentStrip = new WrapPanel { Margin = new Thickness(0, 7, 0, 2), Visibility = Visibility.Collapsed };
        Grid.SetRow(_attachmentStrip, 1);
        root.Children.Add(_attachmentStrip);

        var divider = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 7), Opacity = 0.7 };
        divider.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
        Grid.SetRow(divider, 2);
        root.Children.Add(divider);

        var footer = new DockPanel { LastChildFill = true };

        var rightZone = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        // 窄窗优先压缩保存文案，保留各入口一致的按键热区。
        var toolBtnSize = 23.0;
        var toolGlyphSize = compact ? 12.0 : 12.5;

        if (!compact && !inlineEdit)
        {
            _expandBtn = NotesThemeHelpers.CreateIconButton(
                NotesThemeHelpers.ExpandGlyph,
                null,
                "展开长文专注编辑 (Ctrl+Shift+E)",
                ToggleExpandedMode,
                size: toolBtnSize,
                focusable: false,
                glyphSize: 12.5,
                glyphThickness: 1.45);
            _expandBtn.Margin = new Thickness(0, 0, 2, 0);
            rightZone.Children.Add(_expandBtn);
        }

        _modeToggleBtn = NotesThemeHelpers.CreateIconButton(
            NotesThemeHelpers.SourceModeGlyph,
            null,
            "切换排版视图 / 源码视图 (Ctrl+/)",
            () => _editor.ToggleMode(),
            size: toolBtnSize,
            focusable: false,
            glyphSize: 13.0,
            glyphThickness: 1.4);
        _modeToggleBtn.Margin = new Thickness(0, 0, 4, 0);
        rightZone.Children.Add(_modeToggleBtn);

        _wordCountText = new TextBlock
        {
            Text = "0",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0)
        };
        _wordCountText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        rightZone.Children.Add(_wordCountText);

        if (inlineEdit)
        {
            var cancelBtn = NotesThemeHelpers.CreatePillButton("取消", CancelEdit, cornerRadius: 7, focusable: false);
            cancelBtn.Padding = new Thickness(8, 4, 8, 4);
            cancelBtn.Margin = new Thickness(0, 0, 4, 0);
            rightZone.Children.Add(cancelBtn);
        }

        var fullSubmitText = inlineEdit ? "保存 · Ctrl+Enter" : (compact ? "存入 · Ctrl+Enter" : "存入卡片 · Ctrl+Enter");
        var compactSubmitText = inlineEdit ? "保存" : "存入";
        _submitButton = new Button
        {
            Content = fullSubmitText,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(8, 4.5, 8, 4.5),
            Cursor = Cursors.Hand,
            Focusable = false,
            BorderThickness = new Thickness(0),
            Template = NotesThemeHelpers.CreateFlatButtonTemplate(7)
        };
        _submitButton.SetResourceReference(Control.BackgroundProperty, "WarmAccent");
        _submitButton.SetResourceReference(Control.ForegroundProperty, "WarmOnAccent");
        _submitButton.ToolTip = fullSubmitText;
        _submitButton.Click += (_, _) => Submit();
        rightZone.Children.Add(_submitButton);
        DockPanel.SetDock(rightZone, Dock.Right);
        footer.Children.Add(rightZone);

        var tools = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var btnMargin = new Thickness(0, 0, 1, 0);

        Button AddTool(string glyph, string tooltip, Action onClick, double? glyphSizeOverride = null, double thickness = 1.45)
        {
            var btn = NotesThemeHelpers.CreateIconButton(glyph, null, tooltip, onClick, size: toolBtnSize, focusable: false, glyphSize: glyphSizeOverride ?? toolGlyphSize, glyphThickness: thickness);
            btn.Margin = btnMargin;
            tools.Children.Add(btn);
            return btn;
        }

        void AddSep()
        {
            var sep = new Border { Width = 1, Height = 12, Margin = new Thickness(2, 0, 3, 0), Opacity = 0.7 };
            sep.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
            tools.Children.Add(sep);
        }

        var insert = AddTool("M9,1 A8,8 0 1 1 9,17 A8,8 0 1 1 9,1 M9,5 V13 M5,9 H13", "插入表格、图片、日期、代码块、分割线或引用", ToggleInsertPopup, 15);
        var insertGroup = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var plus = (UIElement)insert.Content;
        insert.Content = insertGroup;
        insertGroup.Children.Add(plus);
        var caption = new TextBlock { Text = "插入", FontSize = 12, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        insertGroup.Children.Add(caption);
        var chevron = NotesThemeHelpers.CreateGlyph("M1,3 L5,7 L9,3", 8);
        chevron.Margin = new Thickness(4, 0, 0, 0);
        insertGroup.Children.Add(chevron);
        insert.Width = 68;
        AddSep();
        AddTool(NotesThemeHelpers.TagGlyph, "插入 #标签（弹出已有标签列表）", () => _editor.ExecuteCommand("tag"), toolGlyphSize);
        AddSep();

        _headingBtn = AddTool(NotesThemeHelpers.HeadingGlyph, "标题样式（选择 H1 / H2 / H3 / 正文）", ToggleHeadingPopup, toolGlyphSize, 1.55);
        _boldBtn = AddTool(NotesThemeHelpers.BoldGlyph, "加粗 (Ctrl+B)", () => _editor.ExecuteCommand("bold"), toolGlyphSize, 1.8);
        _italicBtn = AddTool(NotesThemeHelpers.ItalicGlyph, "斜体 (Ctrl+I)", () => _editor.ExecuteCommand("italic"), toolGlyphSize, 1.5);
        _underlineBtn = AddTool(NotesThemeHelpers.UnderlineGlyph, "下划线 (Ctrl+U)", () => _editor.ExecuteCommand("underline"), toolGlyphSize, 1.55);
        _strikeBtn = AddTool(NotesThemeHelpers.StrikeGlyph, "删除线 (Ctrl+Shift+X)", () => _editor.ExecuteCommand("strike"), toolGlyphSize, 1.45);
        _highlightBtn = AddTool(NotesThemeHelpers.HighlighterGlyph, "荧光高亮（点击选择 5 种高亮色或清除高亮）", ToggleHighlightPopup, toolGlyphSize + 0.8, 1.45);
        AddSep();

        AddTool(NotesThemeHelpers.BulletListGlyph, "无序列表（行首 - + 空格）", () => _editor.ExecuteCommand("bullet"));
        AddTool(NotesThemeHelpers.OrderedListGlyph, "有序列表（行首 1. + 空格）", () => _editor.ExecuteCommand("ordered"));
        AddTool(NotesThemeHelpers.TodoGlyph, "待办清单（行首 [] + 空格）", () => _editor.ExecuteCommand("todo"));
        _insertPopup = BuildInsertPopup(insert);
        Button[] overflow = [_strikeBtn, _underlineBtn, _italicBtn];

        // 将字数增长所占的空间计入折行阈值，避免长文中工具按钮单独掉行。
        tools.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var toolsWidth = tools.DesiredSize.Width;
        _submitButton.Content = fullSubmitText;
        rightZone.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var fullRightWidth = rightZone.DesiredSize.Width;
        var countWidth = _wordCountText.DesiredSize.Width;
        // 同一布局周期内替换 Button.Content 可能仍量到旧文案，单独测量短标签。
        var shortLabel = new TextBlock
        {
            Text = compactSubmitText, FontSize = _submitButton.FontSize,
            FontFamily = _submitButton.FontFamily, FontWeight = _submitButton.FontWeight
        };
        shortLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var compactRightWidth = fullRightWidth - _submitButton.DesiredSize.Width +
            shortLabel.DesiredSize.Width + _submitButton.Padding.Left + _submitButton.Padding.Right;

        rightZone.HorizontalAlignment = HorizontalAlignment.Right;
        void ArrangeFooter()
        {
            var avail = footer.ActualWidth - Math.Max(0, _wordCountText.DesiredSize.Width - countWidth);
            if (avail <= 0) return;
            // 以初始完整宽度判定，避免文字隐藏后反复触发布局切换。
            var wide = avail >= toolsWidth + fullRightWidth + 6;
            caption.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
            insert.Width = wide ? 68 : 36;
            var required = toolsWidth - (68 - insert.Width);
            // 从完整工具栏的实测宽度推算，避免收起后重新测量导致一行、两行反复切换。
            foreach (var button in overflow)
            {
                var hide = avail < required + compactRightWidth + 4;
                button.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
                if (hide) required -= toolBtnSize + btnMargin.Right;
            }
            if (avail >= required + fullRightWidth + 6)
            {
                _submitButton.Content = fullSubmitText;
                DockPanel.SetDock(rightZone, Dock.Right);
                rightZone.Margin = new Thickness(0);
            }
            else if (avail >= required + compactRightWidth + 4)
            {
                _submitButton.Content = compactSubmitText;
                DockPanel.SetDock(rightZone, Dock.Right);
                rightZone.Margin = new Thickness(0);
            }
            else
            {
                _submitButton.Content = fullSubmitText;
                DockPanel.SetDock(rightZone, Dock.Bottom);
                rightZone.Margin = new Thickness(0, 6, 0, 0);
            }
        }
        footer.SizeChanged += (_, _) => ArrangeFooter();
        _wordCountText.SizeChanged += (_, _) => ArrangeFooter();
        // 避免页面尚未就绪时吞掉工具栏命令或提前提交空内容。
        footer.IsEnabled = false;
        _editor.ReadyChanged += ready => footer.IsEnabled = ready;
        footer.Children.Add(tools);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);
        outer.Child = root;
        Content = outer;

        _tagPopupList = new StackPanel();
        _tagPopup = BuildTagPopup(_tagPopupList);
        _highlightPopup = BuildHighlightPopup();
        _headingPopup = BuildHeadingPopup();

        UpdateModeToggleVisual();

        if (!inlineEdit)
            _service.DraftChanged += OnExternalDraftChanged;

        // 列表回收槽位时只收起弹层，浏览器由所属窗口统一释放。
        Unloaded += (_, _) =>
        {
            _insertPopup.IsOpen = false;
            _tagPopup.IsOpen = false;
            _highlightPopup.IsOpen = false;
            _headingPopup.IsOpen = false;
        };
    }

    public event Action<string>? SubmittedNotice;
    public event Action? SearchRequested;
    public event Action<bool>? ExpandToggled;

    public bool IsEditing => _editingCardId != null;
    public bool IsExpanded => _isExpanded;

    public void SetExpanded(bool expanded)
    {
        if (_inlineEdit || _compact || _isExpanded == expanded) return;
        _isExpanded = expanded;
        _editorRow.Height = expanded ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        _editor.SetExpandedMode(expanded);
        if (_expandBtn != null)
        {
            SetButtonActive(_expandBtn, expanded ? NotesThemeHelpers.CollapseGlyph : NotesThemeHelpers.ExpandGlyph, expanded, 12.5, 1.45);
            _expandBtn.ToolTip = expanded ? "收起长文编辑 (Esc / Ctrl+Shift+E)" : "展开长文专注编辑 (Ctrl+Shift+E)";
        }
        ExpandToggled?.Invoke(expanded);
    }

    private void ToggleExpandedMode() => SetExpanded(!_isExpanded);

    public void Detach()
    {
        if (_detached) return;
        _detached = true;
        _insertPopup.IsOpen = false;
        _tagPopup.IsOpen = false;
        _highlightPopup.IsOpen = false;
        _headingPopup.IsOpen = false;
        if (!_inlineEdit)
            _service.DraftChanged -= OnExternalDraftChanged;
        _editor.Dispose();
    }

    public void FocusInput()
    {
        if (_inlineEdit && (!IsVisible || _editingCardId == null)) return;
        _editor.FocusEditor(toEnd: true);
    }

    public void SuspendIdleEditor() => _editor.SuspendIfIdle();

    public void AttachScrollClip(ScrollViewer scrollViewer) => _editor.AttachScrollClip(scrollViewer);

    public void LoadDraft()
    {
        if (_inlineEdit || _editingCardId != null) return;
        _directory = _service.StorageDirectory;
        _editor.SetDirectory(_directory);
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
        CloseTagPopup();
        _highlightPopup.IsOpen = false;
        _headingPopup.IsOpen = false;

        var markdown = _editor.CurrentMarkdown.TrimEnd();
        if (string.IsNullOrWhiteSpace(markdown) && _pendingAttachments.Count == 0)
        {
            SubmittedNotice?.Invoke("请输入内容或贴入图片后再存入");
            return false;
        }

        if (_inlineEdit)
        {
            if (_editingCardId == null || _original == null || _directory != _service.StorageDirectory) return false;
            var id = _editingCardId;
            var latest = _service.GetById(id);
            if (latest == null || latest.IsDeleted || latest.Content != _original.Content ||
                !latest.Attachments.SequenceEqual(_original.Attachments))
            {
                SubmittedNotice?.Invoke("卡片已变更，请先复制当前修改，再取消编辑并重新打开");
                return false;
            }
            var editFp = $"{id}|{markdown}|{string.Join(",", _pendingAttachments)}";
            if (_pendingSubmitFingerprint != editFp || string.IsNullOrEmpty(_pendingSubmitOpId))
            {
                _pendingSubmitFingerprint = editFp;
                _pendingSubmitOpId = Guid.NewGuid().ToString("N");
            }
            // 先完成落盘，再结束编辑，避免 Changed 按旧编辑状态重建一遍列表。
            if (_service.Update(id, markdown, _pendingAttachments, () =>
            {
                _service.ForgetEdit(_compact, id);
                _editingCardId = null;
                _original = null;
                _onSavedInline?.Invoke();
            }, operationId: _pendingSubmitOpId) == null) return false;
            _pendingSubmitOpId = null;
            _pendingSubmitCardId = null;
            _pendingSubmitFingerprint = null;
            SubmittedNotice?.Invoke("已保存修改");
            return true;
        }

        var source = _pendingSourceTitle ?? (_compact ? "快捷浮窗" : "工作台速记");
        var createFp = $"new|{source}|{markdown}|{string.Join(",", _pendingAttachments)}";
        if (_pendingSubmitFingerprint != createFp || string.IsNullOrEmpty(_pendingSubmitOpId))
        {
            _pendingSubmitFingerprint = createFp;
            _pendingSubmitOpId = Guid.NewGuid().ToString("N");
            _pendingSubmitCardId = Guid.NewGuid().ToString("N")[..12];
        }
        // 未确认前复用同一 operationId 与 cardId，避免提交后通知失败重试产生两份重复卡片！
        _service.Create(markdown, source, _pendingAttachments, operationId: _pendingSubmitOpId, cardId: _pendingSubmitCardId);
        _pendingSubmitOpId = null;
        _pendingSubmitCardId = null;
        _pendingSubmitFingerprint = null;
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

    // ==================== WPF 顶层 #标签 联想弹窗（永不被 WebView2 裁剪） ====================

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
            Width = 186,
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
        popup.Closed += (_, _) =>
        {
            _editor.NotifyTagPopupState(false);
            if (!_detached) _editor.EnsureWebViewFocus();
        };
        NotesThemeHelpers.TrackPopup(popup);
        return popup;
    }

    private void OnTagPopupRequested(NoteTagPopupRequest req)
    {
        if (!req.Open)
        {
            CloseTagPopup();
            return;
        }

        _highlightPopup.IsOpen = false;
        _headingPopup.IsOpen = false;
        _tagFromTypedHash = req.FromTypedHash;
        var all = _service.GetTagCounts();
        var q = req.Query.Trim();
        _filteredTags = string.IsNullOrEmpty(q)
            ? all.Take(12).ToArray()
            : all.Where(t => t.Tag.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(12).ToArray();

        if (_filteredTags.Length == 0 && req.FromTypedHash)
        {
            CloseTagPopup();
            return;
        }

        _tagSelectedIndex = 0;
        RenderTagPopupItems();

        var maxX = Math.Max(0, _editor.ActualWidth - 190);
        _tagPopup.HorizontalOffset = Math.Clamp(req.CaretX, 0, maxX);
        _tagPopup.VerticalOffset = Math.Max(18, req.CaretY + req.LineHeight + 4);
        _tagPopup.IsOpen = true;
        _editor.NotifyTagPopupState(true);
    }

    private void OnTagPopupNavKey(string key)
    {
        if (!_tagPopup.IsOpen) return;
        switch (key)
        {
            case "Escape":
                CloseTagPopup();
                break;
            case "ArrowDown":
                if (_filteredTags.Length > 0)
                {
                    _tagSelectedIndex = (_tagSelectedIndex + 1) % _filteredTags.Length;
                    RenderTagPopupItems();
                }
                break;
            case "ArrowUp":
                if (_filteredTags.Length > 0)
                {
                    _tagSelectedIndex = (_tagSelectedIndex - 1 + _filteredTags.Length) % _filteredTags.Length;
                    RenderTagPopupItems();
                }
                break;
            case "Enter":
                if (_filteredTags.Length > 0 && _tagSelectedIndex >= 0 && _tagSelectedIndex < _filteredTags.Length)
                {
                    var chosen = _filteredTags[_tagSelectedIndex].Tag;
                    var fromTyped = _tagFromTypedHash;
                    CloseTagPopup();
                    _editor.InsertTag(chosen, fromTyped);
                }
                else
                {
                    CloseTagPopup();
                }
                break;
        }
    }

    private void RenderTagPopupItems()
    {
        _tagPopupList.Children.Clear();
        if (_filteredTags.Length == 0)
        {
            var hint = new TextBlock
            {
                Text = "暂无已有标签，直接输入 #名称 即可创建",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8, 6, 8, 6)
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            _tagPopupList.Children.Add(hint);
            return;
        }

        var header = new TextBlock { Text = "选择已有标签", FontSize = 11, Margin = new Thickness(8, 2, 8, 4) };
        header.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        _tagPopupList.Children.Add(header);

        for (var i = 0; i < _filteredTags.Length; i++)
        {
            var item = _filteredTags[i];
            var selected = i == _tagSelectedIndex;
            var row = new DockPanel { LastChildFill = true };
            var countTb = new TextBlock
            {
                Text = item.Count.ToString(),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            countTb.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            DockPanel.SetDock(countTb, Dock.Right);
            row.Children.Add(countTb);

            var nameTb = new TextBlock
            {
                Text = "#" + item.Tag,
                FontSize = 12.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            nameTb.SetResourceReference(TextBlock.ForegroundProperty, selected ? "WarmSelectedText" : "WarmInk");
            row.Children.Add(nameTb);

            var btn = new Button
            {
                Content = row,
                Padding = new Thickness(8, 5, 8, 5),
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Focusable = false,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Template = NotesThemeHelpers.CreateFlatButtonTemplate(6, HorizontalAlignment.Stretch)
            };
            if (selected) btn.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
            else btn.Background = Brushes.Transparent;

            var chosen = item.Tag;
            var fromTyped = _tagFromTypedHash;
            btn.Click += (_, _) =>
            {
                CloseTagPopup();
                _editor.InsertTag(chosen, fromTyped);
            };
            _tagPopupList.Children.Add(btn);
        }
    }

    private void CloseTagPopup()
    {
        if (_tagPopup.IsOpen) _tagPopup.IsOpen = false;
        _editor.NotifyTagPopupState(false);
    }

    // ==================== 5 色荧光高亮选择器 + 一键清除 ====================

    private Popup BuildHighlightPopup()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        foreach (var (key, label) in HighlightSwatches)
        {
            var colorKey = key;
            var dot = new Ellipse
            {
                Width = 16,
                Height = 16,
                Fill = RichNoteSerializer.GetHighlightBrush(colorKey),
                StrokeThickness = 1
            };
            dot.SetResourceReference(Shape.StrokeProperty, "WarmBorder");

            var btn = new Button
            {
                Content = dot,
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 2, 0),
                ToolTip = label,
                Cursor = Cursors.Hand,
                Focusable = false,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Template = NotesThemeHelpers.CreateFlatButtonTemplate(6)
            };
            btn.Click += (_, _) =>
            {
                _highlightPopup.IsOpen = false;
                _editor.ExecuteCommand("highlight", colorKey);
            };
            row.Children.Add(btn);
        }

        var sep = new Border { Width = 1, Height = 14, Margin = new Thickness(3, 0, 4, 0), Opacity = 0.7 };
        sep.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
        row.Children.Add(sep);

        var clearBtn = new Button
        {
            Content = new TextBlock { Text = "清除", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center },
            Padding = new Thickness(7, 4, 7, 4),
            ToolTip = "清除当前高亮 / 恢复普通背景",
            Cursor = Cursors.Hand,
            Focusable = false,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Template = NotesThemeHelpers.CreateFlatButtonTemplate(6)
        };
        clearBtn.SetResourceReference(Control.ForegroundProperty, "WarmMuted");
        clearBtn.Click += (_, _) =>
        {
            _highlightPopup.IsOpen = false;
            _editor.ExecuteCommand("highlight", "");
        };
        row.Children.Add(clearBtn);

        var border = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 4, 6, 4),
            Child = row,
            Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.14, Color = Colors.Black }
        };
        border.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        border.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var popup = new Popup
        {
            PlacementTarget = _highlightBtn,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 4,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = border
        };
        popup.Closed += (_, _) => { if (!_detached) _editor.EnsureWebViewFocus(); };
        NotesThemeHelpers.TrackPopup(popup);
        return popup;
    }

    private void ToggleInsertPopup()
    {
        CloseTagPopup();
        _headingPopup.IsOpen = false;
        _highlightPopup.IsOpen = false;
        _insertPopup.IsOpen = !_insertPopup.IsOpen;
    }

    private Popup BuildInsertPopup(Button anchor)
    {
        const int columns = 8, rows = 6;
        var panel = new StackPanel { Width = 168 };
        var menu = new StackPanel();
        var picker = new StackPanel { Visibility = Visibility.Collapsed };
        panel.Children.Add(menu);
        panel.Children.Add(picker);
        var frame = new Border
        {
            Child = panel, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(13),
            Padding = new Thickness(6), Margin = new Thickness(9, 6, 9, 13),
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.15 }
        };
        frame.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        frame.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        var popup = new Popup { PlacementTarget = anchor, Placement = PlacementMode.Bottom, HorizontalOffset = -9, StaysOpen = false, AllowsTransparency = true, Child = frame };
        void Insert(string command, string? value = null)
        {
            popup.IsOpen = false;
            _editor.ExecuteCommand(command, value);
        }
        void ShowPicker(bool show)
        {
            menu.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
            picker.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
        Button Row(StackPanel parent, string glyph, string text, Action action, bool arrow = false)
        {
            var line = new DockPanel { Width = 144 };
            var icon = NotesThemeHelpers.CreateGlyph(glyph, 15, "WarmInk");
            icon.Margin = new Thickness(0, 0, 11, 0);
            line.Children.Add(icon);
            if (arrow)
            {
                var next = NotesThemeHelpers.CreateGlyph("M3,1 L8,6 L3,11", 11);
                DockPanel.SetDock(next, Dock.Right);
                line.Children.Add(next);
            }
            var title = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
            title.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
            line.Children.Add(title);
            var button = new Button
            {
                Content = line, Height = 34, Cursor = Cursors.Hand, Focusable = false,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Template = NotesThemeHelpers.CreateFlatButtonTemplate(7)
            };
            System.Windows.Automation.AutomationProperties.SetName(button, text);
            button.MouseEnter += (_, _) => button.SetResourceReference(BackgroundProperty, "WarmResult");
            button.MouseLeave += (_, _) => button.Background = Brushes.Transparent;
            button.Click += (_, _) => action();
            parent.Children.Add(button);
            return button;
        }
        Row(menu, "M1,2 H17 V16 H1 Z M1,7 H17 M7,2 V16", "表格", () => ShowPicker(true), true);
        Row(menu, NotesThemeHelpers.ImageGlyph, "剪贴板图片", () => { popup.IsOpen = false; PasteImageFromClipboard(); });
        Row(menu, NotesThemeHelpers.DateGlyph, "日期", () => Insert("date", DateTime.Now.ToString("yyyy-MM-dd")));
        var separator = new Border { Height = 1, Margin = new Thickness(9, 4, 9, 4) };
        separator.SetResourceReference(BackgroundProperty, "WarmBorder");
        menu.Children.Add(separator);
        Row(menu, NotesThemeHelpers.CodeGlyph, "代码块", () => Insert("codeblock"));
        Row(menu, "M1,9 H17", "分割线", () => Insert("divider"));
        Row(menu, NotesThemeHelpers.QuoteGlyph, "引用", () => Insert("quote"));
        var strike = Row(menu, NotesThemeHelpers.StrikeGlyph, "删除线", () => Insert("strike"));
        var underline = Row(menu, NotesThemeHelpers.UnderlineGlyph, "下划线", () => Insert("underline"));
        var italic = Row(menu, NotesThemeHelpers.ItalicGlyph, "斜体", () => Insert("italic"));
        var back = Row(picker, "M8,1 L3,6 L8,11", "插入表格", () => ShowPicker(false));
        var label = (TextBlock)((DockPanel)back.Content).Children[1];
        var grid = new UniformGrid { Columns = columns, Rows = rows };
        // 网格的首行始终对应 Markdown 表头，列数和行数独立预览。
        void Preview(int r, int c)
        {
            label.Text = r == 0 ? "插入表格" : $"表格   {c} 列 × {r} 行";
            for (var i = 0; i < grid.Children.Count; i++)
                grid.Children[i].SetValue(OpacityProperty, i / columns < r && i % columns < c ? 1.0 : 0.22);
        }
        for (int i = 0; i < columns * rows; i++)
        {
            int r = i / columns + 1, c = i % columns + 1;
            var tile = new Button
            {
                Width = 19, Height = 19, Margin = new Thickness(1), Focusable = false,
                Cursor = Cursors.Hand, BorderThickness = new Thickness(0),
                Template = NotesThemeHelpers.CreateFlatButtonTemplate(3)
            };
            tile.SetResourceReference(BackgroundProperty, "WarmAccent");
            System.Windows.Automation.AutomationProperties.SetName(tile, $"插入 {c} 列 {r} 行表格");
            tile.MouseEnter += (_, _) => Preview(r, c);
            tile.Click += (_, _) => Insert("table", $"{r}x{c}");
            grid.Children.Add(tile);
        }
        popup.Opened += (_, _) =>
        {
            ShowPicker(false);
            strike.Visibility = _strikeBtn.IsVisible ? Visibility.Collapsed : Visibility.Visible;
            underline.Visibility = _underlineBtn.IsVisible ? Visibility.Collapsed : Visibility.Visible;
            italic.Visibility = _italicBtn.IsVisible ? Visibility.Collapsed : Visibility.Visible;
            Preview(0, 0);
        };
        popup.Closed += (_, _) => { if (!_detached) _editor.EnsureWebViewFocus(); };
        picker.Children.Add(grid);
        NotesThemeHelpers.TrackPopup(popup);
        return popup;
    }

    private void ToggleHighlightPopup()
    {
        CloseTagPopup();
        _headingPopup.IsOpen = false;
        _highlightPopup.IsOpen = !_highlightPopup.IsOpen;
    }

    // ==================== H 标题层级选择器（H1 / H2 / H3 / 正文） ====================

    private Popup BuildHeadingPopup()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var options = new (int Level, string Label, double FontSize, FontWeight Weight, string Tip)[]
        {
            (1, "H1", 13.5, FontWeights.Bold, "一级标题 (# )"),
            (2, "H2", 12.5, FontWeights.Bold, "二级标题 (## )"),
            (3, "H3", 12.0, FontWeights.SemiBold, "三级标题 (### )"),
            (0, "正文", 12.0, FontWeights.Normal, "恢复普通正文")
        };

        foreach (var (level, label, fontSize, weight, tip) in options)
        {
            var lv = level;
            if (level == 0)
            {
                var sep = new Border { Width = 1, Height = 14, Margin = new Thickness(3, 0, 4, 0), Opacity = 0.7 };
                sep.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
                row.Children.Add(sep);
            }

            var btn = new Button
            {
                Content = new TextBlock { Text = label, FontSize = fontSize, FontWeight = weight, VerticalAlignment = VerticalAlignment.Center },
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 0, level == 0 ? 0 : 2, 0),
                ToolTip = tip,
                Cursor = Cursors.Hand,
                Focusable = false,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Template = NotesThemeHelpers.CreateFlatButtonTemplate(6)
            };
            btn.SetResourceReference(Control.ForegroundProperty, "WarmInk");
            btn.Click += (_, _) =>
            {
                _headingPopup.IsOpen = false;
                _editor.ExecuteCommand("heading", lv.ToString());
            };
            _headingButtons.Add((lv, btn));
            row.Children.Add(btn);
        }

        var border = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 4, 6, 4),
            Child = row,
            Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.14, Color = Colors.Black }
        };
        border.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        border.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var popup = new Popup
        {
            PlacementTarget = _headingBtn,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 4,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = border
        };
        popup.Closed += (_, _) => { if (!_detached) _editor.EnsureWebViewFocus(); };
        NotesThemeHelpers.TrackPopup(popup);
        return popup;
    }

    private void ToggleHeadingPopup()
    {
        CloseTagPopup();
        _highlightPopup.IsOpen = false;
        UpdateHeadingPopupVisuals();
        _headingPopup.IsOpen = !_headingPopup.IsOpen;
    }

    private void UpdateHeadingPopupVisuals()
    {
        foreach (var (level, btn) in _headingButtons)
        {
            var active = level == _currentHeadingLevel;
            if (active)
            {
                btn.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
                btn.SetResourceReference(Control.ForegroundProperty, "WarmSelectedText");
            }
            else
            {
                btn.Background = Brushes.Transparent;
                btn.SetResourceReference(Control.ForegroundProperty, level == 0 ? "WarmMuted" : "WarmInk");
            }
        }
    }

    // ==================== 内部同步与附件 ====================

    public void CancelEdit()
    {
        if (_editingCardId != null && _directory == _service.StorageDirectory)
            _service.ForgetEdit(_compact, _editingCardId);
        _editingCardId = null;
        _original = null;
        _onCancelInline?.Invoke();
    }

    public void LoadCardForEdit(NoteCard card)
    {
        if (_editingCardId == card.Id && _directory == _service.StorageDirectory &&
            (_service.GetEdit(_compact, card.Id) != null || _original == card)) return;
        _directory = _service.StorageDirectory;
        _editor.SetDirectory(_directory);
        var saved = _service.GetEdit(_compact, card.Id);
        _original = saved?.Original ?? card;
        _editingCardId = card.Id;
        _pendingAttachments.Clear();
        _pendingAttachments.AddRange(saved?.Draft.Attachments ?? card.Attachments);
        _suppressDraftSync = true;
        try
        {
            var text = saved?.Draft.Text ?? card.Content;
            _editor.SetMarkdown(text);
            _wordCountText.Text = NoteMarkdownParser.CountWords(text).ToString();
        }
        finally { _suppressDraftSync = false; }
        RebuildAttachmentStrip();
    }

    private void OnExternalDraftChanged(object? source)
    {
        if (ReferenceEquals(source, this) || _inlineEdit || _editingCardId != null) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnExternalDraftChanged(source)); return; }
        LoadDraft();
    }

    private void OnEditorMarkdownChanged(string markdown, int wordCount)
    {
        _wordCountText.Text = wordCount.ToString();
        SyncDraftIfNeeded();
    }

    private void OnEditorEscapeRequested()
    {
        if (_insertPopup.IsOpen) { _insertPopup.IsOpen = false; return; }
        if (_highlightPopup.IsOpen) { _highlightPopup.IsOpen = false; return; }
        if (_headingPopup.IsOpen) { _headingPopup.IsOpen = false; return; }
        if (_tagPopup.IsOpen) { CloseTagPopup(); return; }
        if (_isExpanded) { SetExpanded(false); return; }
        if (_inlineEdit)
        {
            CancelEdit();
            return;
        }
        if (_compact && Window.GetWindow(this) is NotesQuickWindow quick)
            quick.Hide();
    }

    private void SyncDraftIfNeeded()
    {
        if (_suppressDraftSync || _directory != _service.StorageDirectory) return;
        if (_inlineEdit)
        {
            if (_original != null)
                _service.RememberEdit(_compact, _original, new NoteDraft(_editor.CurrentMarkdown, _pendingAttachments.ToArray()));
            return;
        }
        _service.UpdateDraft(_editor.CurrentMarkdown, _pendingAttachments, this);
    }

    private void UpdateFormatButtonStates(NoteEditorFormatState state)
    {
        _currentHeadingLevel = state.HeadingLevel;
        if (_headingPopup.IsOpen) UpdateHeadingPopupVisuals();
        var glyphSize = _compact ? 12.5 : 13.0;
        SetButtonActive(_headingBtn, NotesThemeHelpers.HeadingGlyph, state.HeadingLevel > 0, glyphSize, 1.55);
        SetButtonActive(_boldBtn, NotesThemeHelpers.BoldGlyph, state.Bold, glyphSize, 1.8);
        SetButtonActive(_italicBtn, NotesThemeHelpers.ItalicGlyph, state.Italic, glyphSize, 1.5);
        SetButtonActive(_underlineBtn, NotesThemeHelpers.UnderlineGlyph, state.Underline, glyphSize, 1.55);
        SetButtonActive(_strikeBtn, NotesThemeHelpers.StrikeGlyph, state.Strike, glyphSize, 1.45);
        if (state.Highlight)
        {
            _highlightBtn.Background = RichNoteSerializer.GetHighlightBrush(state.HighlightColor);
            _highlightBtn.Content = NotesThemeHelpers.CreateGlyph(NotesThemeHelpers.HighlighterGlyph, glyphSize + 0.8, "WarmInk", 1.45);
        }
        else
        {
            SetButtonActive(_highlightBtn, NotesThemeHelpers.HighlighterGlyph, false, glyphSize + 0.8, 1.45);
        }
    }

    private void UpdateModeToggleVisual()
    {
        var active = _editor.IsSourceMode;
        SetButtonActive(_modeToggleBtn, NotesThemeHelpers.SourceModeGlyph, active, _compact ? 13.0 : 13.5, 1.4);
        _modeToggleBtn.ToolTip = active
            ? "当前：源码视图（点击或按 Ctrl+/ 切回排版视图）"
            : "当前：排版视图（点击或按 Ctrl+/ 切到源码视图）";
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
        // 直接在正文光标处插入标准 Markdown 行内图片，支持图文任意混排。
        _editor.InsertInlineImage(relPath);
        SubmittedNotice?.Invoke("已在光标处插入图片");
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
