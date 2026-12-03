using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using QBox.Core.Organization;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

internal sealed class DesktopBoxWindow : Window
{
    private DesktopFence _fence;
    private readonly TextBlock _title = new() { FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center };
    private readonly ListBox _items = new() { Background = Brushes.Transparent, BorderThickness = new(0),
        SelectionMode = SelectionMode.Extended };
    private readonly Border _frame = new() { BorderThickness = new(1), CornerRadius = new(12) };
    private readonly StackPanel _top = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly WrapPanel _footer = new();
    private readonly WrapPanel _categories = new() { Margin = new Thickness(5, 0, 5, 4) };
    private readonly Func<Guid, IReadOnlyList<FenceBounds>> _neighbors;
    private readonly Action<DesktopFence> _save;
    private bool _placing;
    private bool _geometryChanged;
    private Vector? _dragStart;
    private string? _selectOnRelease;
    private FrameworkElement? _rowForDrag;
    private readonly DesktopItemCommands _files;
    private readonly Action<DesktopIcon> _open;
    private readonly Canvas _selectionCanvas = new() { IsHitTestVisible = false };
    private readonly Border _selectionBorder = new() { Background = new SolidColorBrush(Color.FromArgb(65, 36, 113, 238)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(190, 43, 115, 240)), BorderThickness = new(1) };
    private Point? _frameStart;
    private FenceEntry[] _frameSelection = [];
    private FenceEntry[] _entries = [];
    private bool _grouped;
    private readonly HashSet<string> _collapsedGroups = [];

    internal DesktopBoxWindow(DesktopFence fence, Action<DesktopFence> save, Action<Guid, string[]> drop,
        Action<DesktopIcon> open, Action<Guid, string[]> release, Action<Guid> dissolve, DesktopItemCommands files,
        Func<Guid, IReadOnlyList<FenceBounds>> neighbors, Action<DesktopAction> command, Action newNote, Action newTodo)
    {
        _fence = fence;
        _files = files;
        _open = open;
        _neighbors = neighbors;
        _save = save;
        WindowStyle = WindowStyle.None;
        // 分层窗口保留逐像素 Alpha，DWM 可在其下合成透明客户区。
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        MinWidth = 190;
        MinHeight = 34;
        var caption = new Grid { Height = 34, Background = Brushes.Transparent };
        _title.Margin = new Thickness(42, 0, 104, 0);
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        _title.HorizontalAlignment = HorizontalAlignment.Stretch;
        caption.Children.Add(_title);
        caption.Children.Add(_top);
        _top.Children.Add(Button("⌄", "收起或展开", () => _save(_fence with { Collapsed = !_fence.Collapsed })));
        _top.Children.Add(Button("◇", "锁定位置", () => _save(_fence with { Locked = !_fence.Locked })));
        _top.Children.Add(MenuButton("+", "新建", [("新建空白格子", () => command(DesktopAction.NewBox)),
            ("新建便签", newNote), ("新建待办", newTodo)]));
        _top.Children.Add(MenuButton("⋯", "格子设置",
        [
            ("重命名格子", () => EditCaption(caption)),
            ("浅色玻璃", () => _save(_fence with { Surface = DesktopFenceSurface.GlassLight })),
            ("深色玻璃", () => _save(_fence with { Surface = DesktopFenceSurface.GlassDark })),
            ("雾灰磨砂", () => _save(_fence with { Surface = DesktopFenceSurface.FrostedSlate })),
            ("切换分类导航", () => { if (_fence.Kind == DesktopFenceKind.RecentFiles)
                _save(_fence with { ShowCategoryTabs = !_fence.ShowCategoryTabs }); }),
            ("解散格子", () => dissolve(_fence.Id))
        ]));
        var root = new DockPanel();
        DockPanel.SetDock(caption, Dock.Top);
        root.Children.Add(caption);
        DockPanel.SetDock(_categories, Dock.Top);
        root.Children.Add(_categories);
        DockPanel.SetDock(_footer, Dock.Bottom);
        _footer.Children.Add(Button("回收站", "将选中项移入回收站", () => _files.Recycle(this, Selection())));
        _footer.Children.Add(Button("回顶部", "滚动到顶部", () =>
        {
            if (_items.Items.Count > 0) _items.ScrollIntoView(_items.Items[0]);
        }));
        _footer.Children.Add(MenuButton("排序", "更改排序",
        [
            ("按时间分组", () => Sort(DesktopFenceSortMode.TimeGrouped)),
            ("手动", () => Sort(DesktopFenceSortMode.Manual)),
            ("名称 ↑", () => Sort(DesktopFenceSortMode.NameAscending)),
            ("名称 ↓", () => Sort(DesktopFenceSortMode.NameDescending)),
            ("大小 ↑", () => Sort(DesktopFenceSortMode.SizeAscending)),
            ("大小 ↓", () => Sort(DesktopFenceSortMode.SizeDescending)),
            ("类型", () => Sort(DesktopFenceSortMode.Type)),
            ("创建时间", () => Sort(DesktopFenceSortMode.CreatedTime)),
            ("修改时间", () => Sort(DesktopFenceSortMode.ModifiedTime))
        ]));
        _footer.Children.Add(MenuButton("视图", "更改视图",
        [
            ("大图标", () => View(DesktopFenceViewMode.LargeIcons)),
            ("中图标", () => View(DesktopFenceViewMode.MediumIcons)),
            ("小图标", () => View(DesktopFenceViewMode.SmallIcons)),
            ("紧凑列表", () => View(DesktopFenceViewMode.CompactList))
        ]));
        root.Children.Add(_footer);
        var body = new Grid();
        body.Children.Add(_items);
        body.Children.Add(_selectionCanvas);
        root.Children.Add(body);
        _frame.Child = root;
        Content = _frame;
        SourceInitialized += (_, _) =>
        {
            ((HwndSource)PresentationSource.FromVisual(this)).AddHook(WindowMessage);
            DesktopDisplay.UpdateFrame(Handle);
            Place();
            ApplyBackdrop();
        };
        MouseEnter += (_, _) => DisplayTools(true);
        MouseLeave += (_, _) => DisplayTools(false);
        caption.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) _save(_fence with { Collapsed = !_fence.Collapsed });
            else if (!_fence.Locked && e.ChangedButton == MouseButton.Left) DragMove();
        };
        DisplayTools(false);

        _items.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _rowForDrag = RowAt(e.OriginalSource);
            if (_rowForDrag == null && IsListBackground(e.OriginalSource))
            {
                _items.Focus();
                _frameStart = e.GetPosition(_items);
                _frameSelection = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? _items.SelectedItems.OfType<FenceEntry>().ToArray() : [];
                if (_frameSelection.Length == 0) _items.UnselectAll();
                _items.CaptureMouse();
                e.Handled = true;
                return;
            }
            _dragStart = _rowForDrag == null ? null : e.GetPosition(null) - new Point();
            _selectOnRelease = null;
            if (_rowForDrag is ListBoxItem { IsSelected: true, Content: FenceEntry item } &&
                Keyboard.Modifiers == ModifierKeys.None && _items.SelectedItems.Count > 1)
            {
                _selectOnRelease = item.Icon.Target;
                e.Handled = true;
            }
        };
        _items.PreviewMouseLeftButtonUp += (_, _) =>
        {
            EndFrameSelection();
            if (_selectOnRelease != null && _rowForDrag is ListBoxItem { Content: FenceEntry entry })
                _items.SelectedItem = entry;
            _rowForDrag = null;
            _selectOnRelease = null;
            _dragStart = null;
        };
        _items.PreviewMouseMove += (_, e) =>
        {
            if (_frameStart is { } frameStart && e.LeftButton == MouseButtonState.Pressed)
            {
                UpdateFrameSelection(new Rect(frameStart, e.GetPosition(_items)));
                return;
            }
            if (e.LeftButton != MouseButtonState.Pressed || _dragStart is not { } start ||
                (e.GetPosition(null) - new Point() - start).Length < SystemParameters.MinimumHorizontalDragDistance) return;
            _dragStart = null;
            _selectOnRelease = null;
            var selection = Selection();
            if (selection.Length != 0)
                DragDrop.DoDragDrop(_items, new DataObject(DesktopCanvasWindow.IconDragFormat, selection.Select(icon => icon.Target).ToArray()),
                    DragDropEffects.Link);
        };
        _items.LostMouseCapture += (_, _) => EndFrameSelection();
        _items.MouseDoubleClick += (_, e) =>
        {
            if (RowAt(e.OriginalSource) is { Content: FenceEntry entry }) _open(entry.Icon);
        };
        _items.PreviewMouseRightButtonUp += (_, e) =>
        {
            if (RowAt(e.OriginalSource) is not { } row) return;
            if (!row.IsSelected) _items.SelectedItem = row.Content;
            row.Focus();
            var selection = Selection();
            var at = PointToScreen(e.GetPosition(this));
            e.Handled = _files.ShowMenu(this, selection, at, () => release(_fence.Id, selection.Select(icon => icon.Target).ToArray()));
        };
        PreviewKeyDown += (_, e) => _files.Key(this, e, Selection(), _items.SelectAll,
            _items.ItemContainerGenerator.ContainerFromItem(_items.SelectedItem) as FrameworkElement ?? _items);
        AllowDrop = true;
        DragOver += (_, e) =>
        {
            e.Effects = DesktopCanvasWindow.DragTargets(e.Data) is { Length: > 0 } ? DragDropEffects.Link : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += (_, e) =>
        {
            if (DesktopCanvasWindow.DragTargets(e.Data) is { Length: > 0 } paths)
            {
                if (_fence.SortMode == DesktopFenceSortMode.Manual && RowAt(e.OriginalSource) is { Content: FenceEntry entry } &&
                    paths.All(path => _items.Items.OfType<FenceEntry>().Any(item => item.Icon.Target.Equals(path, StringComparison.OrdinalIgnoreCase))))
                    Reorder(paths, entry.Icon.Target);
                else drop(_fence.Id, paths);
            }
            e.Handled = true;
        };
    }

    internal nint Handle => new WindowInteropHelper(this).Handle;
    internal Guid FenceId => _fence.Id;

    private void EditCaption(Grid caption)
    {
        var editor = new TextBox { Text = _fence.Name, MaxLength = 80, VerticalContentAlignment = VerticalAlignment.Center };
        _title.Visibility = Visibility.Hidden;
        caption.Children.Add(editor);
        editor.Focus();
        editor.SelectAll();
        void Finish(bool saveName)
        {
            if (!caption.Children.Contains(editor)) return;
            caption.Children.Remove(editor);
            _title.Visibility = Visibility.Visible;
            if (saveName && editor.Text.Trim() is { Length: > 0 } name) _save(_fence with { Name = name });
        }
        editor.LostKeyboardFocus += (_, _) => Finish(false);
        editor.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape)) return;
            e.Handled = true;
            Finish(e.Key == Key.Enter);
        };
    }

    private ListBoxItem? RowAt(object origin) => origin is DependencyObject visual
        ? ItemsControl.ContainerFromElement(_items, visual) as ListBoxItem : null;

    private bool IsListBackground(object origin)
    {
        for (var element = origin as DependencyObject; element != null && !ReferenceEquals(element, _items);
             element = element is Visual ? VisualTreeHelper.GetParent(element) : null)
            if (element is System.Windows.Controls.Primitives.ScrollBar or System.Windows.Controls.Primitives.Thumb) return false;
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

    private DesktopIcon[] Selection() => _items.SelectedItems.OfType<FenceEntry>().Select(entry => entry.Icon).ToArray();

    private void Reorder(string[] paths, string before)
    {
        var set = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (set.Contains(before)) return;
        var order = _items.Items.OfType<FenceEntry>().Select(item => item.Icon.Target).Where(path => !set.Contains(path)).ToList();
        var insert = order.FindIndex(path => path.Equals(before, StringComparison.OrdinalIgnoreCase));
        order.InsertRange(insert < 0 ? order.Count : insert, paths);
        _save(_fence with { ManualOrder = [.. order] });
    }

    private void Sort(DesktopFenceSortMode sort) => _save(_fence with { SortMode = sort });
    private void View(DesktopFenceViewMode view) => _save(_fence with { ViewMode = view });

    private static Button Button(string label, string tooltip, Action invoke)
    {
        var button = new Button { Content = label, ToolTip = tooltip, Padding = new(5, 3, 5, 3), Cursor = Cursors.Hand,
            Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromArgb(64, 43, 49, 60)),
            BorderThickness = new(0), Margin = new(1), Focusable = false };
        button.Click += (_, _) => invoke();
        return button;
    }

    private static Button MenuButton(string label, string tip, (string Label, Action Invoke)[] entries)
    {
        var menu = new ContextMenu();
        foreach (var (text, invoke) in entries)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => invoke();
            menu.Items.Add(item);
        }
        var button = Button(label, tip, () =>
        {
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        });
        menu.PlacementTarget = button;
        return button;
    }

    private void DisplayTools(bool visible)
    {
        _top.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
        _title.Margin = visible ? new Thickness(106, 0, 106, 0) : new Thickness(6, 0, 6, 0);
        _footer.Visibility = _fence.Collapsed ? Visibility.Collapsed : visible ? Visibility.Visible : Visibility.Hidden;
    }

    internal void Present(DesktopFence fence, DesktopIcon[] items, IReadOnlyDictionary<string, ImageSource?> images)
    {
        var selected = Selection().Select(icon => icon.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var move = _fence.Monitor != fence.Monitor || _fence.Left != fence.Left || _fence.Top != fence.Top ||
            _fence.Width != fence.Width || _fence.Height != fence.Height || _fence.Collapsed != fence.Collapsed;
        var view = _items.ItemTemplate == null || _fence.ViewMode != fence.ViewMode;
        var surface = _fence.Surface != fence.Surface || _fence.Opacity != fence.Opacity;
        _fence = fence;
        _title.Text = fence.Name;
        _items.Visibility = fence.Collapsed ? Visibility.Collapsed : Visibility.Visible;
        PresentCategories();
        DisplayTools(IsMouseOver);
        if (view) SetItemTemplate();
        var group = _fence.SortMode == DesktopFenceSortMode.TimeGrouped;
        var now = DateTimeOffset.Now;
        var entries = items.Where(icon => _fence.Kind != DesktopFenceKind.RecentFiles || DesktopItemOrganizer.Matches(icon, _fence.CategoryFilter))
            .Select(icon => new FenceEntry(icon, images.GetValueOrDefault(icon.Target), DesktopItemOrganizer.TimeBand(icon, now))).ToArray();
        if (!_entries.SequenceEqual(entries) || _grouped != group || view)
        {
            _entries = entries;
            _grouped = group;
            _items.GroupStyle.Clear();
            if (group)
            {
                var groups = new ListCollectionView(entries);
                groups.GroupDescriptions.Add(new PropertyGroupDescription(nameof(FenceEntry.Band)));
                _items.GroupStyle.Add(GroupPresentation());
                _items.ItemsSource = groups;
            }
            else _items.ItemsSource = entries;
            foreach (var entry in entries.Where(item => selected.Contains(item.Icon.Target))) _items.SelectedItems.Add(entry);
        }
        if (move) Place();
        if (surface) ApplyBackdrop();
    }

    private void PresentCategories()
    {
        var visible = !_fence.Collapsed && _fence.Kind == DesktopFenceKind.RecentFiles && _fence.ShowCategoryTabs;
        _categories.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        _categories.Children.Clear();
        foreach (var (category, label) in new[] { (DesktopRecentCategoryFilter.All, "全部"), (DesktopRecentCategoryFilter.Folders, "文件夹"),
            (DesktopRecentCategoryFilter.Documents, "文档"), (DesktopRecentCategoryFilter.Archives, "压缩") })
        {
            var button = Button(label, label, () => _save(_fence with { CategoryFilter = category }));
            button.Foreground = _title.Foreground;
            button.Background = _fence.CategoryFilter == category ? new SolidColorBrush(Color.FromArgb(90, 52, 123, 233)) : Brushes.Transparent;
            _categories.Children.Add(button);
        }
    }

    private GroupStyle GroupPresentation()
    {
        var expander = new FrameworkElementFactory(typeof(Expander));
        expander.SetValue(Expander.IsExpandedProperty, true);
        expander.SetValue(FrameworkElement.MarginProperty, new Thickness(3, 2, 3, 2));
        expander.AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender is not Expander { DataContext: CollectionViewGroup group } control ||
                group.Name is not DesktopTimeBand band) return;
            var title = band switch { DesktopTimeBand.ThreeDays => "最近三天", DesktopTimeBand.Week => "最近一周",
                DesktopTimeBand.Month => "最近一月", _ => "超过一月" };
            control.Header = $"{title} ({group.ItemCount})";
            control.IsExpanded = !_collapsedGroups.Contains(title);
            control.Expanded += (_, _) => _collapsedGroups.Remove(title);
            control.Collapsed += (_, _) => _collapsedGroups.Add(title);
        }));
        expander.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        var style = new Style(typeof(GroupItem));
        style.Setters.Add(new Setter(TemplateProperty, new ControlTemplate(typeof(GroupItem)) { VisualTree = expander }));
        // 时间分组独占整行，组内项目继续由当前视图的列表或图标面板排列。
        return new GroupStyle { ContainerStyle = style, Panel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(StackPanel))) };
    }

    private void SetItemTemplate()
    {
        var compact = _fence.ViewMode == DesktopFenceViewMode.CompactList;
        var size = _fence.ViewMode switch { DesktopFenceViewMode.LargeIcons => 46.0, DesktopFenceViewMode.MediumIcons => 32.0,
            DesktopFenceViewMode.SmallIcons => 24.0, _ => 16.0 };
        var tiles = new FrameworkElementFactory(typeof(StackPanel));
        tiles.SetValue(StackPanel.OrientationProperty, compact ? Orientation.Horizontal : Orientation.Vertical);
        if (!compact) tiles.SetValue(WidthProperty, size + 40);
        tiles.SetValue(MarginProperty, new Thickness(3, 2, 3, 2));
        var icon = new FrameworkElementFactory(typeof(Image));
        icon.SetBinding(Image.SourceProperty, new System.Windows.Data.Binding(nameof(FenceEntry.Image)));
        icon.SetValue(WidthProperty, size);
        icon.SetValue(HeightProperty, size);
        tiles.AppendChild(icon);
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Icon.Name"));
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        name.SetValue(TextBlock.TextAlignmentProperty, compact ? TextAlignment.Left : TextAlignment.Center);
        name.SetValue(MarginProperty, compact ? new Thickness(5, 0, 0, 0) : new Thickness(0, 2, 0, 0));
        tiles.AppendChild(name);
        _items.ItemTemplate = new DataTemplate { VisualTree = tiles };
        _items.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(compact ? typeof(VirtualizingStackPanel) : typeof(WrapPanel)));
        ScrollViewer.SetHorizontalScrollBarVisibility(_items, ScrollBarVisibility.Disabled);
    }

    private void ApplyBackdrop()
    {
        var dark = _fence.Surface != DesktopFenceSurface.GlassLight;
        var frost = _fence.Surface == DesktopFenceSurface.FrostedSlate;
        var highContrast = SystemParameters.HighContrast;
        var brush = highContrast ? SystemColors.WindowBrush : new SolidColorBrush(Color.FromArgb(
            (byte)Math.Round(_fence.Opacity * 255), dark ? (byte)37 : (byte)241, dark ? (byte)43 : (byte)246, dark ? (byte)55 : (byte)252));
        var active = Handle != 0 && DesktopDisplay.SupportsBackdrop && DesktopDisplay.EnableBackdrop(this, dark);
        _frame.Background = active ? new SolidColorBrush(Color.FromArgb((byte)Math.Round((_fence.Opacity - .35) * 180),
            dark ? (byte)21 : (byte)246, dark ? (byte)27 : (byte)251, frost ? (byte)68 : dark ? (byte)39 : (byte)255)) : brush;
        var foreground = highContrast ? SystemColors.WindowTextBrush : dark ? Brushes.White : Brushes.Black;
        _items.Foreground = foreground;
        _title.Foreground = foreground;
        _frame.BorderBrush = new SolidColorBrush(Color.FromArgb(110, 255, 255, 255));
    }

    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            case 0x0083:
                // 绘制区域与 HWND 外边界重合，磁吸按用户实际看见的描边对齐。
                handled = true;
                return 0;
            case 0x0084 when !_fence.Locked && !_fence.Collapsed:
                var rect = DesktopDisplay.Bounds(hwnd);
                var x = (short)((long)lParam & 0xffff);
                var y = (short)(((long)lParam >> 16) & 0xffff);
                var margin = (int)Math.Round(6 * DesktopDisplay.Dpi(Screen.FromHandle(hwnd)));
                var horizontal = x - rect.Left < margin ? -1 : rect.Right - x <= margin ? 1 : 0;
                var vertical = y - rect.Top < margin ? -1 : rect.Bottom - y <= margin ? 1 : 0;
                var hit = (horizontal, vertical) switch
                {
                    (-1, -1) => 13, (0, -1) => 12, (1, -1) => 14,
                    (-1, 0) => 10, (1, 0) => 11, (-1, 1) => 16, (0, 1) => 15, (1, 1) => 17, _ => 0
                };
                handled = true;
                return hit == 0 ? 1 : hit;
            case 0x0084:
                handled = true;
                return 1;
            case 0x0214 or 0x0216 when !_fence.Locked:
                if (_placing || lParam == 0) break;
                var proposed = Marshal.PtrToStructure<NativeBounds>(lParam);
                var screen = Screen.FromPoint(new(proposed.Left + (proposed.Right - proposed.Left) / 2,
                    proposed.Top + (proposed.Bottom - proposed.Top) / 2));
                var dpi = DesktopDisplay.Dpi(screen);
                var work = screen.WorkingArea;
                var edges = message == 0x0216 ? FenceEdges.None : (int)wParam switch
                {
                    1 => FenceEdges.Left, 2 => FenceEdges.Right, 3 => FenceEdges.Top, 4 => FenceEdges.Top | FenceEdges.Left,
                    5 => FenceEdges.Top | FenceEdges.Right, 6 => FenceEdges.Bottom, 7 => FenceEdges.Bottom | FenceEdges.Left,
                    8 => FenceEdges.Bottom | FenceEdges.Right, _ => FenceEdges.None
                };
                var snapped = FenceSnapEngine.Snap(new(proposed.Left, proposed.Top, proposed.Right, proposed.Bottom),
                    new(work.Left, work.Top, work.Right, work.Bottom), _neighbors(_fence.Id), edges, (int)Math.Round(8 * dpi),
                    (int)Math.Round(190 * dpi), (int)Math.Round(114 * dpi));
                Marshal.StructureToPtr(new NativeBounds(snapped.Left, snapped.Top, snapped.Right, snapped.Bottom), lParam, false);
                _geometryChanged = true;
                handled = true;
                return 1;
            case 0x0232 when _geometryChanged:
                _geometryChanged = false;
                SavePlacement();
                break;
        }
        return 0;
    }

    private void SavePlacement()
    {
        var screen = Screen.FromHandle(Handle);
        var dpi = DesktopDisplay.Dpi(screen);
        var rect = DesktopDisplay.Bounds(Handle);
        _save(_fence with { Monitor = screen.DeviceName, Left = (rect.Left - screen.WorkingArea.Left) / dpi,
            Top = (rect.Top - screen.WorkingArea.Top) / dpi, Width = rect.Width / dpi,
            Height = _fence.Collapsed ? _fence.Height : rect.Height / dpi });
    }

    private void Place()
    {
        if (Handle == 0) return;
        var screen = Screen.AllScreens.FirstOrDefault(item => item.DeviceName == _fence.Monitor) ?? Screen.PrimaryScreen!;
        var dpi = DesktopDisplay.Dpi(screen);
        var area = screen.WorkingArea;
        var width = (int)Math.Round(Math.Min(_fence.Width * dpi, area.Width));
        var height = (int)Math.Round(Math.Min((_fence.Collapsed ? 34 : _fence.Height) * dpi, area.Height));
        var x = area.Left + (int)Math.Clamp(Math.Round(_fence.Left * dpi), 0, area.Width - width);
        var y = area.Top + (int)Math.Clamp(Math.Round(_fence.Top * dpi), 0, area.Height - height);
        _placing = true;
        try { DesktopDisplay.Place(Handle, x, y, width, height); }
        finally { _placing = false; }
    }

    private sealed record FenceEntry(DesktopIcon Icon, ImageSource? Image, DesktopTimeBand Band);
    [StructLayout(LayoutKind.Sequential)] private readonly record struct NativeBounds(int Left, int Top, int Right, int Bottom);
}
