using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// 工作台「速记」完整视图：左对齐侧栏（含可折叠 flomo 风格标签区、搜索筛选与排序）、固定顶部发卡框、虚拟化卡片流与原位裁剪编辑。
/// </summary>
internal sealed class NotesWorkbenchView : UserControl
{
    private enum TagSortMode
    {
        CountDesc,
        NameAsc
    }

    private sealed record CardListEntry(
        NoteCard? Card,
        bool IsEditing,
        bool IsSelected,
        bool IsTrash,
        bool BatchMode,
        Func<CardListEntry, UIElement> Materializer,
        string? EmptyMessage = null,
        int LoadMoreRemaining = 0);

    private sealed class NoteCardSlot : ContentControl
    {
        public NoteCardSlot()
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            Focusable = false;
            DataContextChanged += (_, e) =>
                Content = e.NewValue is CardListEntry entry ? entry.Materializer(entry) : null;
        }
    }

    private readonly NotesService _service;
    private readonly Action _openQuickWindow;
    private readonly Action<bool>? _onSidebarCollapsedChanged;
    private readonly ColumnDefinition _sidebarColumn;
    private readonly Border _sidebarBorder;
    private readonly Button _sidebarCollapseButton;
    private readonly Button _sidebarExpandButton;
    private readonly Border _filterBanner;
    private readonly TextBlock _filterBannerText;
    private bool _sidebarCollapsed;
    private readonly StackPanel _filterRail;
    private readonly StackPanel _tagRail;
    private readonly TextBlock _tagCountText;
    private readonly System.Windows.Shapes.Path _tagChevronPath;
    private readonly Border _tagSearchBorder;
    private readonly TextBox _tagSearchBox;
    private readonly Button _tagSearchToggleBtn;
    private readonly TextBox _searchBox;
    private readonly Button _syncBadgeButton;
    private readonly ComboBox _sortCombo;
    private readonly Grid _bodyGrid;
    private readonly Border _composerWrap;
    private readonly NoteComposerControl _composer;
    private readonly RowDefinition _composerRow;
    private readonly RowDefinition _cardsRow;
    private readonly ItemsControl _cardItems;
    private readonly ObservableCollection<CardListEntry> _cardEntries = [];
    private NoteScrollViewer? _cardScroll;
    private NoteComposerControl? _inlineEditor;
    private bool _focusEdit;
    private readonly Button _batchButton;
    private readonly Border _batchBar;
    private readonly ComboBox _selectByTagCombo;
    private readonly Button _mergeButton;
    private readonly Border _trashBar;
    private readonly TextBlock _statusText;
    private readonly HashSet<string> _selectedIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedCardIds = new(StringComparer.Ordinal);
    private NoteFilterKind _filter = NoteFilterKind.All;
    private NoteSortKind _sort = NoteSortKind.UpdatedDesc;
    private TagSortMode _tagSort = TagSortMode.CountDesc;
    private bool _tagsExpanded = true;
    private bool _tagSearchVisible;
    private string _tagFilterText = "";
    private string? _selectedTag;
    private string? _editingCardId;
    private int _visibleLimit = 50;
    private bool _batchMode;
    private bool _updatingTagCombo;

    public NotesWorkbenchView(NotesService service, string hotkeyDisplay, Action openQuickWindow,
        bool sidebarCollapsed = false, Action<bool>? onSidebarCollapsedChanged = null)
    {
        _service = service;
        _openQuickWindow = openQuickWindow;
        _sidebarCollapsed = sidebarCollapsed;
        _onSidebarCollapsedChanged = onSidebarCollapsedChanged;

        var root = new Grid();
        _sidebarColumn = new ColumnDefinition { Width = new GridLength(sidebarCollapsed ? 0 : 200) };
        root.ColumnDefinitions.Add(_sidebarColumn);
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 左侧视图与标签栏（严格左对齐）
        var leftBorder = new Border { BorderThickness = new Thickness(0, 0, 1, 0), Padding = new Thickness(12, 14, 10, 12), Visibility = sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible };
        _sidebarBorder = leftBorder;
        leftBorder.SetResourceReference(Border.BackgroundProperty, "WarmCanvas");
        leftBorder.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var leftDock = new DockPanel { LastChildFill = true };
        var openFolderBtn = NotesThemeHelpers.CreatePillButton("打开本地 .md 目录", () => _service.OpenStorageDirectory(), cornerRadius: 7);
        openFolderBtn.Margin = new Thickness(0, 10, 0, 0);
        openFolderBtn.Padding = new Thickness(10, 6, 10, 6);
        openFolderBtn.Template = NotesThemeHelpers.CreateFlatButtonTemplate(7, HorizontalAlignment.Left);
        openFolderBtn.SetResourceReference(Control.ForegroundProperty, "WarmMuted");
        DockPanel.SetDock(openFolderBtn, Dock.Bottom);
        leftDock.Children.Add(openFolderBtn);

        var leftScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var leftStack = new StackPanel();
        // 折叠按钮与「视图」标题同一行，位于侧栏右侧。
        var viewHeader = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 6) };
        _sidebarCollapseButton = NotesThemeHelpers.CreateIconButton(
            NotesThemeHelpers.SidebarGlyph,
            null,
            "收起侧栏",
            ToggleSidebar,
            size: 22,
            focusable: false,
            glyphSize: 13,
            glyphThickness: 1.45);
        _sidebarCollapseButton.Margin = new Thickness(0);
        _sidebarCollapseButton.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(_sidebarCollapseButton, Dock.Right);
        viewHeader.Children.Add(_sidebarCollapseButton);
        var viewHeading = CreateSectionHeading("视图");
        viewHeading.Margin = new Thickness(9, 0, 0, 0);
        viewHeading.VerticalAlignment = VerticalAlignment.Center;
        viewHeader.Children.Add(viewHeading);
        leftStack.Children.Add(viewHeader);
        _filterRail = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        leftStack.Children.Add(_filterRail);

        // flomo 风格标签头：左侧「全部标签 (总数) ▾」可折叠，右侧筛选与排序
        var tagHeader = new DockPanel { LastChildFill = true, Margin = new Thickness(6, 0, 2, 5) };
        var tagTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        _tagSearchToggleBtn = NotesThemeHelpers.CreateIconButton(
            NotesThemeHelpers.SearchGlyph,
            null,
            "筛选标签",
            ToggleTagSearch,
            size: 22,
            focusable: false,
            glyphSize: 12,
            glyphThickness: 1.45);
        _tagSearchToggleBtn.Margin = new Thickness(0, 0, 2, 0);
        tagTools.Children.Add(_tagSearchToggleBtn);

        var tagSortBtn = new Button
        {
            Content = "排序",
            FontSize = 11.5,
            Padding = new Thickness(5, 2, 5, 2),
            Cursor = Cursors.Hand,
            Focusable = false,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "切换标签排序方式",
            Template = NotesThemeHelpers.CreateFlatButtonTemplate(5)
        };
        tagSortBtn.SetResourceReference(Control.ForegroundProperty, "WarmMuted");
        tagSortBtn.Click += (_, _) => OpenTagSortMenu(tagSortBtn);
        tagTools.Children.Add(tagSortBtn);

        DockPanel.SetDock(tagTools, Dock.Right);
        tagHeader.Children.Add(tagTools);

        var tagTitlePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var tagTitleText = new TextBlock { Text = "全部标签", FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        tagTitleText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        tagTitlePanel.Children.Add(tagTitleText);

        _tagCountText = new TextBlock
        {
            Text = "(0)",
            FontSize = 11,
            Opacity = 0.72,
            Margin = new Thickness(3, 0, 3, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _tagCountText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        tagTitlePanel.Children.Add(_tagCountText);

        _tagChevronPath = NotesThemeHelpers.CreateGlyph(NotesThemeHelpers.ChevronDownGlyph, 10.5, "WarmMuted", 1.5);
        _tagChevronPath.Margin = new Thickness(1, 1, 0, 0);
        tagTitlePanel.Children.Add(_tagChevronPath);

        var tagToggleBtn = new Button
        {
            Content = tagTitlePanel,
            Padding = new Thickness(3, 2, 4, 2),
            Cursor = Cursors.Hand,
            Focusable = false,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "点击展开或收起全部标签",
            Template = NotesThemeHelpers.CreateFlatButtonTemplate(5, HorizontalAlignment.Left)
        };
        tagToggleBtn.Click += (_, _) => ToggleTagsExpanded();
        tagHeader.Children.Add(tagToggleBtn);
        leftStack.Children.Add(tagHeader);

        // 可展开的紧凑标签筛选框
        var (tagSearchBorder, tagSearchInput) = NotesThemeHelpers.CreateSearchBox("筛选标签...", text =>
        {
            _tagFilterText = text.Trim();
            RebuildTagList();
        }, fontSize: 11.5, height: 26);
        tagSearchBorder.Margin = new Thickness(6, 0, 4, 6);
        tagSearchBorder.Visibility = Visibility.Collapsed;
        tagSearchInput.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                tagSearchInput.Text = "";
                _tagFilterText = "";
                _tagSearchVisible = false;
                UpdateTagSectionVisibility();
                RebuildTagList();
            }
        };
        _tagSearchBorder = tagSearchBorder;
        _tagSearchBox = tagSearchInput;
        leftStack.Children.Add(_tagSearchBorder);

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

        // 顶栏：搜索框 + 排序 + 批量管理 + 快捷浮窗
        var topBar = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(18, 10, 18, 10) };
        topBar.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        var topDock = new DockPanel { LastChildFill = true };

        var rightTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _syncBadgeButton = NotesThemeHelpers.CreatePillButton("", () =>
        {
            // 2.1.8: 状态按钮直接复用统一同步入口，不跳转页面、不重置窗口或抢输入焦点。
            _ = _service.RunConfiguredSyncAsync(System.Threading.CancellationToken.None);
        }, cornerRadius: 6);
        _syncBadgeButton.Focusable = false;
        _syncBadgeButton.FontSize = 11.5;
        _syncBadgeButton.Padding = new Thickness(8, 3, 8, 3);
        _syncBadgeButton.Margin = new Thickness(0, 0, 6, 0);
        _syncBadgeButton.Visibility = Visibility.Collapsed;
        rightTools.Children.Add(_syncBadgeButton);
        _sortCombo = new ComboBox
        {
            Width = 114,
            FontSize = 12,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ItemsSource = new[] { "最近编辑", "最近创建", "最早创建", "字数最多" },
            SelectedIndex = 0
        };
        _sortCombo.Style = (Style)Application.Current.FindResource("WarmComboBox");
        _sortCombo.SelectionChanged += (_, _) =>
        {
            _sort = _sortCombo.SelectedIndex switch
            {
                1 => NoteSortKind.CreatedDesc,
                2 => NoteSortKind.CreatedAsc,
                3 => NoteSortKind.WordCountDesc,
                _ => NoteSortKind.UpdatedDesc
            };
            RefreshCardsOnly();
        };
        rightTools.Children.Add(_sortCombo);

        _batchButton = NotesThemeHelpers.CreatePillButton("批量管理", ToggleBatchMode);
        rightTools.Children.Add(_batchButton);

        var quickBtn = NotesThemeHelpers.CreatePillButton($"浮窗 · {hotkeyDisplay}", () => _openQuickWindow());
        quickBtn.Margin = new Thickness(0);
        quickBtn.SetResourceReference(Control.ForegroundProperty, "WarmMuted");
        rightTools.Children.Add(quickBtn);

        DockPanel.SetDock(rightTools, Dock.Right);
        topDock.Children.Add(rightTools);

        // 侧栏收起后原折叠按钮随侧栏隐藏，在搜索框左侧显示展开按钮。
        _sidebarExpandButton = NotesThemeHelpers.CreateIconButton(
            NotesThemeHelpers.SidebarGlyph,
            null,
            "展开侧栏",
            ToggleSidebar,
            size: 28,
            focusable: false,
            glyphSize: 14,
            glyphThickness: 1.45);
        _sidebarExpandButton.Margin = new Thickness(0, 0, 8, 0);
        _sidebarExpandButton.Visibility = sidebarCollapsed ? Visibility.Visible : Visibility.Collapsed;
        topDock.Children.Add(_sidebarExpandButton);

        var (searchBorder, searchInput) = NotesThemeHelpers.CreateSearchBox("搜索笔记、#标签或拼音... (Ctrl+F)", _ =>
        {
            _visibleLimit = 50;
            RefreshCardsOnly(preserveScroll: false);
        }, fontSize: 12.5, height: 30);
        searchBorder.MaxWidth = 360;
        searchBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
        searchBorder.Margin = new Thickness(0, 0, 12, 0);
        _searchBox = searchInput;
        topDock.Children.Add(searchBorder);

        topBar.Child = topDock;
        DockPanel.SetDock(topBar, Dock.Top);
        rightDock.Children.Add(topBar);

        // 侧栏收起且处于非默认筛选时，在顶部显示筛选名称与清除入口。
        _filterBanner = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(18, 6, 18, 6), Visibility = Visibility.Collapsed };
        _filterBanner.SetResourceReference(Border.BackgroundProperty, "WarmResult");
        _filterBanner.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        var filterBannerDock = new DockPanel { LastChildFill = true };
        var clearFilterBtn = NotesThemeHelpers.CreatePillButton("清除筛选", ClearNonDefaultFilter, cornerRadius: 6);
        clearFilterBtn.FontSize = 11.5;
        clearFilterBtn.Padding = new Thickness(8, 2.5, 8, 2.5);
        clearFilterBtn.Margin = new Thickness(0);
        DockPanel.SetDock(clearFilterBtn, Dock.Right);
        filterBannerDock.Children.Add(clearFilterBtn);
        _filterBannerText = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        _filterBannerText.SetResourceReference(TextBlock.ForegroundProperty, "WarmSelectedText");
        filterBannerDock.Children.Add(_filterBannerText);
        _filterBanner.Child = filterBannerDock;
        DockPanel.SetDock(_filterBanner, Dock.Top);
        rightDock.Children.Add(_filterBanner);

        // 批量管理操作条
        _batchBar = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(18, 7, 18, 7), Visibility = Visibility.Collapsed };
        _batchBar.SetResourceReference(Border.BackgroundProperty, "WarmShell");
        _batchBar.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        var batchDock = new DockPanel { LastChildFill = true };

        var batchRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _mergeButton = NotesThemeHelpers.CreatePillButton("合并已选 (0)", MergeSelected, primary: true);
        var trashBatchBtn = NotesThemeHelpers.CreatePillButton("移入回收站", MoveSelectedToTrash, danger: true);
        trashBatchBtn.Margin = new Thickness(0);
        batchRight.Children.Add(_mergeButton);
        batchRight.Children.Add(trashBatchBtn);
        DockPanel.SetDock(batchRight, Dock.Right);
        batchDock.Children.Add(batchRight);

        var batchLeft = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        batchLeft.Children.Add(NotesThemeHelpers.CreatePillButton("全选当前", SelectAllVisible));
        batchLeft.Children.Add(NotesThemeHelpers.CreatePillButton("取消全选", ClearSelection));

        _selectByTagCombo = new ComboBox { Width = 138, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        _selectByTagCombo.Style = (Style)Application.Current.FindResource("WarmComboBox");
        _selectByTagCombo.SelectionChanged += OnSelectByTagChanged;
        batchLeft.Children.Add(_selectByTagCombo);

        batchDock.Children.Add(batchLeft);
        _batchBar.Child = batchDock;
        DockPanel.SetDock(_batchBar, Dock.Top);
        rightDock.Children.Add(_batchBar);

        // 回收站提示条
        _trashBar = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(18, 8, 18, 8), Visibility = Visibility.Collapsed };
        _trashBar.SetResourceReference(Border.BackgroundProperty, "WarmShell");
        _trashBar.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        var trashDock = new DockPanel { LastChildFill = true };
        var emptyTrashBtn = NotesThemeHelpers.CreatePillButton("清空回收站", EmptyTrash, danger: true);
        emptyTrashBtn.Margin = new Thickness(0);
        DockPanel.SetDock(emptyTrashBtn, Dock.Right);
        trashDock.Children.Add(emptyTrashBtn);
        var trashHint = new TextBlock
        {
            Text = "回收站中的卡片不参与常规检索与标签统计，可随时恢复或彻底删除。",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        trashHint.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        trashDock.Children.Add(trashHint);
        _trashBar.Child = trashDock;
        DockPanel.SetDock(_trashBar, Dock.Top);
        rightDock.Children.Add(_trashBar);

        // 底部轻状态条
        _service.SyncStatusChanged += UpdateCompactSyncBadge;
        Unloaded += (_, _) => _service.SyncStatusChanged -= UpdateCompactSyncBadge;
        UpdateCompactSyncBadge(_service.SyncStatus);

        _statusText = new TextBlock { FontSize = 11.5, Margin = new Thickness(18, 4, 18, 6), Visibility = Visibility.Collapsed };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        DockPanel.SetDock(_statusText, Dock.Bottom);
        rightDock.Children.Add(_statusText);

        // 主内容区使用两行 Grid：常规态顶部发卡框自适应、下方卡片流滚动；长文专注展开时发卡框铺满整个右侧区域。
        _bodyGrid = new Grid();
        _composerRow = new RowDefinition { Height = GridLength.Auto };
        _cardsRow = new RowDefinition { Height = new GridLength(1, GridUnitType.Star) };
        _bodyGrid.RowDefinitions.Add(_composerRow);
        _bodyGrid.RowDefinitions.Add(_cardsRow);

        _composerWrap = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 12, 18, 12)
        };
        _composerWrap.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        _composer = new NoteComposerControl(_service, compact: false);
        _composer.SearchRequested += () => { _searchBox.Focus(); _searchBox.SelectAll(); };
        _composer.SubmittedNotice += ShowStatus;
        _composer.ExpandToggled += OnComposerExpandToggled;
        _composerWrap.Child = _composer;
        Grid.SetRow(_composerWrap, 0);
        _bodyGrid.Children.Add(_composerWrap);

        // 虚拟化卡片流：绑定持久 ObservableCollection，原位编辑仅替换单条槽位，彻底消除重设 ItemsSource 导致的滚动乱跳。
        _cardItems = BuildVirtualizedCardItemsControl();
        _cardItems.ItemsSource = _cardEntries;
        _cardItems.Loaded += (_, _) => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () =>
        {
            if (_inlineEditor != null || !IsVisible || !_cardEntries.Any(e => e.Card != null)) return;
            // 仅在打开有卡片的速记页后预热一个浏览器，首次编辑不用等待页面导航。
            var editor = GetInlineEditor();
            // Hidden 仍参与布局，Collapsed 会让 WebView2 等到首次点击才创建 HWND。
            editor.Visibility = Visibility.Hidden;
            Grid.SetRow(editor, 1);
            _bodyGrid.Children.Add(editor);
        });
        Grid.SetRow(_cardItems, 1);
        _bodyGrid.Children.Add(_cardItems);

        rightDock.Children.Add(_bodyGrid);

        Grid.SetColumn(rightDock, 1);
        root.Children.Add(rightDock);
        Content = root;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                e.Handled = true;
                _searchBox.Focus();
                _searchBox.SelectAll();
            }
        };

        _composer.LoadDraft();
        _service.Changed += RefreshAll;
        RefreshAll();
        if (!string.IsNullOrEmpty(_service.LoadWarning))
            ShowStatus(_service.LoadWarning);
    }

    public void Detach()
    {
        _service.Changed -= RefreshAll;
        _inlineEditor?.Detach();
        _composer.Detach();
        _service.FlushDraft();
    }

    private ItemsControl BuildVirtualizedCardItemsControl()
    {
        var scrollFactory = new FrameworkElementFactory(typeof(NoteScrollViewer), "PART_ScrollViewer");
        scrollFactory.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        scrollFactory.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        scrollFactory.SetValue(ScrollViewer.CanContentScrollProperty, true);
        scrollFactory.SetValue(Control.PaddingProperty, new Thickness(18, 12, 18, 16));
        scrollFactory.SetValue(FrameworkElement.FocusableProperty, false);

        var presenterFactory = new FrameworkElementFactory(typeof(ItemsPresenter));
        scrollFactory.AppendChild(presenterFactory);

        var template = new ControlTemplate(typeof(ItemsControl)) { VisualTree = scrollFactory };
        var panelFactory = new FrameworkElementFactory(typeof(VirtualizingStackPanel));
        var slotFactory = new FrameworkElementFactory(typeof(NoteCardSlot));

        var itemsControl = new ItemsControl
        {
            Template = template,
            ItemsPanel = new ItemsPanelTemplate(panelFactory),
            ItemTemplate = new DataTemplate { VisualTree = slotFactory },
            Focusable = false
        };
        VirtualizingPanel.SetIsVirtualizing(itemsControl, true);
        VirtualizingPanel.SetVirtualizationMode(itemsControl, VirtualizationMode.Standard);
        VirtualizingPanel.SetScrollUnit(itemsControl, ScrollUnit.Pixel);
        VirtualizingPanel.SetCacheLength(itemsControl, new VirtualizationCacheLength(1, 1));
        VirtualizingPanel.SetCacheLengthUnit(itemsControl, VirtualizationCacheLengthUnit.Page);
        ScrollViewer.SetCanContentScroll(itemsControl, true);

        itemsControl.Loaded += (_, _) =>
        {
            _cardScroll ??= FindDescendant<NoteScrollViewer>(itemsControl);
        };
        return itemsControl;
    }

    private void OnComposerExpandToggled(bool expanded)
    {
        if (expanded)
        {
            _composerRow.Height = new GridLength(1, GridUnitType.Star);
            _cardsRow.Height = new GridLength(0);
            _cardItems.Visibility = Visibility.Collapsed;
            _composerWrap.BorderThickness = new Thickness(0);
        }
        else
        {
            _composerRow.Height = GridLength.Auto;
            _cardsRow.Height = new GridLength(1, GridUnitType.Star);
            _cardItems.Visibility = Visibility.Visible;
            _composerWrap.BorderThickness = new Thickness(0, 0, 0, 1);
        }
    }

    private void SetEditingCardInPlace(string? nextEditingId)
    {
        _focusEdit = nextEditingId != null;
        var prevId = _editingCardId;
        _editingCardId = nextEditingId;
        // 仅原地替换旧编辑槽位与新编辑槽位，不重置 ItemsSource，彻底保持当前滚动位置不乱跳。
        for (var i = 0; i < _cardEntries.Count; i++)
        {
            var item = _cardEntries[i];
            if (item.Card == null) continue;
            var wasEditing = item.IsEditing || (prevId != null && string.Equals(item.Card.Id, prevId, StringComparison.Ordinal));
            var nowEditing = nextEditingId != null && string.Equals(item.Card.Id, nextEditingId, StringComparison.Ordinal);
            if (wasEditing || nowEditing)
            {
                _cardEntries[i] = item with { IsEditing = nowEditing && !item.IsTrash };
            }
        }
    }

    private NoteComposerControl GetInlineEditor()
    {
        if (_inlineEditor != null) return _inlineEditor;
        _inlineEditor = new NoteComposerControl(_service, compact: false, inlineEdit: true,
            onCancelInline: () => SetEditingCardInPlace(null), onSavedInline: () => _editingCardId = null)
        { Margin = new Thickness(0, 0, 0, 12) };
        _inlineEditor.SubmittedNotice += ShowStatus;
        _inlineEditor.SearchRequested += () => { _searchBox.Focus(); _searchBox.SelectAll(); };
        return _inlineEditor;
    }

    private UIElement MaterializeCardEntry(CardListEntry entry)
    {
        if (!string.IsNullOrEmpty(entry.EmptyMessage))
        {
            var empty = new TextBlock
            {
                Text = entry.EmptyMessage,
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 36, 0, 20)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            return empty;
        }

        if (entry.LoadMoreRemaining > 0)
        {
            var moreBtn = NotesThemeHelpers.CreatePillButton($"加载更多（还有 {entry.LoadMoreRemaining} 张）", () =>
            {
                _visibleLimit += 50;
                RefreshCardsOnly();
            }, cornerRadius: 8);
            moreBtn.HorizontalAlignment = HorizontalAlignment.Center;
            moreBtn.Margin = new Thickness(0, 4, 0, 12);
            return moreBtn;
        }

        var card = entry.Card!;
        if (entry.IsEditing && !entry.IsTrash)
        {
            var inlineEditor = GetInlineEditor();
            if (inlineEditor.Parent == _bodyGrid) _bodyGrid.Children.Remove(inlineEditor);
            inlineEditor.Visibility = Visibility.Visible;
            // 新槽位可能先于旧槽位卸载，主动解除旧逻辑父级，保留浏览器与选区。
            if (inlineEditor.Parent is NoteCardSlot old) old.Content = null;
            inlineEditor.LoadCardForEdit(card);
            if (EnsureCardScroll() is { } scroll) inlineEditor.AttachScrollClip(scroll);
            if (_focusEdit)
            {
                _focusEdit = false;
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, inlineEditor.FocusInput);
            }
            return inlineEditor;
        }

        return new NoteCardControl(
            card,
            _service,
            showPasteBack: false,
            batchMode: entry.BatchMode,
            isSelected: entry.IsSelected,
            onSelectChanged: (c, isChecked) =>
            {
                if (isChecked) _selectedIds.Add(c.Id); else _selectedIds.Remove(c.Id);
                UpdateBatchButtons();
                for (var i = 0; i < _cardEntries.Count; i++)
                {
                    if (_cardEntries[i].Card?.Id == c.Id)
                    {
                        _cardEntries[i] = _cardEntries[i] with { IsSelected = isChecked };
                        break;
                    }
                }
            },
            onEdit: c => SetEditingCardInPlace(c.Id),
            onPasteBack: null,
            onSelectTag: tag =>
            {
                _selectedTag = string.Equals(_selectedTag, tag, StringComparison.OrdinalIgnoreCase) ? null : tag;
                _filter = NoteFilterKind.All;
                _editingCardId = null;
                _visibleLimit = 50;
                RefreshAll();
                EnsureCardScroll()?.ScrollToTop();
            },
            onNotify: ShowStatus,
            searchText: _searchBox.Text,
            isExpanded: _expandedCardIds.Contains(card.Id),
            onToggleExpand: (id, exp) =>
            {
                if (exp) _expandedCardIds.Add(id);
                else _expandedCardIds.Remove(id);
            });
    }

    private NoteScrollViewer? EnsureCardScroll() => _cardScroll ??= FindDescendant<NoteScrollViewer>(_cardItems);

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private void ToggleTagsExpanded()
    {
        _tagsExpanded = !_tagsExpanded;
        _tagChevronPath.Data = Geometry.Parse(_tagsExpanded ? NotesThemeHelpers.ChevronDownGlyph : NotesThemeHelpers.ChevronRightGlyph);
        UpdateTagSectionVisibility();
    }

    private void ToggleTagSearch()
    {
        if (!_tagsExpanded)
        {
            _tagsExpanded = true;
            _tagChevronPath.Data = Geometry.Parse(NotesThemeHelpers.ChevronDownGlyph);
        }
        _tagSearchVisible = !_tagSearchVisible;
        if (!_tagSearchVisible && !string.IsNullOrEmpty(_tagFilterText))
        {
            _tagSearchBox.Text = "";
            _tagFilterText = "";
            RebuildTagList();
        }
        UpdateTagSectionVisibility();
        if (_tagSearchVisible)
        {
            _tagSearchBox.Focus();
            _tagSearchBox.SelectAll();
        }
    }

    private void UpdateTagSectionVisibility()
    {
        _tagSearchBorder.Visibility = _tagsExpanded && _tagSearchVisible ? Visibility.Visible : Visibility.Collapsed;
        _tagRail.Visibility = _tagsExpanded ? Visibility.Visible : Visibility.Collapsed;
        if (_tagSearchVisible && _tagsExpanded)
        {
            _tagSearchToggleBtn.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
            _tagSearchToggleBtn.SetResourceReference(Control.ForegroundProperty, "WarmSelectedText");
        }
        else
        {
            _tagSearchToggleBtn.Background = Brushes.Transparent;
            _tagSearchToggleBtn.SetResourceReference(Control.ForegroundProperty, "WarmMuted");
        }
    }

    private void OpenTagSortMenu(Button anchor)
    {
        var entries = new List<NoteMenuEntry>
        {
            new("按卡片数量", _tagSort == TagSortMode.CountDesc ? NotesThemeHelpers.CheckGlyph : null, () =>
            {
                _tagSort = TagSortMode.CountDesc;
                RebuildTagList();
            }),
            new("按名称 A–Z", _tagSort == TagSortMode.NameAsc ? NotesThemeHelpers.CheckGlyph : null, () =>
            {
                _tagSort = TagSortMode.NameAsc;
                RebuildTagList();
            })
        };
        NotesThemeHelpers.ShowIconPopupMenu(anchor, entries, minWidth: 132);
    }

    private void RefreshAll()
    {
        RebuildRails();
        RefreshCardsOnly();
    }

    private void ToggleSidebar()
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        ApplySidebarState();
        _onSidebarCollapsedChanged?.Invoke(_sidebarCollapsed);
    }

    private void ApplySidebarState()
    {
        _sidebarColumn.Width = new GridLength(_sidebarCollapsed ? 0 : 200);
        _sidebarBorder.Visibility = _sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        _sidebarExpandButton.Visibility = _sidebarCollapsed ? Visibility.Visible : Visibility.Collapsed;
        _sidebarCollapseButton.ToolTip = "收起侧栏";
        _sidebarExpandButton.ToolTip = "展开侧栏";
        UpdateFilterBanner();
    }

    private void ClearNonDefaultFilter()
    {
        _filter = NoteFilterKind.All;
        _selectedTag = null;
        _editingCardId = null;
        _visibleLimit = 50;
        RefreshAll();
        EnsureCardScroll()?.ScrollToTop();
    }

    private void UpdateFilterBanner()
    {
        var active = _sidebarCollapsed && (_selectedTag != null || _filter != NoteFilterKind.All);
        _filterBanner.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (!active) return;
        _filterBannerText.Text = _selectedTag != null ? $"当前筛选：#{_selectedTag}" : $"当前筛选：{FilterLabel(_filter)}";
    }

    private static string FilterLabel(NoteFilterKind filter) => filter switch
    {
        NoteFilterKind.Untagged => "无标签",
        NoteFilterKind.Pinned => "已置顶",
        NoteFilterKind.Todo => "未完成待办",
        NoteFilterKind.Image => "含图片",
        NoteFilterKind.Code => "含代码块",
        NoteFilterKind.Archived => "已归档",
        NoteFilterKind.Trash => "回收站",
        _ => "全部卡片"
    };

    private void RebuildRails()
    {
        var stats = _service.GetStats();
        _filterRail.Children.Clear();
        (NoteFilterKind Kind, string Label, int Count)[] items =
        [
            (NoteFilterKind.All, "全部卡片", stats.All),
            (NoteFilterKind.Untagged, "无标签", stats.Untagged),
            (NoteFilterKind.Pinned, "已置顶", stats.Pinned),
            (NoteFilterKind.Todo, "未完成待办", stats.Todo),
            (NoteFilterKind.Image, "含图片", stats.Image),
            (NoteFilterKind.Code, "含代码块", stats.Code),
            (NoteFilterKind.Archived, "已归档", stats.Archived),
            (NoteFilterKind.Trash, "回收站", stats.Trash)
        ];

        foreach (var item in items)
        {
            var isSelected = _selectedTag == null && _filter == item.Kind;
            var currentKind = item.Kind;
            _filterRail.Children.Add(CreateRailButton(item.Label, item.Count, isSelected, () =>
            {
                _filter = currentKind;
                _selectedTag = null;
                _editingCardId = null;
                _visibleLimit = 50;
                if (currentKind == NoteFilterKind.Trash && _batchMode) ToggleBatchMode();
                RefreshAll();
                EnsureCardScroll()?.ScrollToTop();
            }));
        }

        var tags = RebuildTagList();

        _updatingTagCombo = true;
        try
        {
            var options = new List<string> { "按标签全选" };
            foreach (var tag in tags) options.Add($"#{tag.Tag} ({tag.Count})");
            _selectByTagCombo.ItemsSource = options;
            _selectByTagCombo.SelectedIndex = 0;
        }
        finally { _updatingTagCombo = false; }
    }

    private NoteTagCount[] RebuildTagList()
    {
        _tagRail.Children.Clear();
        var allTags = _service.GetTagCounts();
        _tagCountText.Text = $"({allTags.Length})";

        IEnumerable<NoteTagCount> ordered = _tagSort == TagSortMode.NameAsc
            ? allTags.OrderByDescending(t => t.IsPinned).ThenBy(t => t.Tag, StringComparer.OrdinalIgnoreCase)
            : allTags.OrderByDescending(t => t.IsPinned).ThenByDescending(t => t.Count).ThenBy(t => t.Tag, StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(_tagFilterText))
            ordered = ordered.Where(t => t.Tag.Contains(_tagFilterText, StringComparison.OrdinalIgnoreCase));

        var visibleTags = ordered.ToArray();
        if (allTags.Length == 0)
        {
            var empty = new TextBlock { Text = "在正文输入 #标签 自动聚合", FontSize = 11.5, Margin = new Thickness(9, 2, 4, 2), TextWrapping = TextWrapping.Wrap };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            _tagRail.Children.Add(empty);
        }
        else if (visibleTags.Length == 0)
        {
            var empty = new TextBlock { Text = "没有匹配的标签", FontSize = 11.5, Margin = new Thickness(9, 2, 4, 2) };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            _tagRail.Children.Add(empty);
        }
        else
        {
            foreach (var tag in visibleTags)
            {
                var currentTag = tag;
                var isSelected = string.Equals(_selectedTag, currentTag.Tag, StringComparison.OrdinalIgnoreCase);
                _tagRail.Children.Add(CreateTagRailRow(currentTag, isSelected));
            }
        }
        UpdateTagSectionVisibility();
        return allTags;
    }

    private UIElement CreateTagRailRow(NoteTagCount tag, bool isSelected)
    {
        // 锁定行高与右侧槽位尺寸，用 Visibility.Hidden 替代 Collapsed，彻底消除鼠标上下滑过时的排版抖动。
        var rowSurface = new Border
        {
            Height = 32,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 0, 6, 0),
            Margin = new Thickness(0, 0, 0, 2),
            Cursor = Cursors.Hand
        };
        if (isSelected) rowSurface.SetResourceReference(Border.BackgroundProperty, "WarmSelected");
        else rowSurface.Background = Brushes.Transparent;

        var dock = new DockPanel { LastChildFill = true, VerticalAlignment = VerticalAlignment.Center };

        var rightZone = new Grid { Width = 26, Height = 22, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var countText = new TextBlock
        {
            Text = tag.Count.ToString(),
            FontSize = 11.5,
            Opacity = 0.68,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 4, 0)
        };
        var moreBtn = NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.MoreDotsGlyph, null, "管理标签", () => { }, size: 22, glyphSize: 13);
        moreBtn.Margin = new Thickness(0);
        moreBtn.HorizontalAlignment = HorizontalAlignment.Right;
        moreBtn.Visibility = Visibility.Hidden;
        moreBtn.Click += (_, e) =>
        {
            e.Handled = true;
            OpenTagMenu(moreBtn, tag);
        };
        rightZone.Children.Add(countText);
        rightZone.Children.Add(moreBtn);
        DockPanel.SetDock(rightZone, Dock.Right);
        dock.Children.Add(rightZone);

        var labelPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (tag.IsPinned)
        {
            var pinIcon = NotesThemeHelpers.CreateGlyph(NotesThemeHelpers.PinGlyph, 11, "WarmAccent", 1.5);
            pinIcon.Margin = new Thickness(0, 0, 5, 0);
            labelPanel.Children.Add(pinIcon);
        }
        var labelText = new TextBlock
        {
            Text = "# " + tag.Tag,
            FontSize = 13,
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        labelText.SetResourceReference(TextBlock.ForegroundProperty, isSelected ? "WarmSelectedText" : "WarmInk");
        labelPanel.Children.Add(labelText);
        dock.Children.Add(labelPanel);

        rowSurface.Child = dock;
        rowSurface.MouseEnter += (_, _) =>
        {
            if (!isSelected) rowSurface.SetResourceReference(Border.BackgroundProperty, "WarmResult");
            countText.Visibility = Visibility.Hidden;
            moreBtn.Visibility = Visibility.Visible;
        };
        rowSurface.MouseLeave += (_, _) =>
        {
            if (!isSelected) rowSurface.Background = Brushes.Transparent;
            moreBtn.Visibility = Visibility.Hidden;
            countText.Visibility = Visibility.Visible;
        };
        rowSurface.MouseLeftButtonUp += (_, _) =>
        {
            _selectedTag = isSelected ? null : tag.Tag;
            _filter = NoteFilterKind.All;
            _editingCardId = null;
            RefreshAll();
        };
        rowSurface.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            OpenTagMenu(rowSurface, tag);
        };

        return rowSurface;
    }

    private void OpenTagMenu(UIElement anchor, NoteTagCount tag)
    {
        var entries = new List<NoteMenuEntry>
        {
            new(tag.IsPinned ? "取消置顶标签" : "置顶标签", NotesThemeHelpers.PinGlyph, () =>
            {
                var pinned = _service.TogglePinTag(tag.Tag);
                ShowStatus(pinned ? $"已置顶标签 #{tag.Tag}" : $"已取消置顶 #{tag.Tag}");
            }),
            new("重命名标签", NotesThemeHelpers.EditGlyph, () =>
            {
                var owner = Window.GetWindow(this);
                var existingTags = _service.GetTagCounts();
                var nextName = NotesThemeHelpers.ShowTagRenameDialog(owner, tag.Tag, candidate =>
                {
                    if (!string.Equals(candidate, tag.Tag, StringComparison.OrdinalIgnoreCase) &&
                        existingTags.Any(item => string.Equals(item.Tag, candidate, StringComparison.OrdinalIgnoreCase)))
                        return $"已存在同名标签 #{candidate}，请换一个名称。";
                    return null;
                });
                if (string.IsNullOrWhiteSpace(nextName) || string.Equals(nextName, tag.Tag, StringComparison.Ordinal)) return;
                var result = _service.RenameTag(tag.Tag, nextName);
                if (result.Status == TagRenameStatus.Duplicate)
                {
                    ShowStatus($"改名失败：已存在同名标签 #{nextName}");
                    return;
                }
                if (result.Status != TagRenameStatus.Success)
                {
                    ShowStatus("标签改名失败，请检查名称是否合法");
                    return;
                }
                if (string.Equals(_selectedTag, tag.Tag, StringComparison.OrdinalIgnoreCase))
                    _selectedTag = nextName;
                ShowStatus($"已将 #{tag.Tag} 重命名为 #{nextName}（同步更新 {result.UpdatedCards} 张卡片）");
            }),
            new(null, null, null, IsSeparator: true),
            new("仅删除标签", NotesThemeHelpers.TrashGlyph, () =>
            {
                var count = _service.DeleteTag(tag.Tag, moveCardsToTrash: false);
                if (string.Equals(_selectedTag, tag.Tag, StringComparison.OrdinalIgnoreCase)) _selectedTag = null;
                ShowStatus($"已从 {count} 张卡片中移除 #{tag.Tag}（正文已保留）");
            }, Danger: true),
            new($"删除标签和 {tag.Count} 张卡片", NotesThemeHelpers.TrashGlyph, () =>
            {
                var count = _service.DeleteTag(tag.Tag, moveCardsToTrash: true);
                if (string.Equals(_selectedTag, tag.Tag, StringComparison.OrdinalIgnoreCase)) _selectedTag = null;
                ShowStatus($"已将 #{tag.Tag} 下的 {count} 张卡片移入回收站（可随时恢复）");
            }, Danger: true)
        };
        NotesThemeHelpers.ShowIconPopupMenu(anchor, entries, minWidth: 162);
    }

    private void RefreshCardsOnly(bool preserveScroll = true)
    {
        var scroll = EnsureCardScroll();
        var savedOffset = preserveScroll && scroll != null ? scroll.VerticalOffset : 0;
        var isTrash = _filter == NoteFilterKind.Trash && _selectedTag == null;
        if (isTrash && _composer.IsExpanded) _composer.SetExpanded(false);
        _composerWrap.Visibility = isTrash ? Visibility.Collapsed : Visibility.Visible;
        _trashBar.Visibility = isTrash ? Visibility.Visible : Visibility.Collapsed;
        _batchBar.Visibility = _batchMode && !isTrash ? Visibility.Visible : Visibility.Collapsed;

        var cards = _service.Query(new NoteQuery(_searchBox.Text, _filter, _selectedTag, _sort));

        _cardEntries.Clear();
        if (cards.Length == 0)
        {
            var emptyText = isTrash
                ? "回收站是空的。"
                : (string.IsNullOrWhiteSpace(_searchBox.Text) ? "这里还没有速记卡片，在上方输入内容即可存入。" : "没有匹配到相关卡片。");
            _cardEntries.Add(new CardListEntry(null, false, false, isTrash, false, MaterializeCardEntry, EmptyMessage: emptyText));
        }
        else
        {
            var countToShow = Math.Min(cards.Length, _visibleLimit);
            for (var i = 0; i < countToShow; i++)
            {
                var card = cards[i];
                var editing = !isTrash && string.Equals(_editingCardId, card.Id, StringComparison.Ordinal);
                _cardEntries.Add(new CardListEntry(
                    card,
                    IsEditing: editing,
                    IsSelected: _selectedIds.Contains(card.Id),
                    IsTrash: isTrash,
                    BatchMode: _batchMode && !isTrash,
                    Materializer: MaterializeCardEntry));
            }

            if (cards.Length > countToShow)
                _cardEntries.Add(new CardListEntry(null, false, false, isTrash, false, MaterializeCardEntry, LoadMoreRemaining: cards.Length - countToShow));
        }

        UpdateBatchButtons();
        UpdateFilterBanner();
        if (preserveScroll && savedOffset > 0)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => EnsureCardScroll()?.ScrollToVerticalOffset(savedOffset));
    }

    private void UpdateCompactSyncBadge(QBox.Core.Notes.Sync.SyncStatusSnapshot status)
    {
        var (visible, text, tip, fgKey) = NotesSyncSettingsView.FormatCompactCloudStatus(_service, status);
        _syncBadgeButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        _syncBadgeButton.Content = text;
        _syncBadgeButton.ToolTip = tip;
        _syncBadgeButton.SetResourceReference(Control.ForegroundProperty, fgKey);
    }

    private void ToggleBatchMode()
    {
        if (_filter == NoteFilterKind.Trash) return;
        _batchMode = !_batchMode;
        _selectedIds.Clear();
        _editingCardId = null;
        _batchButton.Content = _batchMode ? "退出批量" : "批量管理";
        RefreshCardsOnly();
    }

    private void SelectAllVisible()
    {
        var cards = _service.Query(new NoteQuery(_searchBox.Text, _filter, _selectedTag, _sort));
        foreach (var card in cards)
            if (!card.IsDeleted) _selectedIds.Add(card.Id);
        RefreshCardsOnly();
        ShowStatus($"已全选当前视图下的 {_selectedIds.Count} 张卡片");
    }

    private void ClearSelection()
    {
        _selectedIds.Clear();
        RefreshCardsOnly();
    }

    private void OnSelectByTagChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingTagCombo || _selectByTagCombo.SelectedIndex <= 0) return;
        var tags = _service.GetTagCounts();
        var tagIndex = _selectByTagCombo.SelectedIndex - 1;
        if (tagIndex >= 0 && tagIndex < tags.Length)
        {
            var tagName = tags[tagIndex].Tag;
            var matched = _service.Query(new NoteQuery(Filter: NoteFilterKind.All, Tag: tagName));
            foreach (var card in matched) _selectedIds.Add(card.Id);
            RefreshCardsOnly();
            ShowStatus($"已勾选 #{tagName} 下的 {matched.Length} 张卡片（共选 {_selectedIds.Count} 张）");
        }
        _updatingTagCombo = true;
        try { _selectByTagCombo.SelectedIndex = 0; }
        finally { _updatingTagCombo = false; }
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
        _batchButton.Content = "批量管理";
        ShowStatus($"已将 {count} 张碎片卡片合并为 1 张，原卡片已归档");
    }

    private void MoveSelectedToTrash()
    {
        if (_selectedIds.Count == 0)
        {
            ShowStatus("请先勾选需要移入回收站的卡片");
            return;
        }
        var moved = _service.MoveManyToTrash(_selectedIds.ToArray());
        _selectedIds.Clear();
        _batchMode = false;
        _batchButton.Content = "批量管理";
        ShowStatus($"已将 {moved} 张卡片移入回收站");
    }

    private void EmptyTrash()
    {
        var trashCount = _service.GetStats().Trash;
        if (trashCount == 0)
        {
            ShowStatus("回收站已经是空的");
            return;
        }
        var ok = NotesThemeHelpers.ShowConfirmDialog(
            Window.GetWindow(this),
            "清空回收站",
            $"确定要永久删除回收站中的 {trashCount} 张卡片吗？此操作不可恢复。",
            "确认清空",
            danger: true);
        if (!ok) return;
        var res = _service.EmptyTrashWithResult();
        if (res.PendingCleanupCount == 0 && res.FailedOrChangedCount == 0)
            ShowStatus($"已彻底清空回收站中的 {res.CompletedCount} 张卡片");
        else
            ShowStatus($"清空结果：完成 {res.CompletedCount}，待清理 {res.PendingCleanupCount}，失败/状态变化 {res.FailedOrChangedCount}（待清理项将在下次启动重试）。");
    }

    private void UpdateBatchButtons()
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

    /// <summary>
    /// 在当前速记工作台中定位并高亮指定卡片，供统一搜索跳转使用。
    /// </summary>
    public bool FocusCard(string cardId)
    {
        if (string.IsNullOrWhiteSpace(cardId)) return false;
        var index = -1;
        for (var i = 0; i < _cardEntries.Count; i++)
        {
            if (string.Equals(_cardEntries[i].Card?.Id, cardId, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }
        if (index < 0) return false;
        _selectedIds.Clear();
        _selectedIds.Add(cardId);
        var entry = _cardEntries[index];
        _cardEntries[index] = entry with { IsSelected = true };
        Dispatcher.BeginInvoke(() =>
        {
            _cardItems.UpdateLayout();
            if (_cardItems.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement el)
                el.BringIntoView();
        });
        return true;
    }

    private static TextBlock CreateSectionHeading(string text)
    {
        var tb = new TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(9, 0, 0, 6) };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        return tb;
    }

    private static Button CreateRailButton(string label, int count, bool isSelected, Action onClick)
    {
        var dock = new DockPanel { LastChildFill = true };
        var countText = new TextBlock { Text = count.ToString(), FontSize = 11.5, Opacity = 0.68, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        DockPanel.SetDock(countText, Dock.Right);
        dock.Children.Add(countText);
        dock.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Left,
            TextAlignment = TextAlignment.Left,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });

        var button = new Button
        {
            Content = dock,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 6.5, 10, 6.5),
            Margin = new Thickness(0, 0, 0, 2),
            Cursor = Cursors.Hand,
            Focusable = false,
            BorderThickness = new Thickness(0),
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
            Template = NotesThemeHelpers.CreateFlatButtonTemplate(7, HorizontalAlignment.Stretch)
        };
        if (isSelected)
        {
            button.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
            button.SetResourceReference(Control.ForegroundProperty, "WarmSelectedText");
        }
        else
        {
            button.Background = Brushes.Transparent;
            button.SetResourceReference(Control.ForegroundProperty, "WarmInk");
        }
        button.Click += (_, _) => onClick();
        return button;
    }
}
