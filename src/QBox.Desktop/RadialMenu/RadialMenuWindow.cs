using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using QBox.Core.Input;

namespace QBox.Desktop;

internal sealed record RadialMenuEntry(string Id, string Label, Geometry Icon, bool Enabled, string? DisabledReason);

/// <summary>快捷轮盘的矢量绘制、扇区命中与悬停/按下状态。</summary>
internal sealed class RadialMenuView : FrameworkElement
{
    public const double OuterDiameter = 364;
    public const double Radius = OuterDiameter / 2;
    public const double HubRadius = 60;
    public const double ShadowMargin = 32;
    public const double BaseSize = OuterDiameter + ShadowMargin * 2;
    private const double HoverDurationMs = 100;

    private readonly List<RadialMenuEntry> _items = [];
    private readonly DispatcherTimer _hoverTimer;
    private int _hoverRegion = RadialMenuLayout.Outside;
    private int _hoverFrom = RadialMenuLayout.Outside;
    private long _hoverStart;
    private int _pressedRegion = RadialMenuLayout.Outside;
    private double _scale = 1;

    public event Action<int>? RegionClicked;
    public event Action? CancelRequested;

    public RadialMenuView()
    {
        Focusable = false;
        SnapsToDevicePixels = true;
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = new ScaleTransform(1, 1);
        Effect = new DropShadowEffect
        {
            Color = Color.FromRgb(0x36, 0x2C, 0x24),
            BlurRadius = 23,
            ShadowDepth = 8,
            Direction = 270,
            Opacity = 0.18,
            RenderingBias = RenderingBias.Performance
        };
        _hoverTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _hoverTimer.Tick += (_, _) =>
        {
            if (Environment.TickCount64 - _hoverStart >= HoverDurationMs)
            {
                _hoverFrom = RadialMenuLayout.Outside;
                _hoverTimer.Stop();
            }
            InvalidateVisual();
        };
    }

    public int Count => _items.Count;
    public IReadOnlyList<RadialMenuEntry> Items => _items;

    public void SetItems(IEnumerable<RadialMenuEntry> items)
    {
        _items.Clear();
        _items.AddRange(items);
        _hoverRegion = _hoverFrom = _pressedRegion = RadialMenuLayout.Outside;
        _hoverTimer.Stop();
        InvalidateVisual();
    }

    public void SetScale(double scale)
    {
        _scale = Math.Clamp(scale, 0.1, 1.0);
        if (Effect is DropShadowEffect shadow)
        {
            shadow.BlurRadius = 23 * _scale;
            shadow.ShadowDepth = 8 * _scale;
        }
    }

    public int RegionAt(Point point)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return RadialMenuLayout.Outside;
        var scale = Math.Min(ActualWidth, ActualHeight) / BaseSize;
        if (scale <= 0) return RadialMenuLayout.Outside;
        var x = (point.X - ActualWidth / 2) / scale;
        var y = (point.Y - ActualHeight / 2) / scale;
        return RadialMenuLayout.HitTest(x, y, _items.Count);
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) =>
        new PointHitTestResult(this, hitTestParameters.HitPoint);

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseMove(e);
        SetHover(RegionAt(e.GetPosition(this)));
    }

    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_pressedRegion == RadialMenuLayout.Outside) SetHover(RadialMenuLayout.Outside);
    }

    protected override void OnMouseLeftButtonDown(System.Windows.Input.MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var region = RegionAt(e.GetPosition(this));
        if (region == RadialMenuLayout.Outside)
        {
            CancelRequested?.Invoke();
            return;
        }
        _pressedRegion = region;
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(System.Windows.Input.MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var pressed = _pressedRegion;
        _pressedRegion = RadialMenuLayout.Outside;
        if (IsMouseCaptured) ReleaseMouseCapture();
        InvalidateVisual();
        if (pressed == RadialMenuLayout.Outside) return;
        var region = RegionAt(e.GetPosition(this));
        if (region == pressed) RegionClicked?.Invoke(region);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(System.Windows.Input.MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_pressedRegion == RadialMenuLayout.Outside) return;
        _pressedRegion = RadialMenuLayout.Outside;
        InvalidateVisual();
    }

    private void SetHover(int region)
    {
        if (region == _hoverRegion) return;
        _hoverFrom = _hoverRegion;
        _hoverRegion = region;
        _hoverStart = Environment.TickCount64;
        if (_hoverFrom != _hoverRegion) _hoverTimer.Start();
        else _hoverTimer.Stop();
        InvalidateVisual();
    }

    private double HoverAlpha(int region)
    {
        if (region == RadialMenuLayout.Outside) return 0;
        var elapsed = Environment.TickCount64 - _hoverStart;
        var progress = Math.Clamp(elapsed / HoverDurationMs, 0, 1);
        if (region == _hoverRegion) return progress;
        if (region == _hoverFrom) return 1 - progress;
        return 0;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        // 透明分层窗口按像素透明度命中：给整个窗口铺一层 1/255 透明底，让角落点击留在窗口内按外部取消，不穿透到底层窗口。
        dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_items.Count == 0) return;
        var theme = QBoxTheme.Current;
        var surface = theme["Surface"];
        var ink = theme["Ink"];
        var accent = theme["Accent"];
        var onAccent = theme["OnAccent"];
        var border = theme["Border"];
        var muted = theme["Muted"];
        var pressedFill = theme["PrimaryPressed"];
        var pressedContent = theme["PrimaryPressedForeground"];

        var scale = Math.Min(ActualWidth, ActualHeight) / BaseSize;
        var dpi = VisualTreeHelper.GetDpi(this);
        var pixelsPerDip = dpi.PixelsPerDip * scale;
        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, ActualWidth / 2, ActualHeight / 2));

        var borderBrush = new SolidColorBrush(border);
        var borderPen = new Pen(borderBrush, 1.6) { LineJoin = PenLineJoin.Round };
        // 底层圆填充分隔线颜色，扇区之间自然形成约 2 DIP 的细分隔。
        dc.DrawEllipse(borderBrush, null, new Point(0, 0), Radius, Radius);

        var count = _items.Count;
        if (count == 1)
        {
            dc.DrawEllipse(new SolidColorBrush(FillFor(0, surface, accent, pressedFill)), borderPen, new Point(0, 0), Radius - 1, Radius - 1);
        }
        else
        {
            var step = 360.0 / count;
            for (var i = 0; i < count; i++)
            {
                var geometry = BuildSectorGeometry(i * step - step / 2, i * step + step / 2, Radius - 1, HubRadius);
                dc.DrawGeometry(new SolidColorBrush(FillFor(i, surface, accent, pressedFill)), borderPen, geometry);
            }
        }

        for (var i = 0; i < count; i++)
        {
            var step = 360.0 / count;
            var point = Polar(i * step, 124);
            var item = _items[i];
            var content = ContentFor(i, ink, accent, onAccent, muted, pressedContent);
            var opacity = item.Enabled ? 1.0 : 0.55;
            if (opacity < 1) dc.PushOpacity(opacity);
            var pen = new Pen(new SolidColorBrush(content), 1.7)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            dc.PushTransform(new TranslateTransform(point.X - 12, point.Y - 23));
            dc.DrawGeometry(null, pen, item.Icon);
            dc.Pop();
            DrawCenteredText(dc, item.Label, new Point(point.X, point.Y + 22), 13, content, FontWeights.Normal, pixelsPerDip);
            if (opacity < 1) dc.Pop();
        }

        DrawHub(dc, surface, accent, onAccent, border, muted, pressedFill, pressedContent, pixelsPerDip);
        dc.Pop();
    }

    private void DrawHub(DrawingContext dc, Color surface, Color accent, Color onAccent, Color border, Color muted,
        Color pressedFill, Color pressedContent, double pixelsPerDip)
    {
        var pressed = _pressedRegion == RadialMenuLayout.Hub;
        var hover = _hoverRegion == RadialMenuLayout.Hub ? HoverAlpha(RadialMenuLayout.Hub) : 0;
        var fill = pressed ? pressedFill : Blend(surface, accent, hover);
        var content = pressed ? pressedContent : Blend(accent, onAccent, hover);
        dc.DrawEllipse(new SolidColorBrush(fill), new Pen(new SolidColorBrush(border), 2), new Point(0, 0), HubRadius - 0.5, HubRadius - 0.5);

        var disabledReason = _hoverRegion >= 0 && _hoverRegion < _items.Count && !_items[_hoverRegion].Enabled
            ? _items[_hoverRegion].DisabledReason : null;
        if (!string.IsNullOrEmpty(disabledReason))
        {
            DrawWrappedText(dc, disabledReason, new Point(0, 0), 11.5, muted, 92, pixelsPerDip);
            return;
        }
        dc.DrawImage(WindowIconHelper.TaskbarIcon, new Rect(-13, -21, 26, 26));
        DrawCenteredText(dc, "工作台", new Point(0, 20), 13, content, FontWeights.Bold, pixelsPerDip);
    }

    private Color FillFor(int region, Color surface, Color accent, Color pressed)
    {
        if (_pressedRegion == region) return pressed;
        var item = _items[region];
        if (!item.Enabled) return surface;
        var alpha = _hoverRegion == region ? HoverAlpha(region) : 0;
        return Blend(surface, accent, alpha);
    }

    private Color ContentFor(int region, Color ink, Color accent, Color onAccent, Color muted, Color pressedContent)
    {
        if (_pressedRegion == region) return pressedContent;
        var item = _items[region];
        if (!item.Enabled) return muted;
        var alpha = _hoverRegion == region ? HoverAlpha(region) : 0;
        return Blend(ink, onAccent, alpha);
    }

    private static Geometry BuildSectorGeometry(double startDegrees, double endDegrees, double outer, double inner)
    {
        var startOuter = Polar(startDegrees, outer);
        var endOuter = Polar(endDegrees, outer);
        var endInner = Polar(endDegrees, inner);
        var startInner = Polar(startDegrees, inner);
        var large = endDegrees - startDegrees > 180;
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(startOuter, true, true);
            context.ArcTo(endOuter, new Size(outer, outer), 0, large, SweepDirection.Clockwise, true, false);
            context.LineTo(endInner, true, false);
            context.ArcTo(startInner, new Size(inner, inner), 0, large, SweepDirection.Counterclockwise, true, false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static Point Polar(double angleDegrees, double radius)
    {
        var radians = angleDegrees * Math.PI / 180.0;
        return new Point(radius * Math.Sin(radians), -radius * Math.Cos(radians));
    }

    private static Color Blend(Color from, Color to, double amount)
    {
        var t = Math.Clamp(amount, 0, 1);
        return Color.FromArgb(
            (byte)Math.Round(from.A + (to.A - from.A) * t),
            (byte)Math.Round(from.R + (to.R - from.R) * t),
            (byte)Math.Round(from.G + (to.G - from.G) * t),
            (byte)Math.Round(from.B + (to.B - from.B) * t));
    }

    private static void DrawCenteredText(DrawingContext dc, string text, Point baselineCenter, double fontSize, Color color,
        FontWeight weight, double pixelsPerDip)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, weight, FontStretches.Normal),
            fontSize, new SolidColorBrush(color), pixelsPerDip);
        dc.DrawText(formatted, new Point(baselineCenter.X - formatted.Width / 2, baselineCenter.Y - formatted.Baseline));
    }

    private static void DrawWrappedText(DrawingContext dc, string text, Point center, double fontSize, Color color,
        double maxWidth, double pixelsPerDip)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            fontSize, new SolidColorBrush(color), pixelsPerDip)
        {
            MaxTextWidth = maxWidth,
            TextAlignment = TextAlignment.Center
        };
        dc.DrawText(formatted, new Point(center.X - maxWidth / 2, center.Y - formatted.Height / 2));
    }
}

/// <summary>不激活、不进任务栏的置顶轮盘窗口，负责窗口样式、位置与弹出/取消动画。</summary>
internal sealed class RadialMenuWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080;
    private const long WsExNoActivate = 0x08000000;
    private const long WsExAppWindow = 0x00040000;
    private const int WmMouseActivate = 0x0021;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private static readonly nint HwndTopmost = new(-1);

    private HwndSource? _source;
    private readonly ScaleTransform _showTransform = new(1, 1);

    public RadialMenuView View { get; }

    public RadialMenuWindow()
    {
        Title = "QBox 快捷轮盘";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        Focusable = false;
        SizeToContent = SizeToContent.Manual;
        View = new RadialMenuView();
        Content = View;
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            _source = HwndSource.FromHwnd(hwnd);
            _source?.AddHook(WndProc);
            var style = GetWindowLongPtrW(hwnd, GwlExStyle).ToInt64();
            style = (style | WsExToolWindow | WsExNoActivate) & ~WsExAppWindow;
            SetWindowLongPtrW(hwnd, GwlExStyle, new nint(style));
        };
    }

    public nint ShowAt(double leftPx, double topPx, double sizeDip, double fitScale, double monitorDpiScale, bool animate)
    {
        Width = sizeDip;
        Height = sizeDip;
        View.Width = sizeDip;
        View.Height = sizeDip;
        View.SetScale(fitScale);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = leftPx / Math.Max(0.1, monitorDpiScale);
        Top = topPx / Math.Max(0.1, monitorDpiScale);
        Show();
        var hwnd = new WindowInteropHelper(this).Handle;
        var physicalSize = (int)Math.Round(sizeDip * Math.Max(0.1, monitorDpiScale));
        SetWindowPos(hwnd, HwndTopmost, (int)Math.Round(leftPx), (int)Math.Round(topPx), physicalSize, physicalSize, SwpNoActivate | SwpShowWindow);
        PlayShow(animate);
        return hwnd;
    }

    public void PlayShow(bool animate)
    {
        View.BeginAnimation(OpacityProperty, null);
        _showTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _showTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        View.RenderTransform = _showTransform;
        if (!animate)
        {
            View.Opacity = 1;
            _showTransform.ScaleX = _showTransform.ScaleY = 1;
            return;
        }
        View.Opacity = 0;
        _showTransform.ScaleX = _showTransform.ScaleY = 0.92;
        var duration = TimeSpan.FromMilliseconds(160);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        View.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
        _showTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.92, 1, duration) { EasingFunction = ease });
        _showTransform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.92, 1, duration) { EasingFunction = ease });
    }

    public void PlayCancel(bool animate, Action? completed)
    {
        View.BeginAnimation(OpacityProperty, null);
        _showTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _showTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        if (!animate)
        {
            completed?.Invoke();
            return;
        }
        var duration = TimeSpan.FromMilliseconds(90);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(1, 0, duration) { EasingFunction = ease };
        fade.Completed += (_, _) => completed?.Invoke();
        View.BeginAnimation(OpacityProperty, fade);
        _showTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.92, duration) { EasingFunction = ease });
        _showTransform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 0.92, duration) { EasingFunction = ease });
    }

    public void HideImmediately()
    {
        View.BeginAnimation(OpacityProperty, null);
        _showTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _showTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        View.Opacity = 1;
        _showTransform.ScaleX = _showTransform.ScaleY = 1;
        Hide();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        // 点击轮盘不激活窗口，保持前台目标窗口不变。
        if (msg == WmMouseActivate)
        {
            handled = true;
            return 3;
        }
        return 0;
    }

    protected override void OnClosed(EventArgs e)
    {
        _source?.RemoveHook(WndProc);
        _source = null;
        base.OnClosed(e);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", CharSet = CharSet.Unicode)]
    private static extern nint GetWindowLongPtrW(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", CharSet = CharSet.Unicode)]
    private static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
}

/// <summary>记录轮盘窗口位置，供已有快捷窗的外部点击监听判断点击是否落在轮盘上。</summary>
internal static class RadialMenuTracker
{
    private static nint _hwnd;

    public static void Attach(nint hwnd) => _hwnd = hwnd;
    public static void Detach() => _hwnd = 0;

    public static bool ContainsScreenPoint(int x, int y)
    {
        var hwnd = _hwnd;
        if (hwnd == 0 || !IsWindowVisible(hwnd)) return false;
        if (!GetWindowRect(hwnd, out var rect)) return false;
        return x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);
}

/// <summary>轮盘八个入口的图标与默认文案。</summary>
internal static class RadialMenuVisuals
{
    private static readonly Dictionary<string, (string Label, string Path)> Definitions = new(StringComparer.Ordinal)
    {
        [RadialMenuItems.Search] = ("搜索", "M17,10 A7,7 0 1 1 3,10 A7,7 0 1 1 17,10 M15,15 L21,21"),
        [RadialMenuItems.Clipboard] = ("剪贴板", "M8,5 H5 Q4,5 4,6 V20 Q4,21 5,21 H19 Q20,21 20,20 V6 Q20,5 19,5 H16 M9,3 H15 V7 H9 Z M8,12 H16 M8,16 H13"),
        [RadialMenuItems.Capture] = ("截图", "M3,9 V4 H8 M16,4 H21 V9 M21,15 V20 H16 M8,20 H3 V15 M9,12 H15 M12,9 V15"),
        [RadialMenuItems.Pin] = ("贴图", "M11,4 H4 Q2,4 2,6 V19 Q2,21 4,21 H18 Q20,21 20,19 V13 M3,17 L8,12 L13,17 L16,14 L20,18 M16,2 L22,8 M15,3 L14,7 L11,8 L16,13 L17,10 L21,9 M13,11 L9,15"),
        [RadialMenuItems.Translate] = ("翻译", "M2,6 H14 M8,3 V6 M12,6 Q10,15 3,17 M5,9 Q7,13 11,15 M11,21 L16,9 L21,21 M13,17 H19"),
        [RadialMenuItems.Notes] = ("速记", "M12,4 H5 Q3,4 3,6 V19 Q3,21 5,21 H18 Q20,21 20,19 V12 M9,15 L10,11 L19,2 L22,5 L13,14 Z"),
        [RadialMenuItems.Desktop] = ("桌面整理", "M3,3 H10 V10 H3 Z M14,3 H21 V10 H14 Z M3,14 H10 V21 H3 Z M14,14 H21 V21 H14 Z"),
        [RadialMenuItems.Settings] = ("设置", "M10,2 H14 L14.8,4.5 L16.8,5.4 L19.3,4.5 L21.3,8 L19.5,10 V14 L21.3,16 L19.3,19.5 L16.8,18.6 L14.8,19.5 L14,22 H10 L9.2,19.5 L7.2,18.6 L4.7,19.5 L2.7,16 L4.5,14 V10 L2.7,8 L4.7,4.5 L7.2,5.4 L9.2,4.5 Z M15.5,12 A3.5,3.5 0 1 1 8.5,12 A3.5,3.5 0 1 1 15.5,12")
    };

    private static readonly Dictionary<string, Geometry> Cache = new(StringComparer.Ordinal);

    public static (string Label, Geometry Icon) Describe(string id)
    {
        if (!Definitions.TryGetValue(id, out var definition)) return (id, Geometry.Empty);
        if (!Cache.TryGetValue(id, out var geometry))
        {
            geometry = Geometry.Parse(definition.Path);
            geometry.Freeze();
            Cache[id] = geometry;
        }
        return (definition.Label, geometry);
    }
}
