using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using QBox.Core.Organization;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopBoxWindow : Window
{
    private readonly Action<DesktopBox> _save;
    private readonly Action<Guid> _remove;
    private readonly Action<Guid, string[]> _drop;
    private readonly Action<DesktopReference> _open;
    private readonly Action<string> _reveal;
    private readonly Func<Guid, DesktopGroup?> _group;
    private readonly Func<DesktopBox, DesktopReference[]>? _organizedIcons;
    private readonly Action<Guid, string[]>? _organizeDrop;
    private (Point Position, DesktopReference Item)? _dragStart;
    private readonly ListBox _items = new();
    private readonly TextBlock _caption = new() { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 4, 8, 4) };
    private readonly Button _back = new() { Content = "‹", ToolTip = "返回上一级", Visibility = Visibility.Collapsed };
    private readonly DispatcherTimer _positionTimer;
    private readonly DispatcherTimer _folderTimer;
    private FileSystemWatcher? _watcher;
    private DesktopBox _box;
    private string? _folder;
    private CancellationTokenSource? _refresh;
    private int _placement;
    private bool _closed;

    internal DesktopBoxWindow(DesktopBox box, Func<Guid, DesktopGroup?> group, Action<DesktopBox> save,
        Action<Guid> remove, Action<Guid, string[]> drop, Action<DesktopReference> open, Action<string> reveal,
        Action<Guid, string[]>? storageDrop = null, Action? restore = null, Action? rename = null,
        Func<DesktopBox, DesktopReference[]>? organizedIcons = null, Action<Guid, string[]>? organizeDrop = null,
        Action<string>? releaseIcon = null, Action<bool>? desktopDrag = null, Action<DesktopAction, Window>? desktopAction = null)
    {
        _box = box;
        _folder = box.Folder;
        _group = group;
        _save = save;
        _remove = remove;
        _drop = drop;
        _open = open;
        _reveal = reveal;
        _organizedIcons = organizedIcons;
        _organizeDrop = organizeDrop;
        WindowStyle = WindowStyle.None;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        MinWidth = 190;
        MinHeight = 114;
        Resources[typeof(Button)] = FindResource("WarmButton");
        SetResourceReference(BackgroundProperty, "WarmSurface");
        SetResourceReference(ForegroundProperty, "WarmInk");
        _status.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        _items.SetResourceReference(BackgroundProperty, "WarmSurface");
        _items.SetResourceReference(ForegroundProperty, "WarmInk");
        _items.BorderThickness = new Thickness(0);
        _items.MouseDoubleClick += (_, _) => OpenSelected();
        _items.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; OpenSelected(); }
            else if ((e.Key == Key.Apps || (e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift)) && Selected is { } item)
            {
                var row = _items.ItemContainerGenerator.ContainerFromItem(_items.SelectedItem) as FrameworkElement ?? _items;
                e.Handled = true;
                ShowFileMenu(item, row, new Point(12, Math.Min(24, row.ActualHeight)), releaseIcon);
            }
        };
        _items.PreviewMouseRightButtonUp += (_, e) =>
        {
            if (ItemsControl.ContainerFromElement(_items, e.OriginalSource as DependencyObject) is not ListBoxItem { Content: BoxItem item } row)
                return;
            row.IsSelected = true;
            row.Focus();
            e.Handled = true;
            ShowFileMenu(item.Reference, row, e.GetPosition(row), releaseIcon);
        };
        VirtualizingPanel.SetIsVirtualizing(_items, true);
        var menu = new ContextMenu();
        MenuItem Add(string title, Action action)
        {
            var item = new MenuItem { Header = title };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
            return item;
        }
        Add("打开", OpenSelected);
        Add("在资源管理器中定位", () => { if (Selected is { AppId: null } item) _reveal(item.Target); });
        menu.Items.Add(new Separator());
        var view = Add("列表视图", () => Change(_box with { ListView = !_box.ListView }));
        var locked = Add("锁定位置", () => Change(_box with { Locked = !_box.Locked }));
        menu.Opened += (_, _) => { locked.IsChecked = _box.Locked; view.IsChecked = _box.ListView; };
        Add("刷新", () => { StopWatching(); _ = RefreshAsync(); });
        if (organizedIcons != null)
        {
            Add("放回桌面", () => { if (Selected is { } item) releaseIcon?.Invoke(item.Target); });
            Add("重命名格子", () => rename?.Invoke());
            Add("解散格子", () => _remove(_box.Id));
            _items.PreviewMouseLeftButtonDown += (_, e) =>
            {
                var row = ItemsControl.ContainerFromElement(_items, e.OriginalSource as DependencyObject);
                _dragStart = row is ListBoxItem { Content: BoxItem item } ? (e.GetPosition(_items), item.Reference) : null;
            };
            _items.PreviewMouseMove += (_, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || _dragStart is not { } start) return;
                var now = e.GetPosition(_items);
                if (Math.Abs(now.X - start.Position.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(now.Y - start.Position.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                _dragStart = null;
                desktopDrag?.Invoke(true);
                try
                {
                    DragDrop.DoDragDrop(_items, new DataObject(DesktopLooseIconsWindow.IconDragFormat, start.Item.Target),
                        DragDropEffects.Link);
                }
                finally { desktopDrag?.Invoke(false); }
                e.Handled = true;
            };
        }
        else if (restore == null) Add("移除桌面格子", () => _remove(_box.Id));
        else
        {
            Add("打开收纳目录", () => _reveal(_box.Folder!));
            Add("重命名格子", () => rename?.Invoke());
            Add("解散并恢复到桌面", restore);
        }
        _back.Click += (_, _) =>
        {
            if (_folder != null && _folder != _box.Folder && Path.GetDirectoryName(_folder) is { } parent) Navigate(parent);
        };
        FrameworkElement header = desktopAction != null
            ? BuildIconHeader(menu, view, locked, action => desktopAction(action, this)) : BuildStandardHeader(menu);
        _caption.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            if (_organizedIcons != null && e.ClickCount == 2)
            {
                ToggleCollapsed();
                e.Handled = true;
                return;
            }
            if (_box.Locked) return;
            DragMove();
        };
        var body = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        body.Children.Add(header);
        body.Children.Add(_status);
        body.Children.Add(_items);
        var frame = new Border { BorderThickness = new Thickness(1), Child = body };
        if (desktopAction != null) InitializeIconSurface(frame);
        else frame.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        Content = frame;
        AllowDrop = box.GroupId != null || storageDrop != null || organizeDrop != null;
        DragOver += (_, e) =>
        {
            var desktopIcon = _organizeDrop != null && e.Data.GetDataPresent(DesktopLooseIconsWindow.IconDragFormat);
            e.Effects = AllowDrop && (desktopIcon || e.Data.GetDataPresent(DataFormats.FileDrop))
                ? DragDropEffects.Link : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += (_, e) =>
        {
            if (_organizeDrop != null && e.Data.GetData(DesktopLooseIconsWindow.IconDragFormat) is string icon)
            {
                _organizeDrop(_box.Id, [icon]);
                return;
            }
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
            if (_organizeDrop != null) _organizeDrop(_box.Id, paths);
            else if (storageDrop != null) storageDrop(_box.Id, paths);
            else if (_box.GroupId is { } id) _drop(id, paths);
        };
        _positionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _positionTimer.Tick += (_, _) => { _positionTimer.Stop(); SavePlacement(); };
        _folderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _folderTimer.Tick += (_, _) => { _folderTimer.Stop(); _ = RefreshAsync(); };
        LocationChanged += (_, _) => SchedulePlacementSave();
        SizeChanged += (_, _) => SchedulePlacementSave();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) _ = RefreshAsync();
            else StopWatching();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _positionTimer.Stop();
            StopWatching();
        };
        ApplyPresentation();
    }

    internal nint Handle => new WindowInteropHelper(this).Handle;
    internal ShellIconLoader? IconLoader { private get; set; }
    private DesktopReference? Selected => (_items.SelectedItem as BoxItem)?.Reference;

    private void ShowFileMenu(DesktopReference item, FrameworkElement anchor, Point point, Action<string>? releaseIcon)
    {
        Action? release = releaseIcon == null ? null : () => releaseIcon(item.Target);
        var at = anchor.PointToScreen(point);
        if (item.AppId == null && PresentationSource.FromVisual(this) is HwndSource source &&
            DesktopFileContextMenu.Show(source, item.Target, (int)at.X, (int)at.Y, release)) return;

        var menu = new ContextMenu { PlacementTarget = anchor };
        Add("打开", () => _open(item));
        if (item.AppId == null && !item.Target.StartsWith("::{", StringComparison.Ordinal))
            Add("在资源管理器中定位", () => _reveal(item.Target));
        if (release != null) Add("放回桌面", release);
        menu.IsOpen = true;

        void Add(string title, Action invoke)
        {
            var entry = new MenuItem { Header = title };
            entry.Click += (_, _) => invoke();
            menu.Items.Add(entry);
        }
    }

    private void OpenSelected()
    {
        if (Selected is not { } item) return;
        if (_folder != null && Directory.Exists(item.Target))
        {
            try
            {
                if ((File.GetAttributes(item.Target) & FileAttributes.ReparsePoint) == 0)
                {
                    Navigate(item.Target);
                    return;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        _open(item);
    }

    private void Navigate(string folder)
    {
        StopWatching();
        _folder = folder;
        _caption.Text = folder == _box.Folder ? _box.Name : Path.GetFileName(folder);
        _caption.ToolTip = folder;
        _back.Visibility = folder == _box.Folder ? Visibility.Collapsed : Visibility.Visible;
        _ = RefreshAsync();
    }

    private void Change(DesktopBox box)
    {
        SavePlacement();
        var resize = _box.Collapsed != box.Collapsed;
        _box = _box with { Locked = box.Locked, ListView = box.ListView, Collapsed = box.Collapsed,
            Sort = box.Sort, Surface = box.Surface };
        _save(_box);
        ApplyPresentation();
        if (resize) Place();
        _ = RefreshAsync();
    }

    private void ApplyPresentation()
    {
        Title = "QBox · " + _box.Name;
        _caption.Text = _folder == _box.Folder || _folder == null ? _box.Name : Path.GetFileName(_folder);
        _caption.TextTrimming = TextTrimming.CharacterEllipsis;
        _caption.Cursor = _box.Locked ? Cursors.Arrow : Cursors.SizeAll;
        MinHeight = _box.Collapsed ? CollapsedHeight : 114;
        ResizeMode = _box.Locked || _box.Collapsed ? ResizeMode.NoResize : ResizeMode.CanResizeWithGrip;
        _items.Visibility = _box.Collapsed ? Visibility.Collapsed : Visibility.Visible;
        _status.Visibility = Visibility.Collapsed;
        ApplyIconSurface();
        ItemsPanelTemplate panel;
        if (_box.ListView)
        {
            panel = new(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
            var text = CreateItemCaption();
            if (_organizedIcons == null) _items.ItemTemplate = new DataTemplate { VisualTree = text };
            else
            {
                var row = new FrameworkElementFactory(typeof(DockPanel));
                row.SetValue(FrameworkElement.HeightProperty, 27.0);
                var image = CreateItemIcon(16);
                image.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
                row.AppendChild(image);
                row.AppendChild(text);
                _items.ItemTemplate = new DataTemplate { VisualTree = row };
            }
        }
        else
        {
            panel = new(new FrameworkElementFactory(typeof(WrapPanel)));
            var tile = new FrameworkElementFactory(typeof(StackPanel));
            tile.SetValue(FrameworkElement.WidthProperty, 75.0);
            tile.SetValue(FrameworkElement.MarginProperty, new Thickness(1, 3, 1, 3));
            tile.AppendChild(CreateItemIcon(27));
            var caption = CreateItemCaption();
            caption.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Center);
            tile.AppendChild(caption);
            _items.ItemTemplate = new DataTemplate { VisualTree = tile };
        }
        ScrollViewer.SetHorizontalScrollBarVisibility(_items, ScrollBarVisibility.Disabled);
        _items.ItemsPanel = panel;
    }

    internal async Task RefreshAsync()
    {
        if (_closed || !IsVisible) return;
        if (_organizedIcons != null)
        {
            SetItems(_organizedIcons(_box), "拖入桌面图标");
            return;
        }
        if (_box.GroupId is { } group)
        {
            var source = _group(group);
            if (source != null)
            {
                _caption.Text = source.Name;
                Title = "QBox · " + source.Name;
            }
            SetItems(source?.Items ?? [], "可将文件拖入格子");
            return;
        }
        if (_folder == null) return;
        _refresh?.Cancel();
        using var request = new CancellationTokenSource();
        _refresh = request;
        try
        {
            var folder = _folder;
            var entries = await Task.Run(() => Directory.EnumerateFileSystemEntries(folder)
                .Select(path =>
                {
                    request.Token.ThrowIfCancellationRequested();
                    return new DesktopReference(Path.GetFileName(path), path);
                })
                .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray(), request.Token);
            if (request.IsCancellationRequested || _closed || !IsVisible) return;
            SetItems(entries, "文件夹为空");
            if (_watcher == null) StartWatching(folder);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!request.IsCancellationRequested)
            {
                _watcher?.Dispose();
                _watcher = null;
                SetItems([], "文件夹暂不可用，可从菜单刷新");
            }
        }
        finally { if (ReferenceEquals(_refresh, request)) _refresh = null; }
    }

    private void SetItems(DesktopReference[] references, string empty)
    {
        var selected = Selected;
        var items = references.Select(item => new BoxItem(item)).ToArray();
        _items.ItemsSource = items;
        if (selected != null) _items.SelectedItem = items.FirstOrDefault(item => item.Reference.Matches(selected));
        _status.Text = items.Length == 0 ? empty : "";
        _status.Visibility = !_box.Collapsed && items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LoadIcon(object sender, RoutedEventArgs e)
    {
        if (sender is not Image image || image.DataContext is not BoxItem item || IconLoader is not { } loader) return;
        var size = _organizedIcons == null ? 0 : (int)Math.Round(image.Width * VisualTreeHelper.GetDpi(image).DpiScaleX);
        if (loader.TryGetCached(item.Reference.Target, out var icon, size)) { image.Source = icon; return; }
        image.Source = null;
        loader.Load(item.Reference.Target, result => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!_closed && IsVisible && ReferenceEquals(image.DataContext, item)) image.Source = result;
        }), size);
    }

    private void StartWatching(string folder)
    {
        var watcher = new FileSystemWatcher(folder) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName };
        void Queue(object? sender, EventArgs args) => Dispatcher.BeginInvoke(() =>
        {
            if (_closed || !IsVisible || !ReferenceEquals(_watcher, watcher)) return;
            if (args is ErrorEventArgs) { watcher.Dispose(); _watcher = null; }
            _folderTimer.Stop();
            _folderTimer.Start();
        });
        watcher.Created += Queue;
        watcher.Deleted += Queue;
        watcher.Renamed += Queue;
        watcher.Error += Queue;
        _watcher = watcher;
        watcher.EnableRaisingEvents = true;
    }

    private void StopWatching()
    {
        _refresh?.Cancel();
        _folderTimer.Stop();
        _watcher?.Dispose();
        _watcher = null;
    }

    internal void Place()
    {
        if (Handle == 0) return;
        _positionTimer.Stop();
        var generation = ++_placement;
        var screen = Screen.AllScreens.FirstOrDefault(item => item.DeviceName == _box.Monitor) ?? Screen.PrimaryScreen;
        if (screen == null) return;
        var work = screen.WorkingArea;
        var scale = DpiScale();
        SetBounds();
        var actualScale = DpiScale();
        if (Math.Abs(actualScale - scale) > 0.01)
        {
            scale = actualScale;
            SetBounds();
        }
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            if (_placement == generation) _placement = 0;
        });

        void SetBounds()
        {
            var width = Math.Min(work.Width, (int)Math.Round(_box.Width * scale));
            var height = Math.Min(work.Height, (int)Math.Round((_box.Collapsed ? CollapsedHeight : _box.Height) * scale));
            var left = Math.Clamp(work.Left + (int)Math.Round(_box.Left * scale), work.Left, work.Right - width);
            var top = Math.Clamp(work.Top + (int)Math.Round(_box.Top * scale), work.Top, work.Bottom - height);
            SetWindowPos(Handle, 0, left, top, width, height, 0x0014);
        }
    }

    private void SchedulePlacementSave()
    {
        if (_placement != 0 || _closed || !IsVisible) return;
        _positionTimer.Stop();
        _positionTimer.Start();
    }

    private void SavePlacement()
    {
        if (_placement != 0 || Handle == 0 || !GetWindowRect(Handle, out var bounds)) return;
        var screen = Screen.FromHandle(Handle);
        var work = screen.WorkingArea;
        var scale = DpiScale();
        var next = _box with
        {
            Monitor = screen.DeviceName, Left = (bounds.Left - work.Left) / scale, Top = (bounds.Top - work.Top) / scale,
            Width = (bounds.Right - bounds.Left) / scale, Height = _box.Collapsed ? _box.Height : (bounds.Bottom - bounds.Top) / scale
        };
        if (next != _box) { _box = next; _save(next); }
    }

    private double DpiScale() => GetDpiForWindow(Handle) is > 0 and var dpi ? dpi / 96.0 : 1;

    private sealed record BoxItem(DesktopReference Reference);

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect bounds);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
