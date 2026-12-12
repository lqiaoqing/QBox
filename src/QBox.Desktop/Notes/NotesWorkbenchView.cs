using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// 工作台「速记」完整视图：左侧视图与标签聚合栏，右侧搜索栏、顶部发卡框、卡片流与批量合并。
/// </summary>
internal sealed class NotesWorkbenchView : UserControl
{
    private readonly NotesService _service;
    private readonly Action _openQuickWindow;
    private readonly string _hotkeyDisplay;
    private readonly StackPanel _filterRail;
    private readonly StackPanel _tagRail;
    private readonly TextBox _searchBox;
    private readonly NoteComposerControl _composer;
    private readonly StackPanel _cardList;
    private readonly Button _batchButton;
    private readonly Button _mergeButton;
    private readonly TextBlock _statusText;
    private readonly HashSet<string> _selectedIds = new(StringComparer.Ordinal);
    private NoteFilterKind _filter = NoteFilterKind.All;
    private string? _selectedTag;
    private bool _batchMode;

    public NotesWorkbenchView(NotesService service, string hotkeyDisplay, Action openQuickWindow)
    {
        _service = service;
        _hotkeyDisplay = hotkeyDisplay;
        _openQuickWindow = openQuickWindow;

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(188) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 左侧视图与标签栏
        var leftBorder = new Border { BorderThickness = new Thickness(0, 0, 1, 0), Padding = new Thickness(12, 14, 10, 12) };
        leftBorder.SetResourceReference(Border.BackgroundProperty, "WarmCanvas");
        leftBorder.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var leftDock = new DockPanel { LastChildFill = true };
        var openFolderBtn = new Button
        {
            Content = "打开本地 .md 目录",
            FontSize = 12,
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 10, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(1)
        };
        openFolderBtn.SetResourceReference(Control.BackgroundProperty, "WarmSurface");
        openFolderBtn.SetResourceReference(Control.ForegroundProperty, "WarmMuted");
        openFolderBtn.SetResourceReference(Control.BorderBrushProperty, "WarmBorder");
        openFolderBtn.Click += (_, _) => _service.OpenStorageDirectory();
        DockPanel.SetDock(openFolderBtn, Dock.Bottom);
        leftDock.Children.Add(openFolderBtn);

        var leftScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var leftStack = new StackPanel();

        var viewHeader = CreateSectionHeading("视图");
        leftStack.Children.Add(viewHeader);
        _filterRail = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        leftStack.Children.Add(_filterRail);

        var tagHeader = CreateSectionHeading("# 标签");
        leftStack.Children.Add(tagHeader);
        _tagRail = new StackPanel();
        leftStack.Children.Add(_tagRail);

        leftScroll.Content = leftStack;
        leftDock.Children.Add(leftScroll);
        leftBorder.Child = leftDock;
        Grid.SetColumn(leftBorder, 0);
        root.Children.Add(leftBorder);

        // 右侧主内容区
        var rightDock = new DockPanel { LastChildFill = true };
        rightDock.SetResourceReference(Panel.BackgroundProperty, "WarmCanvas");

        // 顶部搜索与批量工具条
        var topBar = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(18, 11, 18, 11) };
        topBar.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        var topDock = new DockPanel { LastChildFill = true };

        var rightTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _batchButton = CardMarkdownRenderer.CreateMiniActionButton("批量合并", ToggleBatchMode);
        _batchButton.Padding = new Thickness(10, 5, 10, 5);
        _mergeButton = CardMarkdownRenderer.CreateMiniActionButton("合并已选 (0)", MergeSelected, accent: true);
        _mergeButton.Padding = new Thickness(10, 5, 10, 5);
        _mergeButton.Visibility = Visibility.Collapsed;
        var quickBtn = CardMarkdownRenderer.CreateMiniActionButton($"快捷浮窗 · {_hotkeyDisplay}", () => _openQuickWindow());
        quickBtn.Padding = new Thickness(10, 5, 10, 5);
        rightTools.Children.Add(_batchButton);
        rightTools.Children.Add(_mergeButton);
        rightTools.Children.Add(quickBtn);
        DockPanel.SetDock(rightTools, Dock.Right);
        topDock.Children.Add(rightTools);

        var searchBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 12, 0),
            MaxWidth = 380,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        searchBorder.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        searchBorder.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        _searchBox = new TextBox
        {
            Width = 300,
            BorderThickness = new Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent,
            FontSize = 13,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "搜索卡片正文、#标签或拼音"
        };
        _searchBox.SetResourceReference(Control.ForegroundProperty, "WarmInk");
        _searchBox.TextChanged += (_, _) => RefreshCardsOnly();
        searchBorder.Child = _searchBox;
        topDock.Children.Add(searchBorder);

        topBar.Child = topDock;
        DockPanel.SetDock(topBar, Dock.Top);
        rightDock.Children.Add(topBar);

        // 底部轻状态提示条
        _statusText = new TextBlock
        {
            FontSize = 11.5,
            Margin = new Thickness(18, 4, 18, 6),
            Visibility = Visibility.Collapsed
        };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        DockPanel.SetDock(_statusText, Dock.Bottom);
        rightDock.Children.Add(_statusText);

        // 主滚动区：顶部发卡框 + 卡片流
        var mainScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(18, 14, 18, 16) };
        var mainStack = new StackPanel();

        _composer = new NoteComposerControl(_service, compact: false) { Margin = new Thickness(0, 0, 0, 14) };
        _composer.SubmittedNotice += ShowStatus;
        mainStack.Children.Add(_composer);

        _cardList = new StackPanel();
        mainStack.Children.Add(_cardList);

        mainScroll.Content = mainStack;
        rightDock.Children.Add(mainScroll);

        Grid.SetColumn(rightDock, 1);
        root.Children.Add(rightDock);
        Content = root;

        _composer.LoadDraft();
        _service.Changed += RefreshAll;
        RefreshAll();
        if (!string.IsNullOrEmpty(_service.LoadWarning))
            ShowStatus(_service.LoadWarning);
    }

    public void Detach() => _service.Changed -= RefreshAll;

    private void RefreshAll()
    {
        RebuildRails();
        RefreshCardsOnly();
    }

    private void RebuildRails()
    {
        var stats = _service.GetStats();
        _filterRail.Children.Clear();
        (NoteFilterKind Kind, string Label, int Count)[] items =
        [
            (NoteFilterKind.All, "全部卡片", stats.All),
            (NoteFilterKind.Inbox, "收集箱", stats.Inbox),
            (NoteFilterKind.Pinned, "已置顶", stats.Pinned),
            (NoteFilterKind.Todo, "未完成待办", stats.Todo),
            (NoteFilterKind.Image, "含图片", stats.Image),
            (NoteFilterKind.Code, "含代码块", stats.Code),
            (NoteFilterKind.Archived, "已归档", stats.Archived)
        ];

        foreach (var item in items)
        {
            var isSelected = _selectedTag == null && _filter == item.Kind;
            var currentKind = item.Kind;
            _filterRail.Children.Add(CreateRailButton(item.Label, item.Count, isSelected, () =>
            {
                _filter = currentKind;
                _selectedTag = null;
                RefreshAll();
            }));
        }

        _tagRail.Children.Clear();
        var tags = _service.GetTagCounts();
        if (tags.Length == 0)
        {
            var empty = new TextBlock { Text = "在正文输入 #标签 自动聚合", FontSize = 11.5, Margin = new Thickness(8, 2, 4, 2), TextWrapping = TextWrapping.Wrap };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            _tagRail.Children.Add(empty);
            return;
        }

        foreach (var tag in tags)
        {
            var currentTag = tag.Tag;
            var isSelected = string.Equals(_selectedTag, currentTag, StringComparison.OrdinalIgnoreCase);
            _tagRail.Children.Add(CreateRailButton("# " + currentTag, tag.Count, isSelected, () =>
            {
                _selectedTag = isSelected ? null : currentTag;
                _filter = NoteFilterKind.All;
                RefreshAll();
            }));
        }
    }

    private void RefreshCardsOnly()
    {
        var cards = _service.Query(new NoteQuery(_searchBox.Text, _filter, _selectedTag));
        _cardList.Children.Clear();

        if (cards.Length == 0)
        {
            var empty = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(_searchBox.Text) ? "这里还没有速记卡片，直接在上方输入框写点什么吧。" : "没有匹配到相关卡片。",
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 32, 0, 20)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            _cardList.Children.Add(empty);
            UpdateMergeButton();
            return;
        }

        foreach (var card in cards)
        {
            var selected = _selectedIds.Contains(card.Id);
            _cardList.Children.Add(new NoteCardControl(
                card,
                _service,
                showPasteBack: false,
                batchMode: _batchMode,
                isSelected: selected,
                onSelectChanged: (c, isChecked) =>
                {
                    if (isChecked) _selectedIds.Add(c.Id); else _selectedIds.Remove(c.Id);
                    UpdateMergeButton();
                    RefreshCardsOnly();
                },
                onEdit: c => _composer.BeginEdit(c),
                onPasteBack: null,
                onSelectTag: tag =>
                {
                    _selectedTag = string.Equals(_selectedTag, tag, StringComparison.OrdinalIgnoreCase) ? null : tag;
                    _filter = NoteFilterKind.All;
                    RefreshAll();
                },
                onNotify: ShowStatus));
        }

        UpdateMergeButton();
    }

    private void ToggleBatchMode()
    {
        _batchMode = !_batchMode;
        _selectedIds.Clear();
        _batchButton.Content = _batchMode ? "退出批量" : "批量合并";
        _mergeButton.Visibility = _batchMode ? Visibility.Visible : Visibility.Collapsed;
        RefreshCardsOnly();
    }

    private void MergeSelected()
    {
        if (_selectedIds.Count < 2)
        {
            ShowStatus("请至少勾选 2 张卡片进行合并");
            return;
        }
        var count = _selectedIds.Count;
        _service.MergeCards(_selectedIds.ToArray(), archiveOriginals: true);
        _selectedIds.Clear();
        _batchMode = false;
        _batchButton.Content = "批量合并";
        _mergeButton.Visibility = Visibility.Collapsed;
        ShowStatus($"已将 {count} 张碎片卡片合并为 1 张，原卡片已归档");
    }

    private void UpdateMergeButton()
    {
        _mergeButton.Content = $"合并已选 ({_selectedIds.Count})";
        _mergeButton.IsEnabled = _selectedIds.Count >= 2;
        _mergeButton.Opacity = _selectedIds.Count >= 2 ? 1.0 : 0.5;
    }

    private void ShowStatus(string message)
    {
        _statusText.Text = message;
        _statusText.Visibility = Visibility.Visible;
    }

    private static TextBlock CreateSectionHeading(string text)
    {
        var tb = new TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 0, 0, 6) };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        return tb;
    }

    private static Button CreateRailButton(string label, int count, bool isSelected, Action onClick)
    {
        var dock = new DockPanel { LastChildFill = true };
        var countText = new TextBlock { Text = count.ToString(), FontSize = 11.5, Opacity = 0.72, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(countText, Dock.Right);
        dock.Children.Add(countText);
        dock.Children.Add(new TextBlock { Text = label, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });

        var button = new Button
        {
            Content = dock,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(9, 6, 9, 6),
            Margin = new Thickness(0, 0, 0, 2),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0),
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal
        };
        if (isSelected)
        {
            button.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
            button.SetResourceReference(Control.ForegroundProperty, "WarmSelectedText");
        }
        else
        {
            button.Background = System.Windows.Media.Brushes.Transparent;
            button.SetResourceReference(Control.ForegroundProperty, "WarmInk");
        }
        button.Click += (_, _) => onClick();
        return button;
    }
}
