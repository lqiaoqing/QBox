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

internal sealed class DesktopBoxWindow : Window
{
    private readonly Action<DesktopBox> _save;
    private readonly Action<Guid> _remove;
    private readonly Action<Guid, string[]> _drop;
    private readonly Action<DesktopReference> _open;
    private readonly Action<string> _reveal;
    private readonly Func<Guid, DesktopGroup?> _group;
    private readonly Func<Guid, DesktopReference[]>? _organizedIcons;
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
        Func<Guid, DesktopReference[]>? organizedIcons = null, Action<Guid, string[]>? organizeDrop = null,
        Action<string>? releaseIcon = null, Action<bool>? desktopDrag = null)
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
        _items.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; OpenSelected(); } };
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
        menu.Opened += (_, _) => { locked.IsChecked = _box.Locked; view.IsChecked = _box.ListView; };
        var collapse = new Button { Content = "−", ToolTip = "折叠或展开", Padding = new Thickness(7, 1, 7, 1) };
        collapse.Click += (_, _) => Change(_box with { Collapsed = !_box.Collapsed });
        var more = new Button { Content = "⋯", ToolTip = "格子操作", Padding = new Thickness(7, 1, 7, 1), ContextMenu = menu };
        more.Click += (_, _) => { menu.PlacementTarget = more; menu.IsOpen = true; };
        var header = new DockPanel { Margin = new Thickness(8, 5, 6, 5) };
        DockPanel.SetDock(more, Dock.Right);
        DockPanel.SetDock(collapse, Dock.Right);
        DockPanel.SetDock(_back, Dock.Left);
        header.Children.Add(more);
        header.Children.Add(collapse);
        header.Children.Add(_back);
        header.Children.Add(_caption);
        _back.Click += (_, _) =>
        {
            if (_folder != null && _folder != _box.Folder && Path.GetDirectoryName(_folder) is { } parent) Navigate(parent);
        };
        _caption.MouseLeftButtonDown += (_, e) =>
        {
            if (_box.Locked || e.ButtonState != MouseButtonState.Pressed) return;
            DragMove();
        };
        var body = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        body.Children.Add(header);
        body.Children.Add(_status);
        body.Children.Add(_items);
        var frame = new Border { BorderThickness = new Thickness(1), Child = body };
        frame.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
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
        _box = _box with { Locked = box.Locked, ListView = box.ListView, Collapsed = box.Collapsed };
        _save(_box);
        ApplyPresentation();
        Place();
        _ = RefreshAsync();
    }

    private void ApplyPresentation()
    {
        Title = "QBox · " + _box.Name;
        _caption.Text = _folder == _box.Folder || _folder == null ? _box.Name : Path.GetFileName(_folder);
        _caption.TextTrimming = TextTrimming.CharacterEllipsis;
        _caption.Cursor = _box.Locked ? Cursors.Arrow : Cursors.SizeAll;
        MinHeight = _box.Collapsed ? 36 : 114;
        ResizeMode = _box.Locked || _box.Collapsed ? ResizeMode.NoResize : ResizeMode.CanResizeWithGrip;
        _items.Visibility = _box.Collapsed ? Visibility.Collapsed : Visibility.Visible;
        _status.Visibility = Visibility.Collapsed;
        ItemsPanelTemplate panel;
        if (_box.ListView)
        {
            panel = new(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding("Reference.Name"));
            text.SetBinding(FrameworkElement.ToolTipProperty, new Binding("Reference.Target"));
            _items.ItemTemplate = new DataTemplate { VisualTree = text };
        }
        else
        {
            panel = new(new FrameworkElementFactory(typeof(WrapPanel)));
            var tile = new FrameworkElementFactory(typeof(StackPanel));
            tile.SetValue(FrameworkElement.WidthProperty, 75.0);
            tile.SetValue(FrameworkElement.MarginProperty, new Thickness(1, 3, 1, 3));
            var image = new FrameworkElementFactory(typeof(Image));
            image.SetValue(FrameworkElement.WidthProperty, 27.0);
            image.SetValue(FrameworkElement.HeightProperty, 27.0);
            image.AddHandler(LoadedEvent, new RoutedEventHandler(LoadIcon));
            tile.AppendChild(image);
            var caption = new FrameworkElementFactory(typeof(TextBlock));
            caption.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Center);
            caption.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            caption.SetBinding(TextBlock.TextProperty, new Binding("Reference.Name"));
            caption.SetBinding(FrameworkElement.ToolTipProperty, new Binding("Reference.Target"));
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
            SetItems(_organizedIcons(_box.Id), "可将桌面图标拖入格子");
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
        if (loader.TryGetCached(item.Reference.Target, out var icon)) { image.Source = icon; return; }
        loader.Load(item.Reference.Target, result => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!_closed && IsVisible && ReferenceEquals(image.DataContext, item)) image.Source = result;
        }));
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
            var height = Math.Min(work.Height, (int)Math.Round((_box.Collapsed ? 36 : _box.Height) * scale));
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
