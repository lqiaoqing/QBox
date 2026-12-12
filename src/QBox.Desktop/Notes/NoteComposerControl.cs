using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace QBox.Desktop.Notes;

/// <summary>
/// 复用于工作台顶部与快捷浮窗顶部的卡片输入器：支持快捷格式插入、Ctrl+V 贴图、Ctrl+Enter 提交与草稿同步。
/// </summary>
internal sealed class NoteComposerControl : UserControl
{
    private readonly NotesService _service;
    private readonly bool _compact;
    private readonly TextBox _editor;
    private readonly TextBlock _placeholder;
    private readonly WrapPanel _attachmentStrip;
    private readonly TextBlock _editingBanner;
    private readonly Button _cancelEditButton;
    private readonly Button _submitButton;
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
            CornerRadius = new CornerRadius(compact ? 8 : 10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(compact ? 9 : 12, compact ? 8 : 10, compact ? 9 : 12, compact ? 8 : 10)
        };
        outer.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        outer.SetResourceReference(Border.BorderBrushProperty, compact ? "WarmAccent" : "WarmBorder");

        var root = new StackPanel();

        // 编辑模式横幅（默认隐藏）
        var bannerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        _cancelEditButton = CardMarkdownRenderer.CreateMiniActionButton("取消编辑", CancelEdit);
        _cancelEditButton.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(_cancelEditButton, Dock.Right);
        bannerRow.Children.Add(_cancelEditButton);

        _editingBanner = new TextBlock
        {
            Text = "正在编辑卡片",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _editingBanner.SetResourceReference(TextBlock.ForegroundProperty, "WarmAccent");
        bannerRow.Children.Add(_editingBanner);
        root.Children.Add(bannerRow);

        // 输入区 + 占位提示
        var editorHost = new Grid();
        _editor = new TextBox
        {
            AcceptsReturn = true,
            AcceptsTab = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MinHeight = compact ? 52 : 68,
            MaxHeight = compact ? 140 : 200,
            BorderThickness = new Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent,
            FontSize = compact ? 13 : 13.5,
            Padding = new Thickness(0)
        };
        _editor.SetResourceReference(Control.ForegroundProperty, "WarmInk");
        _editor.SetResourceReference(TextBox.CaretBrushProperty, "WarmAccent");
        _editor.TextChanged += OnEditorTextChanged;
        _editor.PreviewKeyDown += OnEditorPreviewKeyDown;
        DataObject.AddPastingHandler(_editor, OnEditorPasting);

        _placeholder = new TextBlock
        {
            Text = compact
                ? "记一句灵感、贴一段代码或截图… Ctrl+Enter 存入，Esc 收起保留草稿"
                : "随时记点什么… 支持 #标签、- [ ] 待办、==高亮==、```代码块，Ctrl+V 贴图，Ctrl+Enter 存入",
            FontSize = compact ? 12.5 : 13,
            TextWrapping = TextWrapping.Wrap,
            IsHitTestVisible = false,
            Margin = new Thickness(2, 1, 2, 0)
        };
        _placeholder.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");

        editorHost.Children.Add(_editor);
        editorHost.Children.Add(_placeholder);
        root.Children.Add(editorHost);

        // 待发送图片附件条
        _attachmentStrip = new WrapPanel { Margin = new Thickness(0, 6, 0, 2), Visibility = Visibility.Collapsed };
        root.Children.Add(_attachmentStrip);

        // 底部工具条
        var divider = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 7) };
        divider.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
        root.Children.Add(divider);

        var footer = new DockPanel { LastChildFill = true };
        _submitButton = new Button
        {
            Content = compact ? "存入 · Ctrl+Enter" : "存入卡片 · Ctrl+Enter",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(12, 5, 12, 5),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0)
        };
        _submitButton.SetResourceReference(Control.BackgroundProperty, "WarmAccent");
        _submitButton.SetResourceReference(Control.ForegroundProperty, "WarmOnAccent");
        _submitButton.Click += (_, _) => Submit();
        DockPanel.SetDock(_submitButton, Dock.Right);
        footer.Children.Add(_submitButton);

        var tools = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        tools.Children.Add(CreateToolButton("# 标签", () => InsertSnippet("#标签 ")));
        tools.Children.Add(CreateToolButton("☑ 待办", () => InsertAtLineStart("- [ ] ")));
        tools.Children.Add(CreateToolButton("加粗", () => WrapSelection("**", "**", "重点")));
        tools.Children.Add(CreateToolButton("高亮", () => WrapSelection("==", "==", "重点")));
        tools.Children.Add(CreateToolButton("代码", () => InsertSnippet("\n```\n\n```\n")));
        tools.Children.Add(CreateToolButton("贴图", PasteImageFromClipboard));
        footer.Children.Add(tools);

        root.Children.Add(footer);
        outer.Child = root;
        Content = outer;
    }

    public event Action<string>? SubmittedNotice;

    public bool IsEditing => _editingCardId != null;

    public void FocusInput()
    {
        _editor.Focus();
        _editor.CaretIndex = _editor.Text.Length;
    }

    public void LoadDraft()
    {
        if (_editingCardId != null) return;
        _suppressDraftSync = true;
        try
        {
            _editor.Text = _service.Draft;
            UpdatePlaceholder();
        }
        finally { _suppressDraftSync = false; }
    }

    public void AppendGrabbedText(string text, string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var quoted = text.Contains('\n') ? text : $"> {text}";
        _editor.Text = string.IsNullOrWhiteSpace(_editor.Text)
            ? quoted
            : _editor.Text.TrimEnd() + "\n\n" + quoted;
        if (!string.IsNullOrWhiteSpace(windowTitle))
            _pendingSourceTitle = windowTitle;
        FocusInput();
    }

    public void BeginEdit(QBox.Core.Notes.NoteCard card)
    {
        _editingCardId = card.Id;
        _pendingSourceTitle = null;
        _pendingAttachments.Clear();
        _pendingAttachments.AddRange(card.Attachments);
        _suppressDraftSync = true;
        try
        {
            _editor.Text = card.Content;
            UpdatePlaceholder();
        }
        finally { _suppressDraftSync = false; }

        _editingBanner.Visibility = Visibility.Visible;
        _cancelEditButton.Visibility = Visibility.Visible;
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
        _editingBanner.Visibility = Visibility.Collapsed;
        _cancelEditButton.Visibility = Visibility.Collapsed;
        _submitButton.Content = _compact ? "存入 · Ctrl+Enter" : "存入卡片 · Ctrl+Enter";
        RebuildAttachmentStrip();
        LoadDraft();
    }

    public bool Submit()
    {
        var text = _editor.Text.TrimEnd();
        if (string.IsNullOrWhiteSpace(text) && _pendingAttachments.Count == 0)
        {
            SubmittedNotice?.Invoke("请输入内容或贴入图片后再存入");
            return false;
        }

        if (_editingCardId != null)
        {
            _service.Update(_editingCardId, text, _pendingAttachments);
            _editingCardId = null;
            _pendingAttachments.Clear();
            _editingBanner.Visibility = Visibility.Collapsed;
            _cancelEditButton.Visibility = Visibility.Collapsed;
            _submitButton.Content = _compact ? "存入 · Ctrl+Enter" : "存入卡片 · Ctrl+Enter";
            RebuildAttachmentStrip();
            LoadDraft();
            SubmittedNotice?.Invoke("已更新卡片并同步本地 .md");
            return true;
        }

        var source = _pendingSourceTitle ?? (_compact ? "快捷浮窗" : "工作台速记");
        _service.Create(text, source, _pendingAttachments);
        _pendingSourceTitle = null;
        _pendingAttachments.Clear();
        RebuildAttachmentStrip();
        _suppressDraftSync = true;
        try
        {
            _editor.Text = "";
            UpdatePlaceholder();
        }
        finally { _suppressDraftSync = false; }
        _service.UpdateDraft("");
        SubmittedNotice?.Invoke("已存入新卡片");
        return true;
    }

    private void OnEditorTextChanged(object sender, TextChangedEventArgs e)
    {
        UpdatePlaceholder();
        if (!_suppressDraftSync && _editingCardId == null)
            _service.UpdateDraft(_editor.Text);
    }

    private void OnEditorPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            Submit();
            return;
        }
        if (e.Key == Key.Escape && _editingCardId != null)
        {
            e.Handled = true;
            CancelEdit();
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
            var grid = new Grid { Width = 76, Height = 52, Margin = new Thickness(0, 0, 6, 4) };
            var border = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                ClipToBounds = true
            };
            border.SetResourceReference(Border.BackgroundProperty, "WarmResult");
            border.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
            var thumb = _service.LoadThumbnail(path, 160);
            if (thumb != null) border.Child = new Image { Source = thumb, Stretch = System.Windows.Media.Stretch.UniformToFill };
            grid.Children.Add(border);

            var currentPath = path;
            var remove = new Button
            {
                Content = "×",
                Width = 18,
                Height = 18,
                FontSize = 11,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Cursor = Cursors.Hand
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

    private void InsertSnippet(string snippet)
    {
        var start = _editor.SelectionStart;
        _editor.Text = _editor.Text.Insert(start, snippet);
        _editor.CaretIndex = start + snippet.Length;
        _editor.Focus();
    }

    private void InsertAtLineStart(string prefix)
    {
        var start = _editor.SelectionStart;
        var insertion = start == 0 || _editor.Text[start - 1] == '\n' ? prefix : "\n" + prefix;
        InsertSnippet(insertion);
    }

    private void WrapSelection(string left, string right, string fallback)
    {
        var start = _editor.SelectionStart;
        var length = _editor.SelectionLength;
        var selected = length > 0 ? _editor.Text.Substring(start, length) : fallback;
        var wrapped = left + selected + right;
        _editor.Text = _editor.Text.Remove(start, length).Insert(start, wrapped);
        _editor.SelectionStart = start + left.Length;
        _editor.SelectionLength = selected.Length;
        _editor.Focus();
    }

    private Button CreateToolButton(string text, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            FontSize = 11.5,
            Padding = new Thickness(6, 3, 6, 3),
            Margin = new Thickness(0, 0, 4, 2),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0)
        };
        btn.SetResourceReference(Control.BackgroundProperty, "WarmResult");
        btn.SetResourceReference(Control.ForegroundProperty, "WarmMuted");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void UpdatePlaceholder() =>
        _placeholder.Visibility = string.IsNullOrEmpty(_editor.Text) ? Visibility.Visible : Visibility.Collapsed;
}
