using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using QBox.Core.Organization;
using QBox.Windows;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

/// <summary>
/// 桌面整理模式下的高精度散放图标画布（每台显示器一个工作区透明窗口，不覆盖任务栏、不抢系统焦点）。
/// </summary>
internal sealed class DesktopCanvasWindow : Window
{
    internal const string IconDragFormat = "QBox.Desktop.IconTargets";
    private readonly Canvas _canvas = new();
    private static readonly Brush TileHitSurface = CreateTileHitSurface();
    private readonly Action<Point> _backgroundMenu;
    private readonly Action _doubleClick;
    private readonly Action<string[], Point> _drop;
    private FenceBounds[] _iconRegions = [];
    private readonly Screen _screen;
    private readonly Action<DesktopIcon> _open;
    private readonly Dictionary<DesktopIcon, StackPanel> _tiles = [];
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly Border _marquee = new()
    {
        Background = new SolidColorBrush(Color.FromArgb(65, 36, 113, 238)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(190, 43, 115, 240)),
        BorderThickness = new(1),
        IsHitTestVisible = false
    };
    private DesktopIcon? _anchor;
    private Point? _boxStart;
    private string[] _beforeBox = [];
    private (string Target, string Name, int X, int Y, int IconSize, ImageSource? Image)[] _rendered = [];
    private DesktopIconMetrics? _renderedMetrics;
    private bool _renderedHidden;
    internal nint Handle => new WindowInteropHelper(this).Handle;

    internal DesktopCanvasWindow(Screen screen, Action<string[], Point> drop, Action<DesktopAction> command,
        Action<DesktopIcon> open, DesktopItemCommands files, Action refresh, Action doubleClick,
        Func<DesktopWidgetKind, bool> widgetEnabled, Action<DesktopFenceSortMode> sort, Action<int> resize,
        Action toggleIcons, Func<bool> iconsVisible, Func<int?> iconSize)
    {
        _screen = screen;
        _open = open;
        _doubleClick = doubleClick;
        _drop = drop;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Content = _canvas;
        AllowDrop = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        SourceInitialized += (_, _) =>
        {
            var source = (HwndSource)PresentationSource.FromVisual(this);
            source.AddHook(WindowMessage);
            // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE：画布仅作为桌面背景交互面，绝不进入 Alt+Tab 或抢占前台焦点。
            var exStyle = GetWindowLong(Handle, -20);
            SetWindowLong(Handle, -20, (exStyle | 0x00000080 | 0x08000000) & ~0x00040000);
            DesktopDisplay.Attach(Handle);
            ApplyRegions(requireSuccess: true);
            PlaceToWorkingArea();
        };
        Closed += (_, _) => DesktopDisplay.Detach(Handle);
        DragOver += (_, e) =>
        {
            e.Effects = DragTargets(e.Data) is { Length: > 0 } ? DragDropEffects.Link : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += (_, e) =>
        {
            if (DragTargets(e.Data) is { Length: > 0 } targets) drop(targets, PointToScreen(e.GetPosition(this)));
            e.Handled = true;
        };

        _backgroundMenu = at =>
        {
            if (PresentationSource.FromVisual(this) is HwndSource source)
                DesktopFileContextMenu.ShowDesktopBackground(source, (int)at.X, (int)at.Y, refresh, command, widgetEnabled,
                    sort, resize, toggleIcons, iconsVisible(), iconSize(), () => files.Paste(this),
                    () => files.Create(true), () => files.Create(false), files.DisplaySettings, files.PersonalizationSettings);
        };

        _canvas.Focusable = true;
        PreviewKeyDown += (_, e) =>
        {
            var selection = Selected();
            FrameworkElement anchor = selection.Length == 1 && _tiles.TryGetValue(selection[0], out var tile) ? tile : _canvas;
            files.Key(this, e, selection, () => Select(_tiles.Keys), anchor);
        };
        Files = files;
    }

    internal void ShowBackgroundMenu(Point position) => _backgroundMenu(position);

    internal void BeginBlankSelection(Point position, bool doubleClick)
    {
        if (Handle == 0) return;
        EndMarquee();
        if (doubleClick) { _doubleClick(); return; }
        _beforeBox = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? [.. _selected] : [];
        if (_beforeBox.Length == 0) Select([]);
        _boxStart = _canvas.PointFromScreen(position);
    }

    internal void MoveBlankSelection(Point position)
    {
        if (Handle == 0 || _boxStart is not { } start) return;
        var end = _canvas.PointFromScreen(position);
        if (!_canvas.Children.Contains(_marquee) && Math.Abs(end.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(end.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var bounds = Rect.Intersect(new Rect(start, end), new Rect(_canvas.RenderSize));
        if (bounds.IsEmpty) return;
        if (!_canvas.Children.Contains(_marquee)) _canvas.Children.Add(_marquee);
        Canvas.SetLeft(_marquee, bounds.Left);
        Canvas.SetTop(_marquee, bounds.Top);
        _marquee.Width = bounds.Width;
        _marquee.Height = bounds.Height;
        ApplyRegions(bounds);
        var hit = _tiles.Where(pair => bounds.IntersectsWith(new Rect(pair.Value.TranslatePoint(default, _canvas), pair.Value.RenderSize)));
        Select(_tiles.Keys.Where(item => _beforeBox.Contains(item.Target, StringComparer.OrdinalIgnoreCase)).Concat(hit.Select(pair => pair.Key)));
    }

    internal void EndBlankSelection(Point position)
    {
        MoveBlankSelection(position);
        EndMarquee();
    }

    private DesktopItemCommands Files { get; }

    internal void PlaceToWorkingArea()
    {
        if (Handle == 0) return;
        var area = _screen.WorkingArea;
        DesktopDisplay.Move(Handle, area.Left, area.Top, area.Width, area.Height);
    }

    private nint WindowMessage(nint hwnd, int message, nint wp, nint lp, ref bool handled)
    {
        // 阻止点击画布空白或图标时把整个后台窗口激活抢焦点，防止触发 Z-Order 闪烁。
        if (message == 0x0021) // WM_MOUSEACTIVATE
        {
            handled = true;
            return 3; // MA_NOACTIVATE
        }
        if (message == 0x0112 && ((int)wp & 0xFFF0) == 0xF020) // WM_SYSCOMMAND SC_MINIMIZE
        {
            handled = true;
            return 0;
        }
        return 0;
    }

    private void EndMarquee()
    {
        _boxStart = null;
        if (!_canvas.Children.Contains(_marquee)) return;
        _canvas.Children.Remove(_marquee);
        ApplyRegions();
    }

    private static Brush CreateTileHitSurface()
    {
        var brush = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        brush.Freeze();
        return brush;
    }

    private FenceBounds ToPixelBounds(Rect bounds)
    {
        var scale = VisualTreeHelper.GetDpi(_canvas);
        return new((int)Math.Floor(bounds.Left * scale.DpiScaleX), (int)Math.Floor(bounds.Top * scale.DpiScaleY),
            (int)Math.Ceiling(bounds.Right * scale.DpiScaleX), (int)Math.Ceiling(bounds.Bottom * scale.DpiScaleY));
    }

    private void ApplyRegions(Rect? marquee = null, bool requireSuccess = false)
    {
        if (Handle == 0) return;
        FenceBounds[] regions = marquee is { } bounds ? [.. _iconRegions, ToPixelBounds(bounds)] : _iconRegions;
        if (!DesktopWindowLayer.RestrictToRegions(Handle, regions) && requireSuccess)
            throw new IOException("无法裁剪桌面图标窗口，已取消桌面接管。");
    }

    private DesktopIcon[] Selected() => _tiles.Keys.Where(item => _selected.Contains(item.Target)).ToArray();

    private void Select(IEnumerable<DesktopIcon> items)
    {
        var selected = items.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _selected.Clear();
        _selected.UnionWith(selected);
        foreach (var (icon, tile) in _tiles)
        {
            tile.Background = _selected.Contains(icon.Target)
                ? new SolidColorBrush(Color.FromArgb(95, 58, 134, 240))
                : TileHitSurface;
        }
    }

    internal void Present(IEnumerable<(DesktopIcon Icon, DesktopLoosePosition Position)> items, DesktopIconMetrics metrics,
        IReadOnlyDictionary<string, ImageSource?> images, bool hidden, int? iconSize)
    {
        if (hidden)
        {
            if (_renderedHidden && _tiles.Count == 0) return;
            _canvas.Children.Clear();
            _tiles.Clear();
            _rendered = [];
            _renderedHidden = true;
            _boxStart = null;
            _iconRegions = [];
            ApplyRegions(requireSuccess: true);
            return;
        }

        var ordered = items.OrderBy(entry => entry.Position.X).ThenBy(entry => entry.Position.Y).ToArray();
        var dpiScale = DesktopDisplay.Dpi(_screen);
        int GetIconSize(DesktopIcon item) => iconSize is { } size
            ? Math.Min((int)Math.Round(size * dpiScale), Math.Max(16, Math.Min(metrics.CellWidth - 6, metrics.CellHeight - 24)))
            : item.Position.IconSize;
        var nextState = ordered.Select(entry => (entry.Icon.Target, entry.Icon.Name, entry.Position.X, entry.Position.Y,
            GetIconSize(entry.Icon), images.GetValueOrDefault(entry.Icon.Target))).ToArray();

        // 若散放图标坐标、名称、图标图像均未变化，跳过重建，避免拖动或编辑格子时桌面闪烁。
        if (!_renderedHidden && _renderedMetrics == metrics && _rendered.SequenceEqual(nextState))
            return;

        _renderedHidden = false;
        _renderedMetrics = metrics;
        _rendered = nextState;
        _canvas.Children.Clear();
        _tiles.Clear();
        _boxStart = null;
        var regions = new List<FenceBounds>(ordered.Length);

        var area = _screen.WorkingArea;
        foreach (var (item, position) in ordered)
        {
            var size = GetIconSize(item);
            var iconWidth = size / dpiScale;
            var iconHeight = size / dpiScale;
            var titlePadding = (int)Math.Round(3 * dpiScale);
            var extraWidth = Math.Max(0, item.Position.CellWidth - titlePadding - item.Position.IconSize);
            // 双侧留白取偶数像素，避免 WPF 对半像素四舍五入后把图标向右移一像素。
            var labelWidth = (item.Position.IconSize + (extraWidth & ~1)) / dpiScale;
            var icon = new Image
            {
                Source = images.GetValueOrDefault(item.Target),
                Width = iconWidth,
                Height = iconHeight,
                Stretch = Stretch.Fill,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            var name = new IconTitle(item.Name, metrics, dpiScale)
            {
                Width = labelWidth,
                Margin = new Thickness(0, 4 / dpiScale, 0, 0)
            };
            var tile = new StackPanel
            {
                Width = labelWidth,
                Background = TileHitSurface,
                Focusable = true
            };
            tile.Children.Add(icon);
            tile.Children.Add(name);
            System.Windows.Automation.AutomationProperties.SetName(tile, item.Name);

            Point? down = null;
            var collapseOnClick = false;
            tile.MouseLeftButtonDown += (_, e) =>
            {
                tile.Focus();
                if (e.ClickCount == 2) { _open(item); e.Handled = true; return; }
                down = e.GetPosition(tile);
                var modifiers = Keyboard.Modifiers;
                collapseOnClick = modifiers == ModifierKeys.None && _selected.Contains(item.Target);
                if (modifiers.HasFlag(ModifierKeys.Shift) && _anchor != null &&
                    _tiles.Keys.FirstOrDefault(icon => icon.Target == _anchor.Target) is { } first)
                {
                    var order = _tiles.Keys.ToList();
                    var a = order.IndexOf(first);
                    var b = order.IndexOf(item);
                    Select(order.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1));
                }
                else if (modifiers.HasFlag(ModifierKeys.Control))
                    Select(_selected.Contains(item.Target) ? Selected().Where(icon => icon != item) : [.. Selected(), item]);
                else if (!collapseOnClick) Select([item]);
                if (!modifiers.HasFlag(ModifierKeys.Shift)) _anchor = item;
                tile.CaptureMouse();
                e.Handled = true;
            };
            tile.MouseLeftButtonUp += (_, _) =>
            {
                if (down != null && collapseOnClick) Select([item]);
                down = null;
                if (tile.IsMouseCaptured) tile.ReleaseMouseCapture();
            };
            tile.MouseMove += (_, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || down is not { } start ||
                    (e.GetPosition(tile) - start).Length < SystemParameters.MinimumHorizontalDragDistance ||
                    !_selected.Contains(item.Target)) return;
                down = null;
                tile.ReleaseMouseCapture();
                DragIcons(tile, Selected().Select(icon => icon.Target).ToArray(), _drop);
            };
            tile.PreviewMouseRightButtonUp += (_, e) =>
            {
                if (!_selected.Contains(item.Target)) Select([item]);
                tile.Focus();
                var at = PointToScreen(e.GetPosition(this));
                e.Handled = Files.ShowMenu(this, Selected(), at);
            };

            // 使用从原生 ListView 读取的真实偏移对齐位置，并按当前显示器真实 DPI 换算为工作区 DIP。
            Canvas.SetLeft(tile, (position.X + metrics.IconOffsetX - area.Left) / dpiScale + (iconWidth - labelWidth) / 2);
            Canvas.SetTop(tile, (position.Y + metrics.IconOffsetY - area.Top) / dpiScale);
            _canvas.Children.Add(tile);
            tile.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var origin = new Point(Canvas.GetLeft(tile), Canvas.GetTop(tile));
            regions.Add(ToPixelBounds(new Rect(origin, tile.DesiredSize)));
            _tiles.Add(item, tile);
        }
        _iconRegions = [.. regions];
        ApplyRegions(requireSuccess: true);
        Select(Selected());
    }

    internal static void DragIcons(UIElement source, string[] targets, Action<string[], Point> blankDrop)
    {
        var released = false;
        QueryContinueDragEventHandler observe = (_, e) =>
            released = !e.EscapePressed && (e.KeyStates & DragDropKeyStates.LeftMouseButton) == 0;
        source.AddHandler(DragDrop.QueryContinueDragEvent, observe, handledEventsToo: true);
        DragDropEffects effect;
        try { effect = DragDrop.DoDragDrop(source, new DataObject(IconDragFormat, targets), DragDropEffects.Link); }
        finally { source.RemoveHandler(DragDrop.QueryContinueDragEvent, observe); }

        // 图标层只占图标区域。松手落在 Explorer 空白处时，由拖动发起方完成 QBox 内部散放。
        if (effect != DragDropEffects.None || !released) return;
        var at = System.Windows.Forms.Cursor.Position;
        if (System.Windows.Forms.Screen.FromPoint(at).WorkingArea.Contains(at) &&
            DesktopWindowLayer.IsDesktopBackground(at.X, at.Y, NativeDesktopGuard.FindDefView()))
            blankDrop(targets, new Point(at.X, at.Y));
    }

    internal static string[]? DragTargets(IDataObject data) =>
        data.GetData(IconDragFormat) as string[] ?? data.GetData(DataFormats.FileDrop) as string[];

    private sealed class IconTitle : FrameworkElement
    {
        private readonly string _title;
        private readonly DesktopIconMetrics _metrics;
        private readonly double _dpiScale;
        private FormattedText? _first, _second;
        private FormattedText? _firstShadow, _secondShadow;
        private double _lineGap, _shadowDx, _shadowDy;

        internal IconTitle(string title, DesktopIconMetrics metrics, double dpiScale)
        {
            _title = title;
            _metrics = metrics;
            _dpiScale = dpiScale > 0 ? dpiScale : 1;
            // 不使用 WPF BitmapEffect/DropShadowEffect，避免高 DPI 下字体被强制低分辨率栅格化发虚。
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);
        }

        protected override Size MeasureOverride(Size available)
        {
            _lineGap = 2 / _dpiScale;
            _shadowDx = 0.85 / _dpiScale;
            _shadowDy = 1.0 / _dpiScale;
            var typeface = new Typeface(new FontFamily(_metrics.FontFamily), _metrics.Italic ? FontStyles.Italic : FontStyles.Normal,
                FontWeight.FromOpenTypeWeight(Math.Clamp(_metrics.FontWeight, 1, 999)), FontStretches.Normal);
            var width = Math.Max(1, double.IsInfinity(available.Width) ? Width : available.Width);
            var shadowBrush = new SolidColorBrush(Color.FromArgb(185, 0, 0, 0));
            var mainBrush = SystemParameters.HighContrast ? SystemColors.WindowTextBrush : Brushes.White;

            FormattedText Format(string text, Brush brush) => new(text, CultureInfo.CurrentUICulture, FlowDirection, typeface,
                _metrics.FontSize, brush, _dpiScale);

            FormattedText Line(string text, Brush brush)
            {
                var line = Format(text, brush);
                line.MaxTextWidth = width;
                line.MaxLineCount = 1;
                line.Trimming = TextTrimming.CharacterEllipsis;
                line.TextAlignment = TextAlignment.Center;
                return line;
            }

            var boundary = 0;
            if (_metrics.Wrap && Format(_title, mainBrush).Width > width)
            {
                // 对齐 Windows Explorer 断行习惯：优先在空格、连字符或下划线后换行，否则按字素宽度折行。
                for (var i = 0; i < _title.Length; i++)
                {
                    if (_title[i] is not (' ' or '-' or '_')) continue;
                    var breakAt = _title[i] == ' ' ? i : i + 1;
                    if (breakAt <= 0 || breakAt >= _title.Length) continue;
                    if (Format(_title[..breakAt], mainBrush).Width > width && boundary != 0) break;
                    boundary = breakAt;
                    if (Format(_title[..breakAt], mainBrush).Width > width) break;
                }
                if (boundary == 0)
                {
                    var elements = StringInfo.ParseCombiningCharacters(_title);
                    boundary = elements.LastOrDefault(index => Format(_title[..index], mainBrush).Width <= width);
                }
            }
            var firstText = boundary > 0 ? _title[..boundary] : _title;
            var secondText = boundary > 0 ? _title[boundary..].TrimStart() : null;
            _first = Line(firstText, mainBrush);
            _second = string.IsNullOrEmpty(secondText) ? null : Line(secondText, mainBrush);
            if (!SystemParameters.HighContrast)
            {
                _firstShadow = Line(firstText, shadowBrush);
                _secondShadow = _second == null ? null : Line(secondText!, shadowBrush);
            }
            return new(Width, _first.Height + (_second == null ? 0 : _second.Height + _lineGap));
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (_first == null) return;
            if (_firstShadow != null) drawingContext.DrawText(_firstShadow, new Point(_shadowDx, _shadowDy));
            drawingContext.DrawText(_first, default);
            if (_second != null)
            {
                var y = _first.Height + _lineGap;
                if (_secondShadow != null) drawingContext.DrawText(_secondShadow, new Point(_shadowDx, y + _shadowDy));
                drawingContext.DrawText(_second, new Point(0, y));
            }
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint hwnd, int index, int value);
}
