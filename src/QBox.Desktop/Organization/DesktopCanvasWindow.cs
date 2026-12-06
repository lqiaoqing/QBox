using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QBox.Core.Organization;
using QBox.Windows;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

internal sealed class DesktopCanvasWindow : Window
{
    private static readonly Brush Hover = new SolidColorBrush(Color.FromArgb(45, 230, 240, 255));
    private static readonly Brush Selected = new SolidColorBrush(Color.FromArgb(100, 58, 126, 209));
    private static readonly Brush Outline = new SolidColorBrush(Color.FromArgb(175, 166, 210, 255));
    private static readonly Brush DropFill = new SolidColorBrush(Color.FromArgb(85, 55, 147, 232));
    private readonly Canvas _canvas = new() { Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), Focusable = true };
    private readonly Canvas _preview = new() { IsHitTestVisible = false };
    private readonly Border _marquee = new() { Background = DropFill, BorderBrush = Outline, BorderThickness = new(1), IsHitTestVisible = false };
    private readonly DesktopClickGesture _gesture = new();
    private readonly Dictionary<string, Tile> _tiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly Screen _screen;
    private Tile? _pressed, _dropFolder;
    private Point? _marqueeStart;
    private string? _anchor;
    private bool _collapseOnRelease;
    private string[] _marqueeBefore = [];
    private DesktopGridSlot[] _previewSlots = [];
    private DesktopIconMetrics? _metrics;
    private bool _closing;

    internal nint Handle => new WindowInteropHelper(this).Handle;

    internal DesktopCanvasWindow(Screen screen, DesktopItemCommands files, Action<DesktopIcon> open,
        Func<DesktopDrop, Point, nint, bool> drop, Func<string[], Point, DesktopGridSlot[]> plan,
        Action<HwndSource, Point> backgroundMenu, Action doubleClick)
    {
        _screen = screen;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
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
        Content = _canvas;
        Panel.SetZIndex(_preview, 3);
        Panel.SetZIndex(_marquee, 4);
        _canvas.Children.Add(_preview);
        SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(Handle)!;
            source.AddHook(WindowMessage);
            void ApplyMonitorScale()
            {
                if (_closing || source.CompositionTarget is not { } target) return;
                var effective = target.TransformToDevice.M11;
                // 子窗继承 Explorer 宿主的 DPI 时，内容仍使用画布所在屏幕的 DIP。
                _canvas.LayoutTransform = new ScaleTransform(scale / effective, scale / effective);
            }
            source.DpiChanged += (_, _) => Dispatcher.BeginInvoke((Action)ApplyMonitorScale);
            DesktopDisplay.Attach(Handle);
            DesktopDisplay.Move(Handle, area.Left, area.Top, area.Width, area.Height);
            ApplyMonitorScale();
        };
        Closing += (_, _) =>
        {
            _closing = true;
            DesktopDisplay.Detach(Handle);
        };

        _canvas.PreviewMouseLeftButtonDown += (_, e) =>
        {
            var point = e.GetPosition(_canvas);
            _pressed = FindTile(e.OriginalSource);
            _gesture.Press(_pressed?.Icon.Target ?? "", point.X, point.Y);
            _collapseOnRelease = false;
            _canvas.Focus();
            var modifiers = Keyboard.Modifiers;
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
            if (_pressed is { } tile && dragging && _selected.Contains(tile.Icon.Target))
            {
                _gesture.Cancel();
                EndPress();
                DesktopItemCommands.DragIcons(_canvas, [tile.Icon.Target, .. _selected.Where(path => path != tile.Icon.Target)]);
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
            var activate = DesktopItemCommands.CompleteClick(_gesture, hit?.Icon.Target ?? "", point);
            if (_collapseOnRelease && hit == _pressed && hit != null) Select([hit.Icon.Target]);
            EndPress();
            e.Handled = true;
            if (Keyboard.Modifiers != ModifierKeys.None || !activate) return;
            if (hit == null) doubleClick();
            else open(hit.Icon);
        };
        _canvas.LostMouseCapture += (_, _) =>
        {
            if (_pressed == null && _marqueeStart == null) return;
            _gesture.Cancel();
            EndPress();
        };
        _canvas.PreviewMouseRightButtonUp += (_, e) =>
        {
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
            var selected = Selection();
            FrameworkElement anchor = selected.Length == 1 ? _tiles[selected[0].Target] : _canvas;
            files.Key(this, e, selected, () => Select(_tiles.Keys), anchor);
        };

        AllowDrop = true;
        DragOver += (_, e) =>
        {
            var tile = FindTile(e.OriginalSource);
            var request = DesktopItemCommands.ReadDrop(e, tile?.Icon);
            e.Effects = request?.Effect ?? DragDropEffects.None;
            SetDropFolder(e.Effects != DragDropEffects.None && request?.Folder != null ? tile : null);
            var slots = request is { Effect: not DragDropEffects.None, Folder: null } valid
                ? plan(valid.Paths, PointToScreen(e.GetPosition(this))) : [];
            ShowPreview(slots);
            if (request is { Folder: null } && slots.Length == 0) e.Effects = DragDropEffects.None;
            e.Handled = true;
        };
        DragLeave += (_, _) => ResetDrop();
        Drop += (_, e) =>
        {
            var request = DesktopItemCommands.ReadDrop(e, FindTile(e.OriginalSource)?.Icon);
            ResetDrop();
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            var point = PointToScreen(e.GetPosition(this));
            if (request is not { Effect: not DragDropEffects.None } valid ||
                (valid.Folder == null && plan(valid.Paths, point).Length == 0)) return;
            if (drop(valid, point, Handle)) e.Effects = valid.Effect;
        };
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
            _canvas.Children.Remove(_tiles[path]);
            _tiles.Remove(path);
            _selected.Remove(path);
        }
        var monitor = DesktopDisplay.Geometry(_screen);
        // Explorer 的 IFolderView 间距以桌面宿主的 DPI 表示。标签宽度以物理网格为准，不扣除选中框的内边距。
        var titleWidth = Math.Max(1, (int)Math.Round(metrics.CellWidth * DesktopDisplay.Dpi(Screen.PrimaryScreen!) - 4 * monitor.Scale));
        foreach (var (icon, position) in entries)
        {
            if (!_tiles.TryGetValue(icon.Target, out var tile))
            {
                tile = new Tile(icon);
                _tiles.Add(icon.Target, tile);
                _canvas.Children.Add(tile);
            }
            tile.Present(icon, metrics, monitor.Scale, titleWidth, images.GetValueOrDefault(icon.Target));
            var point = DesktopPlacement.ToLocal(monitor, position.X + metrics.IconOffsetX, position.Y + metrics.IconOffsetY);
            Position(tile, point.X + (metrics.IconSize / monitor.Scale - tile.Width) / 2, point.Y - 2);
            tile.SetSelected(_selected.Contains(icon.Target));
        }
    }

    internal void PresentImages(IReadOnlyDictionary<string, ImageSource?> images, IEnumerable<string> changed)
    {
        foreach (var target in changed)
            if (_tiles.TryGetValue(target, out var tile)) tile.SetImage(images.GetValueOrDefault(target));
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

    private DesktopIcon[] Selection() => _tiles.Values.Where(tile => _selected.Contains(tile.Icon.Target)).Select(tile => tile.Icon).ToArray();

    private void Select(IEnumerable<string> targets)
    {
        _selected.Clear();
        _selected.UnionWith(targets);
        foreach (var (path, tile) in _tiles) tile.SetSelected(_selected.Contains(path));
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
        if (!_closing && message == 0x0021) // WM_MOUSEACTIVATE
        {
            handled = true;
            return 3; // MA_NOACTIVATE
        }
        return 0;
    }

    private sealed class Tile : Border
    {
        private readonly Image _image = new() { HorizontalAlignment = HorizontalAlignment.Center };
        private readonly IconTitle _title = new() { Margin = new(0, 3, 0, 1), IsHitTestVisible = false };
        private BitmapSource? _sourceBitmap, _monitorBitmap;
        private double _scale;
        private bool _selected, _drop;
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
            ApplySurface();
        }

        internal void Present(DesktopIcon icon, DesktopIconMetrics metrics, double scale, int titleWidth, ImageSource? image)
        {
            Icon = icon;
            Width = Math.Max(24, metrics.CellWidth / scale - 2);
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

        private void ApplySurface()
        {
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
