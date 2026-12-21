using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using QBox.Core.Organization;
using QBox.Windows;
using QBox.Windows.Input;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

/// <summary>
/// 桌面整理格子窗口，负责格内交互和外观，位置与文件归属由整理控制器管理。
/// </summary>
internal sealed class DesktopBoxWindow : Window, IDesktopRenameHost
{
    private const double CaptionHeight = 34;
    internal const double CollapsedHeight = CaptionHeight + 2;

    private DesktopFence _fence;
    private readonly TextBlock _title = new()
    {
        FontWeight = FontWeights.SemiBold,
        FontSize = 13,
        TextAlignment = TextAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly ListBox _items = new()
    {
        Background = Brushes.Transparent,
        BorderThickness = new(0),
        SelectionMode = SelectionMode.Extended,
        Padding = new(4, 2, 4, 2)
    };
    private readonly Border _frame = new() { BorderThickness = new(1), CornerRadius = new(10) };
    private readonly Grid _body = new();
    private readonly Grid _footerWrap = new();
    private readonly Border _captionSeparator = new() { Height = 1, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Border _footerSeparator = new() { Height = 1, VerticalAlignment = VerticalAlignment.Top };
    private readonly StackPanel _top = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 0, 5, 0) };
    private readonly StackPanel _leftTools = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(5, 0, 0, 0) };
    private readonly DockPanel _footer = new() { Height = 28, LastChildFill = false, Margin = new(6, 0, 6, 2) };
    private readonly WrapPanel _categories = new() { Margin = new Thickness(7, 5, 7, 3) };
    private readonly Func<Guid, IReadOnlyList<FenceBounds>> _neighbors;
    private readonly Action<DesktopFence> _save;
    private readonly Action<DesktopFence> _saveSilent;
    private readonly Action<Guid, bool> _setInteracting;
    private readonly SnapGuideWindow _guides;
    private readonly DesktopItemCommands _files;
    private readonly Action<DesktopIcon> _open;
    private readonly Action<DesktopAction> _command;
    private readonly Action<Guid> _dissolve;
    private readonly Action _newNote;
    private readonly Action _newTodo;
    private readonly Canvas _selectionCanvas = new() { IsHitTestVisible = false };
    private readonly Border _insertLine = new()
    {
        Background = new SolidColorBrush(Color.FromRgb(78, 161, 255)),
        CornerRadius = new(1),
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed
    };
    private readonly Border _selectionBorder = new()
    {
        Background = new SolidColorBrush(Color.FromArgb(65, 58, 134, 240)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(190, 74, 148, 255)),
        BorderThickness = new(1),
        CornerRadius = new(2)
    };

    private Button? _collapseButton;
    private Button? _lockButton;
    private readonly Button _pinButton;
    private readonly Button _viewButton;
    private readonly Button _deleteEmptyButton;
    private readonly Button _moreButton;
    private Grid? _captionGrid;
    private TextBox? _captionEditor;
    private bool _closing;
    private bool _placing;
    private bool _geometryChanged;
    private bool _wasMoving;
    private bool _menuOpen;
    private (Point ScreenCursor, FenceBounds StartRect)? _moveDrag;
    private readonly DesktopClickGesture _itemClick = new();
    private readonly DesktopRenameEditor _renameEditor;
    private readonly System.Windows.Threading.DispatcherTimer _renameDelayTimer;
    private string? _pendingRenameTarget;
    private Border? _dropFolder;
    private string? _selectOnRelease;
    private FrameworkElement? _rowForDrag;
    private Point? _frameStart;
    private FenceEntry[] _frameSelection = [];
    private FenceEntry[] _entries = [];
    private bool _grouped;
    private Brush _foregroundBrush = Brushes.White;
    private Brush _mutedBrush = new SolidColorBrush(Color.FromArgb(200, 225, 232, 242));
    private Brush _hoverBrush = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255));
    private Brush _selectionBrush = new SolidColorBrush(Color.FromArgb(95, 58, 134, 240));
    private readonly HashSet<string> _collapsedGroups = [];

    internal DesktopBoxWindow(DesktopFence fence, Action<DesktopFence> save, Action<DesktopFence> saveSilent,
        Func<DesktopDrop, Guid, nint, string?, bool, bool> drop, Action<DesktopIcon> open, Action<Guid, string[]> release, Action<Guid> dissolve, Action<Guid> deleteEmpty,
        DesktopItemCommands files, Func<Guid, IReadOnlyList<FenceBounds>> neighbors, Action<DesktopAction> command,
        Action newNote, Action newTodo, SnapGuideWindow guides, Action<Guid, bool> setInteracting, bool attachToDesktop = true)
    {
        _fence = fence;
        _files = files;
        _open = open;
        _neighbors = neighbors;
        _save = save;
        _saveSilent = saveSilent;
        _command = command;
        _dissolve = dissolve;
        _newNote = newNote;
        _newTodo = newTodo;
        _guides = guides;
        _setInteracting = setInteracting;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        MinWidth = 190;
        MinHeight = CollapsedHeight;

        _captionGrid = new Grid { Height = CaptionHeight, Background = Brushes.Transparent };
        var leftColumn = new ColumnDefinition { Width = new GridLength(83) };
        var rightColumn = new ColumnDefinition { Width = new GridLength(83) };
        _captionGrid.ColumnDefinitions.Add(leftColumn);
        _captionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _captionGrid.ColumnDefinitions.Add(rightColumn);
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(_title, 1);
        Grid.SetColumn(_top, 2);
        Grid.SetColumnSpan(_captionSeparator, 3);
        _captionGrid.Children.Add(_title);
        _captionGrid.Children.Add(_leftTools);
        _captionGrid.Children.Add(_top);
        _captionGrid.Children.Add(_captionSeparator);

        _collapseButton = IconButton(GlyphCollapseDown, "收起或展开", () => _save(_fence with { Collapsed = !_fence.Collapsed }));
        _lockButton = IconButton(GlyphUnlocked, "锁定或解锁位置", () => _save(_fence with { Locked = !_fence.Locked }));
        _leftTools.Children.Add(_collapseButton);
        _leftTools.Children.Add(_lockButton);
        _top.Children.Add(MenuIconButton(GlyphPlus, "新建", () => BuildNewMenu()));
        var appearance = MenuIconButton(GlyphPalette, "更改格子外观与透明度", BuildAppearanceMenu);
        _top.Children.Add(appearance);
        SizeChanged += (_, e) =>
        {
            // 只在格子宽度变化时调整预留空间，悬停和菜单打开不会移动标题。
            var compact = e.NewSize.Width < 230;
            leftColumn.Width = rightColumn.Width = new GridLength(compact ? 57 : 83);
            appearance.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        };
        _moreButton = MenuIconButton(GlyphMore, "格子设置", BuildMoreMenu);
        _top.Children.Add(_moreButton);
        _deleteEmptyButton = IconButton(GlyphClose, "删除空格子", () => deleteEmpty(_fence.Id));
        _deleteEmptyButton.Visibility = Visibility.Collapsed;
        _top.Children.Add(_deleteEmptyButton);
        _captionGrid.ContextMenu = BuildMoreMenu();

        var footerLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        footerLeft.Children.Add(IconButton(GlyphTrash, "将选中项移入回收站", () => _files.Recycle(this, Selection())));
        _pinButton = IconButton(GlyphTop, "置顶选中项", TogglePins);
        _pinButton.IsEnabled = false;
        _items.SelectionChanged += (_, _) => UpdatePinButton();
        footerLeft.Children.Add(_pinButton);
        var footerRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        footerRight.Children.Add(MenuIconButton(GlyphSort, "排序方式", BuildSortMenu));
        _viewButton = IconButton(GlyphGrid, "切换到图标模式", ToggleView);
        footerRight.Children.Add(_viewButton);
        DockPanel.SetDock(footerLeft, Dock.Left);
        DockPanel.SetDock(footerRight, Dock.Right);
        _footer.Children.Add(footerLeft);
        _footer.Children.Add(footerRight);

        _footerWrap.Children.Add(_footerSeparator);
        _footerWrap.Children.Add(_footer);

        var root = new DockPanel();
        DockPanel.SetDock(_captionGrid, Dock.Top);
        root.Children.Add(_captionGrid);
        DockPanel.SetDock(_categories, Dock.Top);
        root.Children.Add(_categories);
        DockPanel.SetDock(_footerWrap, Dock.Bottom);
        root.Children.Add(_footerWrap);

        _body.Children.Add(_items);
        _selectionCanvas.Children.Add(_insertLine);
        _body.Children.Add(_selectionCanvas);
        root.Children.Add(_body);
        _frame.Child = root;
        Content = _frame;

        _renameEditor = new DesktopRenameEditor(_selectionCanvas);
        _renameDelayTimer = new(System.Windows.Threading.DispatcherPriority.Input, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(100, System.Windows.Forms.SystemInformation.DoubleClickTime))
        };
        _renameDelayTimer.Tick += (_, _) =>
        {
            _renameDelayTimer.Stop();
            var target = _pendingRenameTarget;
            _pendingRenameTarget = null;
            if (!_closing && target != null && _items.SelectedItems.Count == 1 &&
                _items.SelectedItem is FenceEntry entry && entry.Icon.Target.Equals(target, StringComparison.OrdinalIgnoreCase))
                BeginItemRename(target);
        };

        // 标题栏自定义无激活拖拽（彻底避免 DragMove 抢系统焦点触发全桌面闪跳，并支持实时磁吸参考线）。
        _captionGrid.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left || _captionEditor != null) return;
            if (e.ClickCount == 2)
            {
                EndMoveDrag();
                BeginRename();
                e.Handled = true;
                return;
            }
            if (_fence.Locked || !GetCursorPos(out var cursor)) return;
            _setInteracting(_fence.Id, true);
            _moveDrag = (new Point(cursor.X, cursor.Y), DesktopDisplay.Bounds(Handle));
            _captionGrid.CaptureMouse();
            e.Handled = true;
        };
        _captionGrid.MouseMove += (_, e) =>
        {
            if (_moveDrag is not { } drag || e.LeftButton != MouseButtonState.Pressed || !GetCursorPos(out var cursor)) return;
            var dx = cursor.X - (int)drag.ScreenCursor.X;
            var dy = cursor.Y - (int)drag.ScreenCursor.Y;
            if (dx == 0 && dy == 0) return;
            var proposed = new FenceBounds(drag.StartRect.Left + dx, drag.StartRect.Top + dy,
                drag.StartRect.Right + dx, drag.StartRect.Bottom + dy);
            var screen = Screen.FromPoint(new(proposed.Left + proposed.Width / 2, proposed.Top + proposed.Height / 2));
            var dpi = DesktopDisplay.Dpi(screen);
            var work = screen.WorkingArea;
            var (snapped, guides) = FenceSnapEngine.SnapWithGuides(proposed, new(work.Left, work.Top, work.Right, work.Bottom),
                _neighbors(_fence.Id), FenceEdges.None, (int)Math.Round(8 * dpi),
                (int)Math.Round(190 * dpi), (int)Math.Round(114 * dpi));
            _placing = true;
            try { DesktopDisplay.Move(Handle, snapped.Left, snapped.Top, snapped.Width, snapped.Height); }
            finally { _placing = false; }
            _guides.ShowGuides(screen, guides);
        };
        _captionGrid.MouseLeftButtonUp += (_, _) => EndMoveDrag();
        _captionGrid.LostMouseCapture += (_, _) => EndMoveDrag();

        SourceInitialized += (_, _) =>
        {
            // 标记桌面整理格子窗口，右键移动策略在钩子外识别后沿用原有容差。
            DesktopOrganizationWindowMarker.Mark(Handle);
            HwndSource.FromHwnd(Handle)?.AddHook(WindowMessage);
            if (attachToDesktop) DesktopDisplay.Attach(Handle);
            DesktopDisplay.UpdateFrame(Handle);
            Place();
            ApplySurface();
        };
        Closed += (_, _) => DesktopDisplay.Detach(Handle);
        MouseEnter += (_, _) => DisplayTools(true);
        MouseLeave += (_, _) => DisplayTools(false);
        DisplayTools(false);

        InitializeListInteraction(drop, release);
        ApplyItemContainerStyle();
        files.CutChanged += RefreshCut;
        Closed += (_, _) => files.CutChanged -= RefreshCut;
        _items.ToolTipOpening += (_, e) =>
        {
            if (RowAt(e.OriginalSource) is { Content: FenceEntry entry } row)
                DesktopFileContextMenu.UpdateTip(row, entry.Icon);
        };
    }

    internal nint Handle => new WindowInteropHelper(this).Handle;
    internal Guid FenceId => _fence.Id;

    // 重命名后文件列表尚未刷新，先记录旧路径到新路径的映射，待下一次 Present 重建数据源后恢复选中状态。
    private readonly Dictionary<string, string> _renamedSelection = new(StringComparer.OrdinalIgnoreCase);

    internal void NotifyRenamed(string before, string after)
    {
        var selected = _items.SelectedItems.OfType<FenceEntry>().Any(item => item.Icon.Target.Equals(before, StringComparison.OrdinalIgnoreCase));
        if (!selected) return;
        _renamedSelection[before] = after;
        var next = _entries.FirstOrDefault(item => item.Icon.Target.Equals(after, StringComparison.OrdinalIgnoreCase));
        if (next != null) _items.SelectedItem = next;
    }

    private void EndMoveDrag()
    {
        if (_moveDrag is not { } drag) return;
        _moveDrag = null;
        _guides.Clear();
        if (_captionGrid?.IsMouseCaptured == true) _captionGrid.ReleaseMouseCapture();
        _setInteracting(_fence.Id, false);
        var current = DesktopDisplay.Bounds(Handle);
        // 仅在实际发生位移时更新屏幕绑定，单纯点击标题栏不补绑旧格子。
        var moved = current.Left != drag.StartRect.Left || current.Top != drag.StartRect.Top;
        if (moved) SavePlacementSilent(updateScreenBinding: true);
    }

    private void InitializeListInteraction(Func<DesktopDrop, Guid, nint, string?, bool, bool> drop, Action<Guid, string[]> release)
    {
        ScrollViewer.SetHorizontalScrollBarVisibility(_items, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(_items, ScrollBarVisibility.Auto);
        TextSearch.SetTextPath(_items, "Icon.Name");
        _items.PreviewTextInput += (_, e) =>
        {
            // Esc/Enter 等按键紧随产生的 WM_CHAR 控制字符不能触发 ListBox TextSearch 跳转选择。
            if (string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0]))
                e.Handled = true;
        };
        _items.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/" + GetType().Assembly.GetName().Name + ";component/Organization/DesktopFenceScrollBar.xaml", UriKind.Relative)
        });
        _items.ContextMenu = BuildMoreMenu();
        _items.ContextMenuOpening += (_, e) =>
        {
            if (RowAt(Mouse.DirectlyOver) != null)
            {
                // 文件项自身会处理原生右键菜单，避免列表级空白右键叠上去。
                e.Handled = true;
            }
        };
        _items.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (_renameEditor.IsActive && IsInsideRenameEditor(e.OriginalSource))
                return;
            CancelPendingRename();
            _rowForDrag = RowAt(e.OriginalSource);
            _selectOnRelease = null;
            var point = e.GetPosition(_items);
            if (_rowForDrag is not ListBoxItem { Content: FenceEntry entry } row)
            {
                _itemClick.Cancel();
                if (!IsListBackground(e.OriginalSource)) return;
                _items.Focus();
                _frameStart = point;
                _frameSelection = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? _items.SelectedItems.OfType<FenceEntry>().ToArray() : [];
                if (_frameSelection.Length == 0) _items.UnselectAll();
                _items.CaptureMouse();
                e.Handled = true;
                return;
            }
            var wasOnlySelected = row.IsSelected && Keyboard.Modifiers == ModifierKeys.None && _items.SelectedItems.Count == 1;
            var nameBlock = FindEntryName(row);
            var onTitle = nameBlock != null && new Rect(new Point(0, 0), nameBlock.RenderSize).Contains(e.GetPosition(nameBlock));
            _itemClick.Press(entry.Icon.Target, point.X, point.Y, wasOnlySelected, onTitle);
            if (row.IsSelected && Keyboard.Modifiers == ModifierKeys.None && _items.SelectedItems.Count > 1)
            {
                _selectOnRelease = entry.Icon.Target;
                e.Handled = true;
            }
        };
        _items.PreviewMouseLeftButtonUp += (_, e) =>
        {
            var point = e.GetPosition(_items);
            var hit = RowAt(_items.InputHitTest(point))?.Content as FenceEntry;
            var outcome = DesktopItemCommands.CompleteClickOutcome(_itemClick, hit?.Icon.Target, point);
            if (hit != null && _selectOnRelease == hit.Icon.Target) _items.SelectedItem = hit;
            _rowForDrag = null;
            _selectOnRelease = null;
            EndFrameSelection();
            if (hit != null && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Alt)
            {
                if (outcome == DesktopClickOutcome.Activate)
                {
                    CancelPendingRename();
                    e.Handled = true;
                    if (Keyboard.Modifiers == ModifierKeys.Alt) _files.ShowProperties(this, [hit.Icon]);
                    else _open(hit.Icon);
                }
                else if (outcome == DesktopClickOutcome.PendingRename && Keyboard.Modifiers == ModifierKeys.None)
                {
                    _pendingRenameTarget = hit.Icon.Target;
                    _renameDelayTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(100, System.Windows.Forms.SystemInformation.DoubleClickTime));
                    _renameDelayTimer.Start();
                }
            }
        };
        _items.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed) return;
            var point = e.GetPosition(_items);
            if (_frameStart is { } frameStart)
            {
                UpdateFrameSelection(new Rect(frameStart, point));
                return;
            }
            if (_rowForDrag is not ListBoxItem { Content: FenceEntry entry }) return;
            _itemClick.ObserveTarget((RowAt(_items.InputHitTest(point))?.Content as FenceEntry)?.Icon.Target);
            if (!DesktopItemCommands.DragThreshold(_itemClick, point)) return;
            CancelPendingRename();
            _itemClick.Cancel();
            var dragRow = _rowForDrag;
            _rowForDrag = null;
            _selectOnRelease = null;
            var selection = Selection();
            if (selection.Length != 0 && selection.Any(icon => icon.Target == entry.Icon.Target))
                DesktopItemCommands.DragIcons(_items, selection.Select(icon => icon.Target).ToArray(), dragRow, e.GetPosition(dragRow));
        };
        _items.LostMouseCapture += (_, _) =>
        {
            if (_rowForDrag != null)
            {
                _itemClick.Cancel();
                _rowForDrag = null;
                _selectOnRelease = null;
            }
            EndFrameSelection();
        };
        _items.PreviewMouseRightButtonUp += (_, e) =>
        {
            if (_renameEditor.IsActive && IsInsideRenameEditor(e.OriginalSource))
                return;
            CancelPendingRename();
            _renameEditor.Cancel();
            _itemClick.Cancel();
            if (RowAt(e.OriginalSource) is not { } row) return;
            if (!row.IsSelected) _items.SelectedItem = row.Content;
            row.Focus();
            var selection = Selection();
            var at = PointToScreen(e.GetPosition(this));
            e.Handled = _files.ShowMenu(this, selection, at, () => release(_fence.Id, selection.Select(icon => icon.Target).ToArray()));
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.OriginalSource is TextBox) return;
            CancelPendingRename();
            _files.Key(this, e, Selection(), _items.SelectAll,
                _items.ItemContainerGenerator.ContainerFromItem(_items.SelectedItem) as FrameworkElement ?? _items);
        };

        AllowDrop = true;
        DragOver += (_, e) =>
        {
            var row = RowAt(e.OriginalSource);
            var (folderHit, _, insertAfter) = ResolveDropLocation(row, row == null ? default : e.GetPosition(row));
            var request = _files.ReadDrop(e, folderHit);
            e.Effects = request?.Effect ?? DragDropEffects.None;
            SetDropFolder(e.Effects != DragDropEffects.None && request?.Folder != null ? row : null);
            UpdateInsertIndicator(request, row, insertAfter);
            e.Handled = true;
        };
        DragLeave += (_, _) => { _files.ClearDropTarget(); SetDropFolder(null); ClearInsertIndicator(); };
        Drop += (_, e) =>
        {
            var row = RowAt(e.OriginalSource);
            var (folderHit, insertTarget, insertAfter) = ResolveDropLocation(row, row == null ? default : e.GetPosition(row));
            var request = _files.ReadDrop(e, folderHit, dropping: true);
            _files.ClearDropTarget();
            SetDropFolder(null);
            ClearInsertIndicator();
            e.Effects = request?.Effect ?? DragDropEffects.None;
            e.Handled = true;
            if (request is not { Effect: not DragDropEffects.None } valid) return;
            if (valid is { Internal: true, Folder: null } && _fence.SortMode == DesktopFenceSortMode.Manual && insertTarget != null &&
                valid.Paths.All(path => _items.Items.OfType<FenceEntry>().Any(item => item.Icon.Target.Equals(path, StringComparison.OrdinalIgnoreCase))))
                Reorder(valid.Paths, insertTarget, insertAfter);
            else if (!drop(valid, _fence.Id, Handle, insertTarget, insertAfter)) e.Effects = DragDropEffects.None;
        };
    }

    private (DesktopIcon? FolderHit, string? InsertTarget, bool InsertAfter) ResolveDropLocation(ListBoxItem? row, Point position)
    {
        if (row?.Content is FenceEntry entry)
        {
            var list = _fence.ViewMode == DesktopFenceViewMode.CompactList;
            var extent = list ? row.ActualHeight : row.ActualWidth;
            var offset = list ? position.Y : position.X;
            // 手动排序时，列表的上下边缘或图标的左右边缘留给插入，条目中间仍可接收文件。
            var edge = _fence.SortMode == DesktopFenceSortMode.Manual &&
                (offset <= extent * .22 || offset >= extent * .78);
            return (edge ? null : entry.Icon, entry.Icon.Target, offset >= extent / 2);
        }
        var last = _items.Items.OfType<FenceEntry>().LastOrDefault();
        return (null, last?.Icon.Target, last != null);
    }

    private void UpdateInsertIndicator(DesktopDrop? request, ListBoxItem? row, bool insertAfter)
    {
        if (request is not { Effect: not DragDropEffects.None, Folder: null } ||
            _fence.SortMode != DesktopFenceSortMode.Manual || _items.Items.Count == 0)
        {
            ClearInsertIndicator();
            return;
        }
        var targetRow = row ?? (_items.ItemContainerGenerator.ContainerFromIndex(_items.Items.Count - 1) as ListBoxItem);
        if (targetRow == null || targetRow.ActualWidth < 1 || targetRow.ActualHeight < 1)
        {
            ClearInsertIndicator();
            return;
        }
        var origin = targetRow.TranslatePoint(new Point(0, 0), _selectionCanvas);
        if (_fence.ViewMode == DesktopFenceViewMode.CompactList)
        {
            var y = origin.Y + (insertAfter ? targetRow.ActualHeight - 1 : -1);
            _insertLine.Width = Math.Max(12, targetRow.ActualWidth - 8);
            _insertLine.Height = 2;
            Canvas.SetLeft(_insertLine, origin.X + 4);
            Canvas.SetTop(_insertLine, Math.Max(0, y));
        }
        else
        {
            var x = origin.X + (insertAfter ? targetRow.ActualWidth - 1 : -1);
            _insertLine.Width = 2;
            _insertLine.Height = Math.Max(12, targetRow.ActualHeight - 8);
            Canvas.SetLeft(_insertLine, Math.Max(0, x));
            Canvas.SetTop(_insertLine, origin.Y + 4);
        }
        _insertLine.Visibility = Visibility.Visible;
    }

    private void ClearInsertIndicator() => _insertLine.Visibility = Visibility.Collapsed;

    private void SetDropFolder(ListBoxItem? folder)
    {
        var border = folder?.Template?.FindName("ItemBorder", folder) as Border;
        if (_dropFolder == border) return;
        _dropFolder?.ClearValue(Border.BackgroundProperty);
        _dropFolder = border;
        // 格内模板的背景由圆角边框绘制，直接标记边框才能覆盖普通悬停与选中样式。
        if (border != null) border.Background = SystemParameters.HighContrast ? SystemColors.HighlightBrush :
            new SolidColorBrush(Color.FromArgb(150, 48, 128, 222));
    }

    private ContextMenu BuildNewMenu()
    {
        var menu = CreateStyledMenu();
        AddMenuItem(menu, "新建空白格子", () => _command(DesktopAction.NewBox));
        AddMenuItem(menu, "新建桌面便签", _newNote);
        AddMenuItem(menu, "新建桌面待办", _newTodo);
        return menu;
    }

    private ContextMenu BuildSortMenu()
    {
        var menu = CreateStyledMenu();
        menu.Opened += (_, _) => { menu.Items.Clear(); PopulateSortItems(menu); };
        return menu;
    }

    private void PopulateSortItems(ItemsControl target)
    {
        var options = new[]
        {
            (DesktopFenceSortMode.TimeGrouped, "按时间分组"),
            (DesktopFenceSortMode.Manual, "手动顺序"),
            (DesktopFenceSortMode.NameAscending, "名称 (升序)"),
            (DesktopFenceSortMode.NameDescending, "名称 (降序)"),
            (DesktopFenceSortMode.SizeAscending, "大小 (升序)"),
            (DesktopFenceSortMode.SizeDescending, "大小 (降序)"),
            (DesktopFenceSortMode.Type, "类型"),
            (DesktopFenceSortMode.CreatedTime, "创建时间"),
            (DesktopFenceSortMode.ModifiedTime, "修改时间")
        };
        foreach (var (mode, label) in options)
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = _fence.SortMode == mode };
            item.Click += (_, _) => _save(_fence with { SortMode = mode });
            target.Items.Add(item);
        }
    }

    private void ToggleView()
    {
        var mode = _fence.ViewMode == DesktopFenceViewMode.CompactList
            ? DesktopFenceViewMode.MediumIcons : DesktopFenceViewMode.CompactList;
        _save(_fence with { ViewMode = mode });
    }

    private void UpdatePinButton()
    {
        var selected = Selection();
        var pins = (_fence.PinnedTargets ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allPinned = selected.Length != 0 && selected.All(icon => pins.Contains(icon.Target));
        _pinButton.IsEnabled = selected.Length != 0;
        SetButtonGlyph(_pinButton, allPinned ? GlyphUnpin : GlyphTop, allPinned ? "取消置顶" : "置顶选中项");
    }

    private void TogglePins()
    {
        var selected = Selection();
        if (selected.Length == 0) return;
        var pins = (_fence.PinnedTargets ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var remove = selected.All(icon => pins.Contains(icon.Target));
        foreach (var icon in selected)
        {
            if (remove) pins.Remove(icon.Target);
            else pins.Add(icon.Target);
        }
        _save(_fence with { PinnedTargets = [.. pins] });
    }

    private ContextMenu BuildAppearanceMenu()
    {
        var menu = CreateStyledMenu();
        menu.Opened += (_, _) => { menu.Items.Clear(); PopulateAppearanceItems(menu); };
        return menu;
    }

    private void PopulateAppearanceItems(ItemsControl target) =>
        DesktopAppearanceMenu.Add(target, _fence.ColorHex ?? (_fence.Surface == DesktopFenceSurface.GlassLight ? "E3EAF3" :
            _fence.Surface == DesktopFenceSurface.FrostedSlate ? "2E3644" : "242C38"), _fence.Opacity, "格子背景不透明度",
            hex => _save(_fence with { ColorHex = hex }),
            opacity => { _fence = _fence with { Opacity = opacity }; ApplySurface(); },
            () => _saveSilent(_fence));

    private static SolidColorBrush ColorBrush(string hex) => new((Color)ColorConverter.ConvertFromString("#" + hex));

    private ContextMenu BuildMoreMenu()
    {
        var menu = CreateStyledMenu();
        menu.Opened += (_, _) =>
        {
            menu.Items.Clear();
            AddMenuItem(menu, _fence.ViewMode == DesktopFenceViewMode.CompactList ? "切换到图标模式" : "切换到列表模式", ToggleView);
            if (_fence.Kind == DesktopFenceKind.RecentFiles)
                AddMenuItem(menu, _fence.ShowCategoryTabs ? "隐藏文件筛选" : "显示文件筛选",
                    () => _save(_fence with { ShowCategoryTabs = !_fence.ShowCategoryTabs }));

            var sort = new MenuItem { Header = "排序方式" };
            PopulateSortItems(sort);
            menu.Items.Add(sort);

            menu.Items.Add(new Separator());
            var surface = new MenuItem { Header = "更改格子外观" };
            PopulateAppearanceItems(surface);
            menu.Items.Add(surface);

            AddMenuItem(menu, "重命名格子", BeginRename);
            var lockItem = new MenuItem { Header = _fence.Locked ? "解锁位置" : "锁定位置", IsCheckable = true, IsChecked = _fence.Locked };
            lockItem.Click += (_, _) => _save(_fence with { Locked = !_fence.Locked });
            menu.Items.Add(lockItem);
            AddMenuItem(menu, "解散当前格子", () => _dissolve(_fence.Id));

            menu.Items.Add(new Separator());
            AddMenuItem(menu, "新建空白格子", () => _command(DesktopAction.NewBox));
            AddMenuItem(menu, "恢复初始格子", () => _command(DesktopAction.ResetInitial));
            AddMenuItem(menu, "恢复桌面（退出整理）", () => _command(DesktopAction.Restore));
        };
        return menu;
    }

    private ContextMenu CreateStyledMenu()
    {
        var menu = new ContextMenu();
        menu.Opened += (_, _) => { _menuOpen = true; DisplayTools(true); };
        menu.Closed += (_, _) => { _menuOpen = false; DisplayTools(IsMouseOver); };
        return menu;
    }

    private static void AddMenuItem(ItemsControl parent, string label, Action invoke)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) => invoke();
        parent.Items.Add(item);
    }

    internal void BeginRename()
    {
        if (_closing || _captionEditor != null || _captionGrid is not { } caption) return;
        var editor = new TextBox
        {
            Text = _fence.Name,
            MaxLength = 80,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Margin = new(0, 3, 0, 3),
            Padding = new(4, 1, 4, 1),
            Foreground = _foregroundBrush,
            CaretBrush = _foregroundBrush,
            Background = new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)),
            BorderThickness = new(1)
        };
        _captionEditor = editor;
        _title.Visibility = Visibility.Hidden;
        Grid.SetColumn(editor, 1);
        caption.Children.Add(editor);
        if (IsVisible)
        {
            Activate();
            Keyboard.Focus(editor);
        }
        editor.SelectAll();
        void Finish(bool saveName)
        {
            if (!ReferenceEquals(_captionEditor, editor)) return;
            _captionEditor = null;
            caption.Children.Remove(editor);
            _title.Visibility = Visibility.Visible;
            if (saveName && !_closing && editor.Text.Trim() is { Length: > 0 } name && name != _fence.Name)
                Dispatcher.BeginInvoke(() => { if (!_closing) _save(_fence with { Name = name }); });
        }
        editor.LostKeyboardFocus += (_, _) => Finish(true);
        editor.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape)) return;
            e.Handled = true;
            Finish(e.Key == Key.Enter);
        };
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // 关闭时 HWND 失焦会同步触发改名结束，先取消编辑，避免回调重入 Close。
        _closing = true;
        CancelPendingRename();
        _renameEditor.Cancel();
        var editor = _captionEditor;
        _captionEditor = null;
        if (editor != null) _captionGrid?.Children.Remove(editor);
        base.OnClosing(e);
        if (e.Cancel) { _closing = false; _title.Visibility = Visibility.Visible; }
    }

    private ListBoxItem? RowAt(object? origin) => origin is DependencyObject visual
        ? ItemsControl.ContainerFromElement(_items, visual) as ListBoxItem : null;

    private bool IsListBackground(object origin)
    {
        for (var element = origin as DependencyObject; element != null && !ReferenceEquals(element, _items);
             element = element is Visual ? VisualTreeHelper.GetParent(element) : null)
            if (element is ScrollBar or Thumb) return false;
        return true;
    }

    private void UpdateFrameSelection(Rect frame)
    {
        if (!_selectionCanvas.Children.Contains(_selectionBorder)) _selectionCanvas.Children.Add(_selectionBorder);
        Canvas.SetLeft(_selectionBorder, frame.Left);
        Canvas.SetTop(_selectionBorder, frame.Top);
        _selectionBorder.Width = frame.Width;
        _selectionBorder.Height = frame.Height;
        _items.UnselectAll();
        foreach (var item in _items.Items.OfType<FenceEntry>())
        {
            if (_frameSelection.Contains(item) || (_items.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem row &&
                frame.IntersectsWith(new Rect(row.TranslatePoint(default, _items), row.RenderSize))))
                _items.SelectedItems.Add(item);
        }
    }

    private void EndFrameSelection()
    {
        if (_frameStart == null) return;
        _frameStart = null;
        _selectionCanvas.Children.Remove(_selectionBorder);
        if (_items.IsMouseCaptured) _items.ReleaseMouseCapture();
    }

    public bool BeginItemRename(string target) => StartRename(target, null);

    public bool BeginBatchRename(DesktopIcon[] selection) =>
        selection.Length > 1 && StartRename(selection[0].Target, selection);

    private bool StartRename(string target, DesktopIcon[]? batch)
    {
        if (_closing || _fence.Collapsed) return false;
        var entry = _entries.FirstOrDefault(item => item.Icon.Target.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (entry == null || entry.Icon.IsShellItem) return false;
        CancelPendingRename();
        if (batch == null)
        {
            _items.SelectedItems.Clear();
            _items.SelectedItem = entry;
        }
        _items.ApplyTemplate();
        _items.ScrollIntoView(entry);
        _items.UpdateLayout();

        if (_items.ItemContainerGenerator.ContainerFromItem(entry) is not ListBoxItem row) return false;
        row.ApplyTemplate();
        row.UpdateLayout();
        var nameBlock = FindEntryName(row);
        if (nameBlock == null) return false;

        var hideExt = DesktopShellActions.IsHideKnownFileExtensions();
        var editable = DesktopRenamePolicy.GetEditableName(entry.Icon, hideExt);
        var isHidden = DesktopRenamePolicy.IsExtensionHiddenInEditor(entry.Icon, hideExt);
        var selLen = DesktopRenamePolicy.GetInitialSelectionLength(editable, entry.Icon.IsDirectory, isHidden);

        var compact = _fence.ViewMode == DesktopFenceViewMode.CompactList;
        var (titleRect, hostBounds) = ComputeItemTitleBounds(nameBlock);
        var activeTarget = entry.Icon.Target;

        _selectionCanvas.IsHitTestVisible = true;
        if (IsVisible) Activate();
        _renameEditor.Begin(
            activeTarget,
            editable,
            selLen,
            titleRect,
            hostBounds,
            centered: !compact,
            hideTitle: () => SetEntryTitleHidden(activeTarget, true),
            restoreTitle: RestoreAllEntryTitles,
            commit: text =>
            {
                if (batch != null) return _files.CommitBatch(this, batch, text);
                var currentIcon = _entries.FirstOrDefault(item => item.Icon.Target.Equals(activeTarget, StringComparison.OrdinalIgnoreCase))?.Icon
                    ?? entry.Icon;
                return _files.CommitRename(this, currentIcon, text);
            },
            onTab: backward => RenameAdjacentEntry(activeTarget, backward),
            onClosed: restoreFocus =>
            {
                _selectionCanvas.IsHitTestVisible = false;
                RestoreAllEntryTitles();
                if (restoreFocus && !_closing && batch == null) RestoreSelectionFocus(activeTarget);
            });
        return true;
    }

    private (Rect TitleRect, Rect HostBounds) ComputeItemTitleBounds(TextBlock nameBlock)
    {
        var compact = _fence.ViewMode == DesktopFenceViewMode.CompactList;
        _body.UpdateLayout();
        var topLeft = nameBlock.TranslatePoint(new Point(0, 0), _selectionCanvas);
        var canvasWidth = _selectionCanvas.ActualWidth > 0 ? _selectionCanvas.ActualWidth : Math.Max(120, _body.ActualWidth);
        var canvasHeight = _selectionCanvas.ActualHeight > 0 ? _selectionCanvas.ActualHeight : Math.Max(80, _body.ActualHeight);
        var width = compact
            ? Math.Max(Math.Min(nameBlock.ActualWidth, Math.Max(40, canvasWidth - topLeft.X - 6)), 80)
            : Math.Max(nameBlock.ActualWidth, 64);
        var height = Math.Max(nameBlock.ActualHeight, 18);
        return (new Rect(topLeft, new Size(width, height)), new Rect(0, 0, canvasWidth, canvasHeight));
    }

    private void SetEntryTitleHidden(string target, bool hidden)
    {
        var entry = _entries.FirstOrDefault(item => item.Icon.Target.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return;
        if (_items.ItemContainerGenerator.ContainerFromItem(entry) is ListBoxItem row && FindEntryName(row) is { } label)
            label.Visibility = hidden ? Visibility.Hidden : Visibility.Visible;
    }

    private void RestoreAllEntryTitles()
    {
        foreach (var item in _items.Items)
        {
            if (_items.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem row && FindEntryName(row) is { } label)
                label.Visibility = Visibility.Visible;
        }
    }

    private void RestoreSelectionFocus(string target)
    {
        var entry = _entries.FirstOrDefault(item => item.Icon.Target.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (entry != null)
        {
            _items.SelectedItems.Clear();
            _items.SelectedItem = entry;
            _items.ScrollIntoView(entry);
            _items.UpdateLayout();
            if (_items.ItemContainerGenerator.ContainerFromItem(entry) is ListBoxItem row)
            {
                row.Focus();
                return;
            }
        }
        _items.Focus();
    }

    private void RenameAdjacentEntry(string currentTarget, bool backward)
    {
        var items = _items.Items.OfType<FenceEntry>().Where(e => !e.Icon.IsShellItem).ToArray();
        if (items.Length == 0) return;
        var idx = Array.FindIndex(items, e => e.Icon.Target.Equals(currentTarget, StringComparison.OrdinalIgnoreCase));
        var nextIdx = idx < 0 ? 0 : (idx + (backward ? -1 : 1) + items.Length) % items.Length;
        BeginItemRename(items[nextIdx].Icon.Target);
    }

    private void CancelPendingRename()
    {
        _pendingRenameTarget = null;
        _renameDelayTimer.Stop();
    }

    private static bool IsInsideRenameEditor(object? source)
    {
        for (var element = source as DependencyObject; element != null; element = VisualTreeHelper.GetParent(element))
            if (element is TextBox) return true;
        return false;
    }

    // FrameworkElementFactory.Name 只登记在模板名称作用域内，实例的 Name 属性为空，
    // 因此必须通过承载条目的 ContentPresenter 及其 DataTemplate.FindName 取回真实的文件名 TextBlock。
    private static TextBlock? FindEntryName(DependencyObject root)
    {
        if (root is ContentPresenter { Content: FenceEntry, ContentTemplate: { } template } presenter)
        {
            presenter.ApplyTemplate();
            if (template.FindName("FenceEntryName", presenter) is TextBlock found) return found;
        }
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            if (FindEntryName(VisualTreeHelper.GetChild(root, i)) is { } child)
                return child;
        }
        return null;
    }

    private DesktopIcon[] Selection()
    {
        var selected = _items.SelectedItems.OfType<FenceEntry>().ToHashSet();
        return _items.Items.OfType<FenceEntry>().Where(selected.Contains)
            .OrderByDescending(item => _items.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem { IsKeyboardFocusWithin: true })
            .Select(entry => entry.Icon).ToArray();
    }

    private void Reorder(string[] paths, string target, bool insertAfter)
    {
        var set = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (set.Contains(target)) return;
        var order = _items.Items.OfType<FenceEntry>().Select(item => item.Icon.Target).Where(path => !set.Contains(path)).ToList();
        var insert = order.FindIndex(path => path.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (insert < 0) order.AddRange(paths);
        else order.InsertRange(insertAfter ? insert + 1 : insert, paths);
        _save(_fence with { ManualOrder = [.. order] });
    }

    private Button IconButton(string glyph, string tooltip, Action invoke)
    {
        var button = CreateVectorButton(glyph, tooltip);
        button.Click += (_, _) => invoke();
        return button;
    }

    private Button MenuIconButton(string glyph, string tip, Func<ContextMenu> factory)
    {
        var button = CreateVectorButton(glyph, tip);
        button.Click += (_, _) =>
        {
            var menu = factory();
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        };
        return button;
    }

    private Button CreateVectorButton(string glyphData, string tooltip)
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(glyphData),
            Stretch = Stretch.None,
            StrokeThickness = 1.35,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        var canvas = new Canvas { Width = 14, Height = 14, IsHitTestVisible = false };
        canvas.Children.Add(path);
        var button = new Button
        {
            Width = 24,
            Height = 22,
            Margin = new(1, 0, 1, 0),
            Content = canvas,
            ToolTip = tooltip,
            Cursor = Cursors.Hand,
            Focusable = false,
            Background = Brushes.Transparent,
            BorderThickness = new(0)
        };
        path.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground)) { Source = button });
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
        button.Template = CreateToolButtonTemplate();
        return button;
    }

    private ControlTemplate CreateToolButtonTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "ToolBg";
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("FenceToolHover"), "ToolBg"));
        template.Triggers.Add(hover);
        return template;
    }

    private void DisplayTools(bool visible)
    {
        var show = visible || _menuOpen;
        _top.Opacity = _leftTools.Opacity = show ? 1 : 0;
        _top.IsHitTestVisible = _leftTools.IsHitTestVisible = show;
        _footerWrap.Visibility = _fence.Collapsed ? Visibility.Collapsed : Visibility.Visible;
        _footer.Visibility = _fence.Collapsed ? Visibility.Collapsed : show ? Visibility.Visible : Visibility.Hidden;
        _footerSeparator.Visibility = _fence.Collapsed ? Visibility.Collapsed : show ? Visibility.Visible : Visibility.Hidden;
        _captionSeparator.Visibility = _fence.Collapsed ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void Present(DesktopFence fence, DesktopIcon[] items, IReadOnlyDictionary<string, ImageSource?> images)
    {
        var selected = Selection().Select(icon => icon.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // 把仍指向旧路径的选中项映射到重命名后的新路径；新路径尚未出现在数据源时保持原状，等待下一次刷新。
        foreach (var (before, after) in _renamedSelection.ToArray())
        {
            if (!items.Any(icon => icon.Target.Equals(after, StringComparison.OrdinalIgnoreCase))) continue;
            if (selected.Remove(before)) selected.Add(after);
            _renamedSelection.Remove(before);
        }
        var move = _fence.Monitor != fence.Monitor ||
            !string.Equals(_fence.MonitorDeviceId, fence.MonitorDeviceId, StringComparison.OrdinalIgnoreCase) ||
            Math.Abs(_fence.Left - fence.Left) > 1.2 || Math.Abs(_fence.Top - fence.Top) > 1.2 ||
            Math.Abs(_fence.Width - fence.Width) > 1.2 || Math.Abs(_fence.Height - fence.Height) > 1.2 ||
            _fence.Collapsed != fence.Collapsed;
        var view = _items.ItemTemplate == null || _fence.ViewMode != fence.ViewMode;
        var surface = _fence.Surface != fence.Surface || _fence.ColorHex != fence.ColorHex || Math.Abs(_fence.Opacity - fence.Opacity) > 0.005;
        var categoryChanged = _fence.Collapsed != fence.Collapsed || _fence.Kind != fence.Kind || _fence.ShowCategoryTabs != fence.ShowCategoryTabs ||
            _fence.CategoryFilter != fence.CategoryFilter;
        var toolStateChanged = _fence.Collapsed != fence.Collapsed || _fence.Locked != fence.Locked;
        _fence = fence;
        _title.Text = fence.Name;
        _title.ToolTip = fence.Name;
        // 用筛选前的图标数决定能否显示删除入口。
        _deleteEmptyButton.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _moreButton.Visibility = items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SetButtonGlyph(_viewButton, fence.ViewMode == DesktopFenceViewMode.CompactList ? GlyphList : GlyphGrid,
            fence.ViewMode == DesktopFenceViewMode.CompactList ? "切换到图标模式" : "切换到列表模式");
        if (fence.Collapsed || view)
        {
            CancelPendingRename();
            _renameEditor.Cancel(restoreFocus: false);
        }
        if (fence.Collapsed) EndFrameSelection();
        _body.Visibility = fence.Collapsed ? Visibility.Collapsed : Visibility.Visible;

        if (surface || toolStateChanged) ApplySurface();
        if (categoryChanged || _categories.Children.Count == 0) PresentCategories();
        DisplayTools(IsMouseOver);
        if (view) SetItemTemplate();

        var group = _fence.SortMode == DesktopFenceSortMode.TimeGrouped;
        var now = DateTimeOffset.Now;
        var pins = (fence.PinnedTargets ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entries = items.Where(icon => _fence.Kind != DesktopFenceKind.RecentFiles || DesktopItemOrganizer.Matches(icon, _fence.CategoryFilter))
            .Select(icon => new FenceEntry(icon, images.GetValueOrDefault(icon.Target), DesktopItemOrganizer.TimeBand(icon, now), pins.Contains(icon.Target))).ToArray();
        if (_grouped != group || view || _entries.Length != entries.Length ||
            !_entries.Zip(entries).All(pair => pair.First.SameItem(pair.Second)))
        {
            _entries = entries;
            RefreshCut();
            _grouped = group;
            _items.GroupStyle.Clear();
            if (group)
            {
                var groups = new ListCollectionView(entries);
                groups.GroupDescriptions.Add(new PropertyGroupDescription(nameof(FenceEntry.GroupTitle)));
                _items.GroupStyle.Add(GroupPresentation());
                _items.ItemsSource = groups;
            }
            else _items.ItemsSource = entries;
            foreach (var entry in entries.Where(item => selected.Contains(item.Icon.Target))) _items.SelectedItems.Add(entry);
            if (_items.SelectedItems.Count == 1) _items.SelectedItem = _items.SelectedItems[0];
        }

        if (_renameEditor.IsActive && _renameEditor.ActiveTarget is { } editingTarget)
        {
            var editingEntry = _entries.FirstOrDefault(item => item.Icon.Target.Equals(editingTarget, StringComparison.OrdinalIgnoreCase));
            if (editingEntry == null)
            {
                _renameEditor.Cancel(restoreFocus: false);
            }
            else
            {
                if (!_items.SelectedItems.Contains(editingEntry) || _items.SelectedItems.Count != 1)
                {
                    _items.SelectedItems.Clear();
                    _items.SelectedItem = editingEntry;
                }
                _items.ScrollIntoView(editingEntry);
                _items.UpdateLayout();
                foreach (var item in _items.Items)
                {
                    if (_items.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem container)
                    {
                        container.ApplyTemplate();
                        container.UpdateLayout();
                        if (FindEntryName(container) is { } label)
                            label.Visibility = ReferenceEquals(item, editingEntry) ? Visibility.Hidden : Visibility.Visible;
                    }
                }
                if (_items.ItemContainerGenerator.ContainerFromItem(editingEntry) is ListBoxItem editingRow &&
                    FindEntryName(editingRow) is { } editingLabel)
                {
                    var (newTitleRect, newHostBounds) = ComputeItemTitleBounds(editingLabel);
                    _renameEditor.UpdateAnchor(newTitleRect, newHostBounds);
                }
            }
        }

        PresentImages(images, null);
        UpdatePinButton();
        if (move) Place();
    }

    private void PresentCategories()
    {
        var visible = !_fence.Collapsed && _fence.Kind == DesktopFenceKind.RecentFiles && _fence.ShowCategoryTabs;
        _categories.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        _categories.Children.Clear();
        foreach (var (category, label) in new[]
        {
            (DesktopRecentCategoryFilter.All, "全部"),
            (DesktopRecentCategoryFilter.Documents, "文档"),
            (DesktopRecentCategoryFilter.Images, "图片"),
            (DesktopRecentCategoryFilter.Archives, "压缩"),
            (DesktopRecentCategoryFilter.AudioVideo, "音视频"),
            (DesktopRecentCategoryFilter.Folders, "文件夹")
        })
        {
            var active = _fence.CategoryFilter == category;
            var button = new Button
            {
                Content = label,
                Margin = new(0, 0, 4, 2),
                Padding = new(9, 2.5, 9, 2.5),
                FontSize = 12,
                Cursor = Cursors.Hand,
                Focusable = false,
                Foreground = active ? Brushes.White : _mutedBrush,
                Background = active ? new SolidColorBrush(Color.FromArgb(175, 52, 123, 233)) : Brushes.Transparent,
                BorderThickness = new(0)
            };
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(11));
            border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(content);
            button.Template = new ControlTemplate(typeof(Button)) { VisualTree = border };
            button.Click += (_, _) => _save(_fence with { CategoryFilter = category });
            _categories.Children.Add(button);
        }
    }

    private GroupStyle GroupPresentation()
    {
        // 自定义轻量透明 Expander 模板，保证浅/深玻璃模式下分组文字和箭头都清晰且精致。
        var headerToggle = new FrameworkElementFactory(typeof(ToggleButton));
        headerToggle.SetBinding(ContentControl.ContentProperty, new Binding(nameof(Expander.Header))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent)
        });
        headerToggle.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(Expander.IsExpanded))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent),
            Mode = BindingMode.TwoWay
        });
        headerToggle.SetValue(CursorProperty, Cursors.Hand);
        headerToggle.SetValue(FocusableProperty, false);
        headerToggle.SetResourceReference(ForegroundProperty, "FenceMuted");

        var headerPanel = new FrameworkElementFactory(typeof(StackPanel));
        headerPanel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        headerPanel.SetValue(BackgroundProperty, Brushes.Transparent);
        headerPanel.SetValue(MarginProperty, new Thickness(3, 5, 3, 4));
        var arrow = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        arrow.Name = "GroupArrow";
        arrow.SetValue(WidthProperty, 10.0);
        arrow.SetValue(HeightProperty, 10.0);
        arrow.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M 2,3 L 5,7 L 8,3"));
        arrow.SetValue(Shape.StrokeThicknessProperty, 1.35);
        arrow.SetValue(Shape.StrokeStartLineCapProperty, PenLineCap.Round);
        arrow.SetValue(Shape.StrokeEndLineCapProperty, PenLineCap.Round);
        arrow.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        arrow.SetValue(MarginProperty, new Thickness(2, 0, 5, 0));
        arrow.SetResourceReference(Shape.StrokeProperty, "FenceMuted");
        var text = new FrameworkElementFactory(typeof(ContentPresenter));
        text.SetValue(ContentPresenter.ContentSourceProperty, "Content");
        text.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "FenceMuted");
        text.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        headerPanel.AppendChild(arrow);
        headerPanel.AppendChild(text);
        var toggleTemplate = new ControlTemplate(typeof(ToggleButton)) { VisualTree = headerPanel };
        var toggleCollapsedTrigger = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = false };
        toggleCollapsedTrigger.Setters.Add(new Setter(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M 3,2 L 7,5 L 3,8"), "GroupArrow"));
        toggleTemplate.Triggers.Add(toggleCollapsedTrigger);
        headerToggle.SetValue(TemplateProperty, toggleTemplate);

        var stack = new FrameworkElementFactory(typeof(StackPanel));
        stack.AppendChild(headerToggle);
        // Expander 属于 HeaderedContentControl，其子级 ItemsPresenter 位于 Content 中，模板体必须使用 ContentPresenter 承载。
        var items = new FrameworkElementFactory(typeof(ContentPresenter));
        items.Name = "GroupItems";
        items.SetValue(ContentPresenter.ContentSourceProperty, "Content");
        stack.AppendChild(items);
        var expanderTemplate = new ControlTemplate(typeof(Expander)) { VisualTree = stack };
        var collapsedTrigger = new Trigger { Property = Expander.IsExpandedProperty, Value = false };
        collapsedTrigger.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed, "GroupItems"));
        expanderTemplate.Triggers.Add(collapsedTrigger);

        var expander = new FrameworkElementFactory(typeof(Expander));
        expander.SetValue(TemplateProperty, expanderTemplate);
        expander.SetValue(Expander.IsExpandedProperty, true);
        expander.SetValue(FontSizeProperty, 12.0);
        expander.SetResourceReference(ForegroundProperty, "FenceMuted");
        expander.AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender is not Expander { DataContext: CollectionViewGroup group } control ||
                group.Name is not string title) return;
            control.Header = $"{title} ({group.ItemCount})";
            control.IsExpanded = !_collapsedGroups.Contains(title);
            control.Expanded += (_, _) => _collapsedGroups.Remove(title);
            control.Collapsed += (_, _) => _collapsedGroups.Add(title);
        }));
        expander.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        var style = new Style(typeof(GroupItem));
        style.Setters.Add(new Setter(TemplateProperty, new ControlTemplate(typeof(GroupItem)) { VisualTree = expander }));
        return new GroupStyle { ContainerStyle = style, Panel = new ItemsPanelTemplate(new FrameworkElementFactory(
            _fence.ViewMode == DesktopFenceViewMode.CompactList ? typeof(StackPanel) : typeof(WrapPanel))) };
    }

    internal static double IconSize(DesktopFenceViewMode mode) => mode == DesktopFenceViewMode.CompactList ? 18 : 40;

    private void SetItemTemplate()
    {
        var compact = _fence.ViewMode == DesktopFenceViewMode.CompactList;
        var size = IconSize(_fence.ViewMode);
        var tiles = new FrameworkElementFactory(typeof(StackPanel));
        tiles.SetValue(StackPanel.OrientationProperty, compact ? Orientation.Horizontal : Orientation.Vertical);
        if (!compact) tiles.SetValue(WidthProperty, size + 42);
        tiles.SetValue(MarginProperty, compact ? new Thickness(2, 1.5, 2, 1.5) : new Thickness(3, 4, 3, 4));

        var icon = new FrameworkElementFactory(typeof(Image));
        icon.SetBinding(Image.SourceProperty, new Binding(nameof(FenceEntry.Image)));
        icon.SetValue(WidthProperty, size);
        icon.SetValue(HeightProperty, size);
        icon.SetValue(RenderOptions.BitmapScalingModeProperty, BitmapScalingMode.HighQuality);
        tiles.AppendChild(icon);

        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new Binding("Icon.Name"));
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        name.SetValue(TextBlock.TextAlignmentProperty, compact ? TextAlignment.Left : TextAlignment.Center);
        name.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        name.SetValue(FontSizeProperty, compact ? 12.5 : 12.0);
        name.SetValue(MarginProperty, compact ? new Thickness(7, 0, 2, 0) : new Thickness(0, 3, 0, 0));
        if (!compact)
        {
            name.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
            name.SetValue(MaxHeightProperty, 34.0);
        }
        tiles.AppendChild(name);

        name.Name = "FenceEntryName";
        var template = new DataTemplate { VisualTree = tiles };
        var pinned = new DataTrigger { Binding = new Binding(nameof(FenceEntry.Pinned)), Value = true };
        pinned.Setters.Add(new Setter(TextBlock.FontWeightProperty, FontWeights.SemiBold, "FenceEntryName"));
        template.Triggers.Add(pinned);
        _items.ItemTemplate = template;
        _items.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(compact ? typeof(VirtualizingStackPanel) : typeof(WrapPanel)));
    }

    private void RefreshCut()
    {
        foreach (var entry in _entries) entry.SetCut(_files.IsCut(entry.Icon.Target));
    }

    private void ApplyItemContainerStyle()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "ItemBorder";
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        border.SetValue(Border.PaddingProperty, new Thickness(4, 2, 4, 2));
        border.SetValue(Border.MarginProperty, new Thickness(1, 0.5, 1, 0.5));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);

        var itemTemplate = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = border };
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("FenceItemHover"), "ItemBorder"));
        var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("FenceItemSelected"), "ItemBorder"));
        itemTemplate.Triggers.Add(hover);
        itemTemplate.Triggers.Add(selected);

        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(ToolTipProperty, new Binding("Icon.Name")));
        style.Setters.Add(new Setter(OpacityProperty, new Binding(nameof(FenceEntry.IconOpacity))));
        style.Setters.Add(new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        style.Setters.Add(new Setter(FocusVisualStyleProperty, null));
        style.Setters.Add(new Setter(TemplateProperty, itemTemplate));
        _items.ItemContainerStyle = style;
    }

    private void ApplySurface()
    {
        var highContrast = SystemParameters.HighContrast;
        var baseColor = _fence.ColorHex is { } hex ? ColorBrush(hex).Color : _fence.Surface switch
        {
            DesktopFenceSurface.GlassLight => Color.FromRgb(227, 234, 243),
            DesktopFenceSurface.FrostedSlate => Color.FromRgb(46, 54, 68),
            _ => Color.FromRgb(36, 44, 56)
        };
        var alpha = (byte)Math.Round(Math.Clamp(_fence.Opacity, .25, 1) * 255);
        var light = (baseColor.R * 299 + baseColor.G * 587 + baseColor.B * 114) >= 155_000;
        if (highContrast)
        {
            _frame.Background = SystemColors.WindowBrush;
            _frame.BorderBrush = SystemColors.WindowTextBrush;
            _foregroundBrush = SystemColors.WindowTextBrush;
            _mutedBrush = SystemColors.WindowTextBrush;
            _hoverBrush = SystemColors.ControlBrush;
            _selectionBrush = SystemColors.HighlightBrush;
        }
        else
        {
            _frame.Background = new SolidColorBrush(Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
            var ink = light ? Color.FromRgb(26, 33, 43) : Color.FromRgb(246, 247, 249);
            Brush Tint(byte opacity) => new SolidColorBrush(Color.FromArgb(opacity, ink.R, ink.G, ink.B));
            _frame.BorderBrush = Tint(80);
            _captionSeparator.Background = Tint(46);
            _footerSeparator.Background = Tint(40);
            _foregroundBrush = Tint(255);
            _mutedBrush = Tint(215);
            _hoverBrush = Tint(36);
            _selectionBrush = new SolidColorBrush(Color.FromArgb(108, 52, 123, 210));
        }

        Resources["FenceMuted"] = _mutedBrush;
        Resources["FenceToolHover"] = _hoverBrush;
        Resources["FenceItemHover"] = _hoverBrush;
        Resources["FenceItemSelected"] = _selectionBrush;

        _title.Foreground = _foregroundBrush;
        _items.Foreground = _foregroundBrush;
        foreach (var child in _top.Children.OfType<Button>().Concat(_leftTools.Children.OfType<Button>())) child.Foreground = _foregroundBrush;
        foreach (var panel in _footer.Children.OfType<StackPanel>())
            foreach (var child in panel.Children.OfType<Button>())
                child.Foreground = _foregroundBrush;

        if (_collapseButton != null)
            SetButtonGlyph(_collapseButton, _fence.Collapsed ? GlyphCollapseDown : GlyphCollapseUp, _fence.Collapsed ? "展开格子" : "收起格子");
        if (_lockButton != null)
        {
            SetButtonGlyph(_lockButton, _fence.Locked ? GlyphLocked : GlyphUnlocked, _fence.Locked ? "解锁位置" : "锁定位置");
            _lockButton.Foreground = _fence.Locked ? new SolidColorBrush(Color.FromRgb(114, 184, 255)) : _foregroundBrush;
        }

        if (_categories.Visibility == Visibility.Visible) PresentCategories();
    }

    private static void SetButtonGlyph(Button button, string data, string tooltip)
    {
        if (button.Content is Canvas canvas && canvas.Children.OfType<System.Windows.Shapes.Path>().FirstOrDefault() is { } path)
            path.Data = Geometry.Parse(data);
        button.ToolTip = tooltip;
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
    }

    private nint WindowMessage(nint hwnd, int message, nint wp, nint lp, ref bool handled)
    {
        switch (message)
        {
            case 0x0021: // WM_MOUSEACTIVATE：拖动标题栏或不涉及键盘编辑时尽量不抢系统激活态，防止焦点抖动。
                if (_moveDrag != null) { handled = true; return 3; }
                return 0;
            case 0x0112 when ((int)wp & 0xFFF0) == 0xF020: // 屏蔽系统最小化指令，避免被误最小化。
                handled = true;
                return 0;
            case 0x0083:
                handled = true;
                return 0;
            case 0x0020 when wp == hwnd && !_fence.Locked && !_fence.Collapsed && DesktopDisplay.TrySetResizeCursor(lp):
                handled = true;
                return 1;
            case 0x0084:
                handled = true;
                return DesktopDisplay.ResizeHitTest(hwnd, lp, !_fence.Locked && !_fence.Collapsed);
            case 0x0214 or 0x0216 when !_fence.Locked:
                if (_placing || lp == 0) break;
                _setInteracting(_fence.Id, true);
                var proposed = Marshal.PtrToStructure<NativeBounds>(lParamOrLp(lp));
                var screen = Screen.FromPoint(new(proposed.Left + (proposed.Right - proposed.Left) / 2,
                    proposed.Top + (proposed.Bottom - proposed.Top) / 2));
                var dpi = DesktopDisplay.Dpi(screen);
                var work = screen.WorkingArea;
                var edges = message == 0x0216 ? FenceEdges.None : (int)wp switch
                {
                    1 => FenceEdges.Left, 2 => FenceEdges.Right, 3 => FenceEdges.Top, 4 => FenceEdges.Top | FenceEdges.Left,
                    5 => FenceEdges.Top | FenceEdges.Right, 6 => FenceEdges.Bottom, 7 => FenceEdges.Bottom | FenceEdges.Left,
                    8 => FenceEdges.Bottom | FenceEdges.Right, _ => FenceEdges.None
                };
                var (snapped, guides) = FenceSnapEngine.SnapWithGuides(
                    new(proposed.Left, proposed.Top, proposed.Right, proposed.Bottom),
                    new(work.Left, work.Top, work.Right, work.Bottom), _neighbors(_fence.Id), edges,
                    (int)Math.Round(8 * dpi), (int)Math.Round(190 * dpi), (int)Math.Round(114 * dpi));
                Marshal.StructureToPtr(new NativeBounds(snapped.Left, snapped.Top, snapped.Right, snapped.Bottom), lp, false);
                _guides.ShowGuides(screen, guides);
                _geometryChanged = true;
                if (message == 0x0216) _wasMoving = true;
                handled = true;
                return 1;
            case 0x0232:
                _guides.Clear();
                _setInteracting(_fence.Id, false);
                if (_geometryChanged)
                {
                    var moved = _wasMoving;
                    _geometryChanged = false;
                    _wasMoving = false;
                    SavePlacementSilent(updateScreenBinding: moved);
                }
                break;
        }
        return 0;

        static nint lParamOrLp(nint value) => value;
    }

    private void SavePlacementSilent(bool updateScreenBinding)
    {
        var screen = Screen.FromHandle(Handle);
        var dpi = DesktopDisplay.Dpi(screen);
        var rect = DesktopDisplay.Bounds(Handle);
        // 单纯缩放窗口不借机改写旧格子的原屏绑定或补绑物理身份。
        var updated = _fence with
        {
            Monitor = updateScreenBinding ? screen.DeviceName : _fence.Monitor,
            MonitorDeviceId = updateScreenBinding ? DesktopDisplay.DeviceIdFor(screen) : _fence.MonitorDeviceId,
            Left = (rect.Left - screen.WorkingArea.Left) / dpi,
            Top = (rect.Top - screen.WorkingArea.Top) / dpi,
            Width = rect.Width / dpi,
            Height = _fence.Collapsed || rect.Height / dpi < 114 ? _fence.Height : rect.Height / dpi
        };
        _fence = updated;
        _saveSilent(updated);
    }

    internal void Place(DesktopDisplaySnapshot? displays = null)
    {
        if (Handle == 0) return;
        var snapshot = displays ?? DesktopDisplay.CaptureSnapshot();
        var entry = snapshot.Match(_fence.Monitor, _fence.MonitorDeviceId, out _);
        if (entry == null) return;
        var screen = entry.Screen;
        var dpi = entry.Scale;
        var area = screen.WorkingArea;
        var width = (int)Math.Round(Math.Min(_fence.Width * dpi, area.Width));
        var height = (int)Math.Round(Math.Min((_fence.Collapsed ? CollapsedHeight : _fence.Height) * dpi, area.Height));
        var x = area.Left + (int)Math.Clamp(Math.Round(_fence.Left * dpi), 0, Math.Max(0, area.Width - width));
        var y = area.Top + (int)Math.Clamp(Math.Round(_fence.Top * dpi), 0, Math.Max(0, area.Height - height));
        _placing = true;
        try { DesktopDisplay.Move(Handle, x, y, width, height); }
        finally { _placing = false; }
    }

    private const string GlyphCollapseUp = "M 3,9 L 7,5 L 11,9";
    private const string GlyphCollapseDown = "M 3,5 L 7,9 L 11,5";
    private const string GlyphUnlocked = "M 4.5,6.5 V 4.5 A 2.5,2.5 0 0 1 9.3,3.6 M 3.5,6.5 H 10.5 V 12 H 3.5 Z";
    private const string GlyphLocked = "M 4.5,6.5 V 4.5 A 2.5,2.5 0 0 1 9.5,4.5 V 6.5 M 3.5,6.5 H 10.5 V 12 H 3.5 Z";
    private const string GlyphPlus = "M 3,7 H 11 M 7,3 V 11";
    private const string GlyphPalette = "M 7,1.5 A 5.5,5.5 0 1 0 12.2,8.8 C 11.4,8.6 10.5,8.2 10.5,7.3 C 10.5,6.6 11.2,6.2 11.8,5.8 A 5.5,5.5 0 0 0 7,1.5 Z";
    private const string GlyphMore = "M 2.5,7 H 3.2 M 6.6,7 H 7.4 M 10.8,7 H 11.5";
    private const string GlyphTrash = "M 2.5,3.5 H 11.5 M 5,3.5 V 2 H 9 V 3.5 M 4,3.5 L 4.5,12 H 9.5 L 10,3.5";
    private const string GlyphTop = "M 3,2.5 H 11 M 7,12 V 5 M 4,8 L 7,5 L 10,8";
    private const string GlyphSort = "M 2,3.5 H 9 M 2,7 H 7 M 2,10.5 H 5 M 10.5,3 V 11 M 8.5,9 L 10.5,11 L 12.5,9";
    private const string GlyphGrid = "M 2,2 H 6 V 6 H 2 Z M 8,2 H 12 V 6 H 8 Z M 2,8 H 6 V 12 H 2 Z M 8,8 H 12 V 12 H 8 Z";

    private const string GlyphUnpin = GlyphTop + " M 2,11 L 12,3";
    private const string GlyphClose = "M 3,3 L 11,11 M 11,3 L 3,11";
    private const string GlyphList = "M 2,3.5 H 3 M 5,3.5 H 12 M 2,7 H 3 M 5,7 H 12 M 2,10.5 H 3 M 5,10.5 H 12";

    internal void PresentImages(IReadOnlyDictionary<string, ImageSource?> images, IReadOnlySet<string>? changed)
    {
        foreach (var entry in _entries)
            if (changed == null || changed.Contains(entry.Icon.Target)) entry.SetImage(images.GetValueOrDefault(entry.Icon.Target));
    }

    private sealed class FenceEntry(DesktopIcon icon, ImageSource? image, DesktopTimeBand band, bool pinned) : INotifyPropertyChanged
    {
        public DesktopIcon Icon { get; } = icon;
        public double IconOpacity { get; private set; } = 1;
        public void SetCut(bool cut)
        {
            var opacity = cut ? 0.5 : 1;
            if (opacity == IconOpacity) return;
            IconOpacity = opacity;
            PropertyChanged?.Invoke(this, new(nameof(IconOpacity)));
        }
        public ImageSource? Image { get; private set; } = image;
        public DesktopTimeBand Band { get; } = band;
        public bool Pinned { get; } = pinned;
        public event PropertyChangedEventHandler? PropertyChanged;

        internal bool SameItem(FenceEntry other) => Icon == other.Icon && Band == other.Band && Pinned == other.Pinned;

        internal void SetImage(ImageSource? image)
        {
            if (ReferenceEquals(Image, image)) return;
            Image = image;
            // 图标补齐时更新绑定，保留当前容器、选择及滚动位置。
            PropertyChanged?.Invoke(this, new(nameof(Image)));
        }

        public string GroupTitle => Pinned ? "置顶" : Band switch
        {
            DesktopTimeBand.ThreeDays => "最近三天",
            DesktopTimeBand.Week => "最近一周",
            DesktopTimeBand.Month => "最近一月",
            _ => "超过一月"
        };
    }
    [StructLayout(LayoutKind.Sequential)] private readonly record struct NativeBounds(int Left, int Top, int Right, int Bottom);
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
}
