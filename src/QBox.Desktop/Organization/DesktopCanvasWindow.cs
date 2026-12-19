using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QBox.Core.Organization;
using QBox.Windows;
using QBox.Windows.Input;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

internal sealed class DesktopCanvasWindow : Window, IDesktopRenameHost
{
    private static readonly Brush Hover = new SolidColorBrush(Color.FromArgb(45, 230, 240, 255));
    private static readonly Brush Selected = new SolidColorBrush(Color.FromArgb(100, 58, 126, 209));
    private static readonly Brush Outline = new SolidColorBrush(Color.FromArgb(175, 166, 210, 255));
    private static readonly Brush DropFill = new SolidColorBrush(Color.FromArgb(85, 55, 147, 232));
    private readonly Grid _root = new();
    private readonly Canvas _wallpaperLayer = new() { ClipToBounds = true, IsHitTestVisible = false };
    private readonly Canvas _canvas = new() { Background = Brushes.Transparent, Focusable = true };
    private string? _wallpaperKey;
    private readonly Canvas _preview = new() { IsHitTestVisible = false };
    private readonly Border _marquee = new() { Background = DropFill, BorderBrush = Outline, BorderThickness = new(1), IsHitTestVisible = false };
    private readonly System.Windows.Threading.DispatcherTimer _flashTimer;
    private readonly DesktopClickGesture _gesture = new();
    private readonly DesktopItemCommands _files;
    private readonly DesktopRenameEditor _renameEditor;
    private readonly System.Windows.Threading.DispatcherTimer _renameDelayTimer;
    private string? _pendingRenameTarget;
    private readonly Dictionary<string, Tile> _tiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly Screen _screen;
    private Tile? _pressed, _dropFolder;
    private Point? _marqueeStart;
    private string? _anchor;
    private string _typeAhead = "";
    private long _typeAheadAt;
    private bool _collapseOnRelease;
    private string[] _marqueeBefore = [];
    private DesktopGridSlot[] _previewSlots = [];
    private DesktopIconMetrics? _metrics;
    private bool _closing;

    internal nint Handle => new WindowInteropHelper(this).Handle;

    internal DesktopCanvasWindow(Screen screen, DesktopItemCommands files, Action<DesktopIcon> open,
        Func<DesktopDrop, Point, nint, bool> drop, Func<string[], Point, DesktopGridSlot[]> plan,
        Action<HwndSource, Point> backgroundMenu, Action refresh)
    {
        _screen = screen;
        _files = files;
        _renameEditor = new DesktopRenameEditor(_canvas);
        _renameDelayTimer = new(System.Windows.Threading.DispatcherPriority.Input, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(100, System.Windows.Forms.SystemInformation.DoubleClickTime))
        };
        _renameDelayTimer.Tick += (_, _) =>
        {
            _renameDelayTimer.Stop();
            var target = _pendingRenameTarget;
            _pendingRenameTarget = null;
            if (!_closing && target != null && _selected.Count == 1 && _selected.Contains(target))
                BeginItemRename(target);
        };
        _flashTimer = new(System.Windows.Threading.DispatcherPriority.Render, Dispatcher) { Interval = TimeSpan.FromMilliseconds(18) };
        _flashTimer.Tick += (_, _) => { _flashTimer.Stop(); _canvas.Visibility = Visibility.Visible; };
        WindowStyle = WindowStyle.None;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.Manual;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        var area = screen.WorkingArea;
        var scale = DesktopDisplay.Dpi(screen);
        Width = area.Width / scale;
        Height = area.Height / scale;
        _root.Children.Add(_wallpaperLayer);
        _root.Children.Add(_canvas);
        Content = _root;
        Panel.SetZIndex(_preview, 3);
        Panel.SetZIndex(_marquee, 4);
        _canvas.Children.Add(_preview);
        DesktopItemCommands.ActiveDragChanged += OnActiveDragChanged;
        _files.CutChanged += RefreshCut;
        PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control || _renameEditor.IsActive) return;
            _files.Zoom?.Invoke(e.Delta);
            e.Handled = true;
        };
        SourceInitialized += (_, _) =>
        {
            // 标记桌面整理画布窗口，右键移动策略在钩子外识别后沿用原有容差。
            DesktopOrganizationWindowMarker.Mark(Handle);
            var source = HwndSource.FromHwnd(Handle)!;
            source.AddHook(WindowMessage);
            void ApplyMonitorScale()
            {
                if (_closing || source.CompositionTarget is not { } target) return;
                var effective = target.TransformToDevice.M11;
                // 子窗继承 Explorer 宿主的 DPI 时，内容仍使用画布所在屏幕的 DIP。
                _root.LayoutTransform = new ScaleTransform(scale / effective, scale / effective);
            }
            source.DpiChanged += (_, _) => Dispatcher.BeginInvoke((Action)ApplyMonitorScale);
            DesktopDisplay.Attach(Handle);
            DesktopDisplay.Move(Handle, area.Left, area.Top, area.Width, area.Height);
            ApplyMonitorScale();
        };
        Closing += (_, _) =>
        {
            _closing = true;
            CancelPendingRename();
            _renameEditor.Cancel();
            _flashTimer.Stop();
            CompositionTarget.Rendering -= StartFlashTimer;
            DesktopItemCommands.ActiveDragChanged -= OnActiveDragChanged;
            _files.CutChanged -= RefreshCut;
            DesktopDisplay.Detach(Handle);
        };

        _canvas.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (_renameEditor.IsActive && IsInsideRenameEditor(e.OriginalSource))
                return;
            CancelPendingRename();
            var point = e.GetPosition(_canvas);
            _pressed = FindTile(e.OriginalSource);
            var modifiers = Keyboard.Modifiers;
            var wasOnlySelected = _pressed != null && modifiers == ModifierKeys.None &&
                _selected.Count == 1 && _selected.Contains(_pressed.Icon.Target);
            var onTitle = _pressed != null && _pressed.HitTestTitle(_canvas.TranslatePoint(point, _pressed));
            _gesture.Press(_pressed?.Icon.Target ?? "", point.X, point.Y, wasOnlySelected, onTitle);
            _collapseOnRelease = false;
            _canvas.Focus();
            if (_pressed is { } tile)
            {
                var target = tile.Icon.Target;
                _collapseOnRelease = modifiers == ModifierKeys.None && _selected.Contains(target);
                if (modifiers.HasFlag(ModifierKeys.Shift) && _anchor != null)
                {
                    var ordered = _tiles.Values.OrderBy(item => Canvas.GetLeft(item)).ThenBy(item => Canvas.GetTop(item))
                        .Select(item => item.Icon.Target).ToList();
                    var first = ordered.IndexOf(_anchor);
                    var last = ordered.IndexOf(target);
                    Select(first < 0 ? [target] : ordered.Skip(Math.Min(first, last)).Take(Math.Abs(first - last) + 1));
                }
                else if (modifiers.HasFlag(ModifierKeys.Control))
                    Select(_selected.Contains(target) ? _selected.Where(path => path != target).ToArray() : [.. _selected, target]);
                else if (!_collapseOnRelease) Select([target]);
                if (!modifiers.HasFlag(ModifierKeys.Shift)) _anchor = target;
            }
            else
            {
                _marqueeStart = point;
                _marqueeBefore = modifiers.HasFlag(ModifierKeys.Control) ? [.. _selected] : [];
                if (_marqueeBefore.Length == 0) Select([]);
            }
            _canvas.CaptureMouse();
            e.Handled = true;
        };
        _canvas.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed) return;
            var point = e.GetPosition(_canvas);
            _gesture.ObserveTarget(FindTile(_canvas.InputHitTest(point))?.Icon.Target ?? "");
            var dragging = DesktopItemCommands.DragThreshold(_gesture, point);
            if (dragging) CancelPendingRename();
            if (_pressed is { } tile && dragging && _selected.Contains(tile.Icon.Target))
            {
                var offset = e.GetPosition(tile);
                _gesture.Cancel();
                EndPress();
                DesktopItemCommands.DragIcons(_canvas, [tile.Icon.Target, .. _selected.Where(path => path != tile.Icon.Target)], tile, offset);
            }
            else if (_marqueeStart is { } start && (dragging || _canvas.Children.Contains(_marquee)))
            {
                var rect = new Rect(start, point);
                if (!_canvas.Children.Contains(_marquee)) _canvas.Children.Add(_marquee);
                Position(_marquee, rect.Left, rect.Top);
                _marquee.Width = rect.Width;
                _marquee.Height = rect.Height;
                Select(_marqueeBefore.Concat(_tiles.Values
                    .Where(item => rect.IntersectsWith(new Rect(Canvas.GetLeft(item), Canvas.GetTop(item), item.ActualWidth, item.ActualHeight)))
                    .Select(item => item.Icon.Target)));
            }
        };
        _canvas.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (!_canvas.IsMouseCaptured) return;
            var point = e.GetPosition(_canvas);
            var hit = FindTile(_canvas.InputHitTest(point));
            var outcome = DesktopItemCommands.CompleteClickOutcome(_gesture, hit?.Icon.Target ?? "", point);
            if (_collapseOnRelease && hit == _pressed && hit != null) Select([hit.Icon.Target]);
            EndPress();
            e.Handled = true;
            if (hit != null && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Alt)
            {
                if (outcome == DesktopClickOutcome.Activate)
                {
                    CancelPendingRename();
                    if (Keyboard.Modifiers == ModifierKeys.Alt) files.ShowProperties(this, [hit.Icon]);
                    else open(hit.Icon);
                }
                else if (outcome == DesktopClickOutcome.PendingRename && Keyboard.Modifiers == ModifierKeys.None)
                {
                    _pendingRenameTarget = hit.Icon.Target;
                    _renameDelayTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(100, System.Windows.Forms.SystemInformation.DoubleClickTime));
                    _renameDelayTimer.Start();
                }
            }
        };
        _canvas.LostMouseCapture += (_, _) =>
        {
            if (_pressed == null && _marqueeStart == null) return;
            _gesture.Cancel();
            EndPress();
        };
        _canvas.PreviewMouseRightButtonUp += (_, e) =>
        {
            // 编辑框内部右键（复制/粘贴等）交由 TextBox 原生菜单处理，不取消重命名。
            if (_renameEditor.IsActive && IsInsideRenameEditor(e.OriginalSource))
                return;
            CancelPendingRename();
            _renameEditor.Cancel();
            _gesture.Cancel();
            var point = PointToScreen(e.GetPosition(this));
            if (FindTile(e.OriginalSource) is { } tile)
            {
                if (!_selected.Contains(tile.Icon.Target)) Select([tile.Icon.Target]);
                e.Handled = files.ShowMenu(this, Selection(), point);
            }
            else if (HwndSource.FromHwnd(Handle) is { } source)
            {
                backgroundMenu(source, point);
                e.Handled = true;
            }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.OriginalSource is TextBox) return;
            CancelPendingRename();
            var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
            if (key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None)
            {
                refresh();
                e.Handled = true;
                return;
            }
            if (key is Key.Left or Key.Right or Key.Up or Key.Down &&
                Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
            {
                NavigateByArrow(key, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                e.Handled = true;
                return;
            }
            var selected = Selection();
            if (selected.Length == 0 && (key == Key.Apps || key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift) &&
                HwndSource.FromHwnd(Handle) is { } source)
            {
                backgroundMenu(source, PointToScreen(new Point(12, 12)));
                e.Handled = true;
                return;
            }
            FrameworkElement anchor = selected.Length > 0 && _tiles.TryGetValue(selected[0].Target, out var tile) ? tile : _canvas;
            files.Key(this, e, selected, () => Select(_tiles.Keys), anchor);
        };
        _canvas.TextInput += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.None || string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0]) || char.IsWhiteSpace(e.Text[0]))
                return;
            SelectByTypeAhead(e.Text);
            e.Handled = true;
        };

        AllowDrop = true;
        DragOver += (_, e) =>
        {
            var tile = FindTile(e.OriginalSource);
            var request = files.ReadDrop(e, tile?.Icon);
            e.Effects = request?.Effect ?? DragDropEffects.None;
            SetDropFolder(e.Effects != DragDropEffects.None && request?.Folder != null ? tile : null);
            var slots = request is { Effect: not DragDropEffects.None, Folder: null } valid
                ? plan(valid.Paths, PointToScreen(e.GetPosition(this))) : [];
            ShowPreview(slots);
            if (request is { Folder: null } && slots.Length == 0) e.Effects = DragDropEffects.None;
            e.Handled = true;
        };
        DragLeave += (_, _) => { files.ClearDropTarget(); ResetDrop(); };
        Drop += (_, e) =>
        {
            var request = files.ReadDrop(e, FindTile(e.OriginalSource)?.Icon, dropping: true);
            files.ClearDropTarget();
            ResetDrop();
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            var point = PointToScreen(e.GetPosition(this));
            if (request is not { Effect: not DragDropEffects.None } valid ||
                (valid.Folder == null && plan(valid.Paths, point).Length == 0)) return;
            if (drop(valid, point, Handle)) e.Effects = valid.Effect;
        };
    }

    internal void FlashRefresh()
    {
        _flashTimer.Stop();
        _canvas.Visibility = Visibility.Hidden;
        CompositionTarget.Rendering -= StartFlashTimer;
        CompositionTarget.Rendering += StartFlashTimer;
    }

    private void StartFlashTimer(object? sender, EventArgs args)
    {
        CompositionTarget.Rendering -= StartFlashTimer;
        // 等隐藏图标的第一帧进入渲染再计时，避免界面线程忙时直接跳过短闪。
        _flashTimer.Start();
    }

    private void RefreshCut() => OnActiveDragChanged(DesktopItemCommands.ActiveDrag?.Targets);

    private void OnActiveDragChanged(string[]? targets)
    {
        var dragging = targets is { Length: > 0 } ? targets.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        foreach (var (path, tile) in _tiles)
            tile.Opacity = dragging != null && dragging.Contains(path) ? 0.42 : _files.IsCut(path) ? 0.5 : 1.0;
    }

    private void ResetDrop()
    {
        SetDropFolder(null);
        ShowPreview([]);
    }

    private void ShowPreview(DesktopGridSlot[] slots)
    {
        if (_metrics is not { } metrics || _previewSlots.SequenceEqual(slots)) return;
        _previewSlots = slots;
        _preview.Children.Clear();
        var monitor = DesktopDisplay.Geometry(_screen);
        foreach (var slot in slots)
        {
            var marker = new Border
            {
                Width = Math.Max(8, metrics.CellWidth / monitor.Scale - 4),
                Height = Math.Max(8, metrics.CellHeight / monitor.Scale - 4),
                CornerRadius = new(5), BorderBrush = Outline, BorderThickness = new(1), Background = DropFill
            };
            var point = DesktopPlacement.ToLocal(monitor, slot.X + metrics.IconOffsetX, slot.Y + metrics.IconOffsetY);
            Position(marker, point.X + (metrics.IconSize / monitor.Scale - marker.Width) / 2, point.Y);
            _preview.Children.Add(marker);
        }
    }

    private void SetDropFolder(Tile? tile)
    {
        if (_dropFolder == tile) return;
        _dropFolder?.SetDrop(false);
        _dropFolder = tile;
        tile?.SetDrop(true);
    }

    internal void Present(IEnumerable<(DesktopIcon Icon, DesktopLoosePosition Position)> items, DesktopIconMetrics metrics,
        IReadOnlyDictionary<string, ImageSource?> images)
    {
        if (_metrics != metrics) ShowPreview([]);
        _metrics = metrics;
        var entries = items.ToArray();
        var live = entries.Select(entry => entry.Icon.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in _tiles.Keys.Where(path => !live.Contains(path)).ToArray())
        {
            if (string.Equals(_pendingRenameTarget, path, StringComparison.OrdinalIgnoreCase))
                CancelPendingRename();
            if (string.Equals(_renameEditor.ActiveTarget, path, StringComparison.OrdinalIgnoreCase))
                _renameEditor.Cancel();
            _canvas.Children.Remove(_tiles[path]);
            _tiles.Remove(path);
            _selected.Remove(path);
        }
        var monitor = DesktopDisplay.Geometry(_screen);
        // metrics.CellWidth 已是当前屏幕物理像素，不可再重复乘以 DPI；仅扣除 4 DIP 边距避免相邻列文字碰撞。
        var titleWidth = Math.Max(1, metrics.CellWidth - (int)Math.Round(4 * monitor.Scale));
        foreach (var (icon, position) in entries)
        {
            if (!_tiles.TryGetValue(icon.Target, out var tile))
            {
                tile = new Tile(icon) { Opacity = _files.IsCut(icon.Target) ? 0.5 : 1 };
                _tiles.Add(icon.Target, tile);
                _canvas.Children.Add(tile);
            }
            tile.Present(icon, metrics, monitor.Scale, titleWidth, images.GetValueOrDefault(icon.Target));
            var point = DesktopPlacement.ToLocal(monitor, position.X + metrics.IconOffsetX, position.Y + metrics.IconOffsetY);
            Position(tile, point.X + (metrics.IconSize / monitor.Scale - tile.Width) / 2, point.Y - 2);
            tile.SetSelected(_selected.Contains(icon.Target));
        }

        if (_renameEditor.IsActive && _renameEditor.ActiveTarget is { } editingTarget)
        {
            if (_tiles.TryGetValue(editingTarget, out var editingTile))
            {
                editingTile.SetTitleHidden(true);
                _canvas.UpdateLayout();
                var hostBounds = new Rect(0, 0,
                    _canvas.ActualWidth > 0 ? _canvas.ActualWidth : Width,
                    _canvas.ActualHeight > 0 ? _canvas.ActualHeight : Height);
                _renameEditor.UpdateAnchor(editingTile.TitleBoundsIn(_canvas), hostBounds);
            }
            else
            {
                _renameEditor.Cancel(restoreFocus: false);
            }
        }
    }

    internal void PresentImages(IReadOnlyDictionary<string, ImageSource?> images, IEnumerable<string> changed)
    {
        foreach (var target in changed)
            if (_tiles.TryGetValue(target, out var tile)) tile.SetImage(images.GetValueOrDefault(target));
    }

    internal void SetWallpaper(DesktopWallpaperSnapshot? wallpaper)
    {
        var bounds = _screen.Bounds;
        var area = _screen.WorkingArea;
        var scale = DesktopDisplay.Dpi(_screen);
        var (r, g, b) = wallpaper?.BackgroundRgb ?? (0, 0, 0);
        var bgBrush = new SolidColorBrush(Color.FromRgb(r, g, b));
        bgBrush.Freeze();
        Background = bgBrush;
        _wallpaperLayer.Background = bgBrush;

        var imagePath = wallpaper?.FindImageForMonitor(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
        var position = wallpaper?.Position ?? DesktopWallpaperPosition.Fill;
        var virtualBounds = wallpaper?.VirtualBounds ?? new WallpaperRect(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
        var stamp = imagePath != null && File.Exists(imagePath) ? File.GetLastWriteTimeUtc(imagePath).Ticks : 0L;
        var key = $"{imagePath}|{stamp}|{position}|{wallpaper?.BackgroundColorRef ?? 0}|{virtualBounds}|{bounds}|{area}|{scale:0.###}";
        if (_wallpaperKey == key) return;
        _wallpaperKey = key;
        _wallpaperLayer.Children.Clear();

        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath)) return;
        BitmapImage? bitmap = null;
        try
        {
            bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(imagePath, UriKind.Absolute);
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            if (position is DesktopWallpaperPosition.Fill or DesktopWallpaperPosition.Fit or DesktopWallpaperPosition.Stretch)
                bitmap.DecodePixelWidth = Math.Clamp(bounds.Width, 1, 3840);
            else if (position == DesktopWallpaperPosition.Span && virtualBounds.Width > 0)
                bitmap.DecodePixelWidth = Math.Clamp(virtualBounds.Width, 1, 5120);
            bitmap.EndInit();
            bitmap.Freeze();
        }
        catch (Exception) { return; }

        if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0) return;

        if (position == DesktopWallpaperPosition.Tile)
        {
            var tileBrush = new ImageBrush(bitmap)
            {
                TileMode = TileMode.Tile,
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect((bounds.Left - area.Left) / scale, (bounds.Top - area.Top) / scale,
                    bitmap.PixelWidth / scale, bitmap.PixelHeight / scale),
                Stretch = Stretch.Fill
            };
            tileBrush.Freeze();
            var rect = new System.Windows.Shapes.Rectangle
            {
                Width = area.Width / scale,
                Height = area.Height / scale,
                Fill = tileBrush
            };
            Position(rect, 0, 0);
            _wallpaperLayer.Children.Add(rect);
            return;
        }

        var placement = DesktopWallpaperProvider.ComputePlacement(
            position,
            bitmap.PixelWidth,
            bitmap.PixelHeight,
            bounds.Left, bounds.Top, bounds.Width, bounds.Height,
            area.Left, area.Top,
            virtualBounds.Left, virtualBounds.Top, virtualBounds.Width, virtualBounds.Height,
            scale);
        var image = new Image
        {
            Source = bitmap,
            Width = placement.Width,
            Height = placement.Height,
            Stretch = Stretch.Fill
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        Position(image, placement.Left, placement.Top);
        _wallpaperLayer.Children.Add(image);
    }

    private static void Position(FrameworkElement element, double x, double y)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
    }

    private static Tile? FindTile(object? source)
    {
        for (var element = source as Visual; element != null; element = VisualTreeHelper.GetParent(element) as Visual)
            if (element is Tile tile) return tile;
        return null;
    }

    private DesktopIcon[] Selection() => _tiles.Values.Where(tile => _selected.Contains(tile.Icon.Target))
        .OrderByDescending(tile => tile.Icon.Target == _anchor).ThenBy(Canvas.GetLeft).ThenBy(Canvas.GetTop)
        .Select(tile => tile.Icon).ToArray();

    internal bool ContainsTarget(string target) => _tiles.ContainsKey(target);

    internal void NotifyRenamed(string before, string after)
    {
        if (_selected.Remove(before)) _selected.Add(after);
        if (string.Equals(_anchor, before, StringComparison.OrdinalIgnoreCase)) _anchor = after;
    }

    public bool BeginItemRename(string target) => StartRename(target, null);

    public bool BeginBatchRename(DesktopIcon[] selection) =>
        selection.Length > 1 && StartRename(selection[0].Target, selection);

    private bool StartRename(string target, DesktopIcon[]? batch)
    {
        if (_closing || !_tiles.TryGetValue(target, out var tile) || tile.Icon.IsShellItem)
            return false;
        CancelPendingRename();
        if (batch == null) Select([target]);
        _anchor = target;
        // 确保刚新增的图标或切换选中展开后的标题已完成 Measure/Arrange，避免 TranslatePoint 返回 (0,0)。
        _canvas.UpdateLayout();

        var icon = tile.Icon;
        var hideExt = DesktopShellActions.IsHideKnownFileExtensions();
        var editable = DesktopRenamePolicy.GetEditableName(icon, hideExt);
        var isHidden = DesktopRenamePolicy.IsExtensionHiddenInEditor(icon, hideExt);
        var selLen = DesktopRenamePolicy.GetInitialSelectionLength(editable, icon.IsDirectory, isHidden);
        var titleRect = tile.TitleBoundsIn(_canvas);
        var hostBounds = new Rect(0, 0,
            _canvas.ActualWidth > 0 ? _canvas.ActualWidth : Width,
            _canvas.ActualHeight > 0 ? _canvas.ActualHeight : Height);

        if (IsVisible) Activate();
        _renameEditor.Begin(
            target,
            editable,
            selLen,
            titleRect,
            hostBounds,
            centered: true,
            hideTitle: () => { if (_tiles.TryGetValue(target, out var cur)) cur.SetTitleHidden(true); },
            restoreTitle: () =>
            {
                foreach (var item in _tiles.Values) item.SetTitleHidden(false);
            },
            commit: text => batch != null ? _files.CommitBatch(this, batch, text) : _files.CommitRename(this, _tiles.TryGetValue(target, out var cur) ? cur.Icon : icon, text),
            onTab: backward => RenameAdjacentItem(target, backward),
            onClosed: restoreFocus => { if (restoreFocus && !_closing) _canvas.Focus(); });
        return true;
    }

    private void RenameAdjacentItem(string currentTarget, bool backward)
    {
        var ordered = _tiles.Values
            .Where(t => !t.Icon.IsShellItem)
            .OrderBy(t => Math.Round(Canvas.GetLeft(t)))
            .ThenBy(t => Math.Round(Canvas.GetTop(t)))
            .Select(t => t.Icon.Target)
            .ToArray();
        if (ordered.Length == 0) return;
        var index = Array.FindIndex(ordered, p => p.Equals(currentTarget, StringComparison.OrdinalIgnoreCase));
        var nextIndex = index < 0 ? 0 : (index + (backward ? -1 : 1) + ordered.Length) % ordered.Length;
        BeginItemRename(ordered[nextIndex]);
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

    private void Select(IEnumerable<string> targets)
    {
        _selected.Clear();
        _selected.UnionWith(targets);
        foreach (var (path, tile) in _tiles) tile.SetSelected(_selected.Contains(path));
    }

    private void NavigateByArrow(Key direction, bool extend)
    {
        if (_tiles.Count == 0) return;
        var ordered = _tiles.Values
            .OrderBy(t => Math.Round(Canvas.GetLeft(t)))
            .ThenBy(t => Math.Round(Canvas.GetTop(t)))
            .ToArray();
        var current = (_anchor != null && _tiles.TryGetValue(_anchor, out var anchorTile) ? anchorTile : null)
            ?? ordered.FirstOrDefault(t => _selected.Contains(t.Icon.Target));
        if (current == null)
        {
            var first = ordered[0].Icon.Target;
            _anchor = first;
            Select([first]);
            return;
        }
        var cx = Canvas.GetLeft(current);
        var cy = Canvas.GetTop(current);
        Tile? best = null;
        var bestScore = double.MaxValue;
        foreach (var candidate in ordered)
        {
            if (ReferenceEquals(candidate, current)) continue;
            var dx = Canvas.GetLeft(candidate) - cx;
            var dy = Canvas.GetTop(candidate) - cy;
            var valid = direction switch
            {
                Key.Left => dx < -8,
                Key.Right => dx > 8,
                Key.Up => dy < -8,
                Key.Down => dy > 8,
                _ => false
            };
            if (!valid) continue;
            // 主方向距离权重 1，垂直偏离权重 2.5，贴近 Windows Explorer 空间就近跳转手感。
            var score = direction is Key.Left or Key.Right
                ? Math.Abs(dx) + Math.Abs(dy) * 2.5
                : Math.Abs(dy) + Math.Abs(dx) * 2.5;
            if (score < bestScore) { bestScore = score; best = candidate; }
        }
        if (best == null) return;
        _anchor = best.Icon.Target;
        Select(extend ? [.. _selected, best.Icon.Target] : [best.Icon.Target]);
    }

    private void SelectByTypeAhead(string text)
    {
        if (_tiles.Count == 0) return;
        var now = Environment.TickCount64;
        var ordered = _tiles.Values
            .OrderBy(t => Math.Round(Canvas.GetLeft(t)))
            .ThenBy(t => Math.Round(Canvas.GetTop(t)))
            .ToArray();
        var sameCharCycle = text.Length == 1 && _typeAhead.Length >= 1 &&
            now - _typeAheadAt <= 850 &&
            _typeAhead.All(ch => char.ToUpperInvariant(ch) == char.ToUpperInvariant(text[0]));
        _typeAhead = now - _typeAheadAt > 850 ? text : (sameCharCycle ? text : _typeAhead + text);
        _typeAheadAt = now;

        var prefix = _typeAhead;
        var matches = ordered.Where(t => t.Icon.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0 && prefix.Length > 1)
        {
            _typeAhead = text;
            matches = ordered.Where(t => t.Icon.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        if (matches.Length == 0) return;
        var pick = matches[0];
        if (sameCharCycle && _anchor != null)
        {
            var idx = Array.FindIndex(matches, t => t.Icon.Target.Equals(_anchor, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) pick = matches[(idx + 1) % matches.Length];
        }
        _anchor = pick.Icon.Target;
        Select([pick.Icon.Target]);
    }

    private void EndPress()
    {
        _pressed = null;
        _marqueeStart = null;
        _collapseOnRelease = false;
        _canvas.Children.Remove(_marquee);
        if (_canvas.IsMouseCaptured) _canvas.ReleaseMouseCapture();
    }

    private nint WindowMessage(nint hwnd, int message, nint wp, nint lp, ref bool handled)
    {
        // 点击桌面画布与图标后需要正常激活以接收 F2、方向键、Delete 等键盘操作，仅在程序化刷新时保持无激活。
        return 0;
    }

    private sealed class Tile : Border
    {
        private readonly Image _image = new() { HorizontalAlignment = HorizontalAlignment.Center, Stretch = Stretch.Uniform };
        private readonly IconTitle _title = new() { Margin = new(0, 3, 0, 1), IsHitTestVisible = false };
        private BitmapSource? _sourceBitmap, _monitorBitmap;
        private double _scale;
        private bool _selected, _drop, _editing;
        internal DesktopIcon Icon { get; private set; }

        internal Tile(DesktopIcon icon)
        {
            Icon = icon;
            CornerRadius = new(5);
            BorderThickness = new(1);
            Padding = new(1);
            Child = new StackPanel { Children = { _image, _title } };
            RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
            MouseEnter += (_, _) => ApplySurface();
            MouseLeave += (_, _) => ApplySurface();
            ToolTip = "";
            ToolTipOpening += (_, _) => DesktopFileContextMenu.UpdateTip(this, Icon);
            ApplySurface();
        }

        internal void Present(DesktopIcon icon, DesktopIconMetrics metrics, double scale, int titleWidth, ImageSource? image)
        {
            Icon = icon;
            Width = Math.Max(metrics.IconSize / scale + 4, metrics.CellWidth / scale - 2);
            _image.Width = _image.Height = metrics.IconSize / scale;
            _scale = scale;
            SetImage(image);
            System.Windows.Automation.AutomationProperties.SetName(this, icon.Name);
            _title.Present(icon.Name, metrics, scale, titleWidth, _selected);
        }

        // 慢速快捷方式超出预热预算时，首帧仍有文件类型图标。
        internal void SetImage(ImageSource? image)
        {
            if (image is BitmapSource source)
            {
                var dpi = 96 * _scale;
                if (!ReferenceEquals(_sourceBitmap, source) || _monitorBitmap?.DpiX != dpi)
                {
                    _sourceBitmap = source;
                    _monitorBitmap = ShellIconLoader.AtDpi(source, dpi);
                }
                _image.Source = _monitorBitmap;
                return;
            }
            _sourceBitmap = _monitorBitmap = null;
            _image.Source = image ?? TryFindResource(Icon.IsDirectory ? "FolderIcon" : "FileIcon") as ImageSource;
        }

        internal void SetSelected(bool selected)
        {
            if (_selected == selected) return;
            _selected = selected;
            _title.SetExpanded(selected);
            Panel.SetZIndex(this, selected ? 2 : 0);
            ApplySurface();
        }

        internal void SetDrop(bool drop)
        {
            _drop = drop;
            ApplySurface();
        }

        internal void SetTitleHidden(bool hidden)
        {
            _title.Visibility = hidden ? Visibility.Hidden : Visibility.Visible;
            _editing = hidden;
            ApplySurface();
        }

        internal bool HitTestTitle(Point tilePoint)
        {
            var topLeft = _title.TranslatePoint(new Point(0, 0), this);
            var rect = new Rect(topLeft, new Size(_title.ActualWidth, _title.ActualHeight));
            return rect.Contains(tilePoint);
        }

        internal Rect TitleBoundsIn(UIElement ancestor)
        {
            var topLeft = _title.TranslatePoint(new Point(0, 0), ancestor);
            var tileLeft = Canvas.GetLeft(this);
            var tileTop = Canvas.GetTop(this);
            if (_title.ActualWidth <= 0 || (topLeft == default && (tileLeft > 0 || tileTop > 0)))
            {
                // 尚未完成首次布局时按 Tile 画布坐标与图标高度推算标题区域，防止退回到左上角 (0,0)。
                var fallbackWidth = Math.Max(48, Width - 4);
                var fallbackLeft = double.IsNaN(tileLeft) ? 0 : tileLeft + 2;
                var fallbackTop = (double.IsNaN(tileTop) ? 0 : tileTop) + (_image.Height > 0 ? _image.Height : 48) + 4;
                return new Rect(fallbackLeft, fallbackTop, fallbackWidth, 20);
            }
            var width = _title.ActualWidth;
            var height = _title.ActualHeight > 0 ? _title.ActualHeight : 20;
            return new Rect(topLeft, new Size(width, height));
        }

        private void ApplySurface()
        {
            // 编辑期间弱化图标选中底色（接近 Windows 原生编辑态的淡色高亮），避免与编辑框抢视觉焦点。
            if (_editing)
            {
                Background = Hover;
                BorderBrush = Brushes.Transparent;
                return;
            }
            Background = _drop ? DropFill : _selected ? Selected : IsMouseOver ? Hover : Brushes.Transparent;
            BorderBrush = _drop || _selected ? Outline : Brushes.Transparent;
        }
    }

    private sealed class IconTitle : FrameworkElement
    {
        private string _name = "";
        private DesktopIconMetrics? _metrics;
        private double _scale;
        private int _width;
        private bool _expanded;
        private (string Name, int Width, bool Expanded, double Scale, bool Wrap, bool HighContrast)? _rendered;
        private BitmapSource? _text;

        internal void Present(string name, DesktopIconMetrics metrics, double scale, int width, bool expanded)
        {
            if (_name == name && _metrics == metrics && _scale == scale && _width == width && _expanded == expanded) return;
            if (_metrics is { } previous && (previous.FontFamily != metrics.FontFamily || previous.FontSize != metrics.FontSize ||
                previous.FontWeight != metrics.FontWeight || previous.Italic != metrics.Italic)) _rendered = null;
            (_name, _metrics, _scale, _width, _expanded) = (name, metrics, scale, width, expanded);
            InvalidateMeasure();
        }

        internal void SetExpanded(bool expanded)
        {
            _expanded = expanded;
            InvalidateMeasure();
        }

        protected override Size MeasureOverride(Size available)
        {
            if (_metrics is not { } metrics) return default;
            // 选中后长标签在高亮框内重新换行，整张原生位图都落在可见宽度内。
            var width = _expanded ? Math.Min(_width, Math.Max(1, (int)Math.Floor(available.Width * _scale))) : _width;
            var key = (_name, width, _expanded, _scale, metrics.Wrap, SystemParameters.HighContrast);
            if (_rendered != key)
            {
                _text = DesktopTitleRenderer.Render(_name, width, _expanded, _scale, metrics.Wrap, key.HighContrast);
                _rendered = key;
                InvalidateVisual();
            }
            return new(Math.Min(available.Width, width / _scale), _text?.Height ?? 0);
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (_text != null)
            {
                var left = Math.Round((ActualWidth - _text.Width) * _scale / 2) / _scale;
                dc.DrawImage(_text, new Rect(left, 0, _text.Width, _text.Height));
            }
        }
    }
}
