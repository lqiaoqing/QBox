using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace QBox.Desktop.Capture;

/// <summary>
/// PixPin 风格置顶贴图浮窗：支持拖动、滚轮缩放、Ctrl+滚轮透明度调节及右键操作。
/// 以虚拟桌面物理像素作为单一真相源，避免高 DPI 下边框取整差 1px 触发全图重采样。
/// </summary>
public partial class PinImageWindow : Window
{
    private readonly BitmapSource _source;
    private readonly Action<BitmapSource> _copyToClipboard;
    private readonly Action<string> _copyOcrToClipboard;
    private readonly Action<BitmapSource> _openOcrPanel;
    private readonly Action<PinImageWindow> _onClosedCallback;
    private readonly Action _closeAllPins;
    private readonly Action<PinImageWindow>? _onCollapseChanged;
    private readonly DispatcherTimer _hudTimer;
    private readonly int _anchorLeftPx;
    private readonly int _anchorTopPx;
    private double _zoom;
    private bool _showBorder = true;
    private bool _isCollapsed;
    private int _expandedLeftPx;
    private int _expandedTopPx;
    private bool _hasExpandedRect;
    private bool _isDragging;
    private bool _pendingDpiSync;
    private MenuItem? _collapseMenuItem;

    public string PinId { get; } = Guid.NewGuid().ToString("N");
    public int PixelWidth => _source.PixelWidth;
    public int PixelHeight => _source.PixelHeight;
    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.Now;
    public BitmapSource SourceBitmap => _source;
    public bool IsCollapsed => _isCollapsed;
    public string SummaryText => $"{(_isCollapsed ? "已收纳 · " : "")}{PixelWidth} × {PixelHeight} · {(int)Math.Round(_zoom * 100)}%";

    internal PinImageWindow(
        BitmapSource source,
        int anchorLeftPx,
        int anchorTopPx,
        double initialZoom,
        Action<BitmapSource> copyToClipboard,
        Action<string> copyOcrToClipboard,
        Action<BitmapSource> openOcrPanel,
        Action<PinImageWindow> onClosedCallback,
        Action closeAllPins,
        Action<PinImageWindow>? onCollapseChanged = null)
    {
        _source = source;
        _anchorLeftPx = anchorLeftPx;
        _anchorTopPx = anchorTopPx;
        _zoom = Math.Clamp(initialZoom, 0.2, 5.0);
        if (Math.Abs(_zoom - 1.0) < 0.005) _zoom = 1.0;
        _copyToClipboard = copyToClipboard;
        _copyOcrToClipboard = copyOcrToClipboard;
        _openOcrPanel = openOcrPanel;
        _onClosedCallback = onClosedCallback;
        _closeAllPins = closeAllPins;
        _onCollapseChanged = onCollapseChanged;

        InitializeComponent();
        PinImage.Source = source;
        CollapsedThumb.Source = CreateCollapsedThumbnail(source, 120);

        _hudTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(950)
        };
        _hudTimer.Tick += (_, _) => { _hudTimer.Stop(); HudBadge.Visibility = Visibility.Collapsed; };

        // 首次创建前按目标显示器 DPI 预填近似 DIP 尺寸与位置，使窗口尽量直接落在目标屏上。
        var (scaleX, scaleY) = GetDpiScaleAtPoint(_anchorLeftPx, _anchorTopPx);
        var (borderX, borderY, imgW, imgH, winW, winH) = ComputeLayoutPixels(scaleX, scaleY);
        ApplyVisualMetrics(scaleX, scaleY, borderX, borderY, imgW, imgH);
        Left = (_anchorLeftPx - borderX) / scaleX;
        Top = (_anchorTopPx - borderY) / scaleY;
        Width = winW / scaleX;
        Height = winH / scaleY;

        // HWND 已创建且尚未首帧绘制时，以整数物理像素精确落位，避免混合 DPI 跨屏偏移。
        SourceInitialized += (_, _) =>
        {
            var (curScaleX, curScaleY) = GetCurrentDpiScale();
            var (bx, by, iw, ih, ww, wh) = ComputeLayoutPixels(curScaleX, curScaleY);
            ApplyVisualMetrics(curScaleX, curScaleY, bx, by, iw, ih);
            SetPhysicalBounds(_anchorLeftPx - bx, _anchorTopPx - by, ww, wh);
        };

        Loaded += (_, _) =>
        {
            Activate();
            Focus();
            ShowHud("已贴图 · 滚轮缩放 / 双击关闭");
        };

        SetupContextMenu();
    }

    public void FocusAndReveal()
    {
        if (!IsVisible) Show();
        if (_isCollapsed)
        {
            ToggleCollapseToIcon();
            return;
        }
        WindowState = WindowState.Normal;
        Activate();
        ShowHud($"{(int)Math.Round(_zoom * 100)}%");
    }

    public void CollapseToIcon()
    {
        if (!_isCollapsed) ToggleCollapseToIcon();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (_isCollapsed) return;

        var scaleX = newDpi.DpiScaleX > 0 ? newDpi.DpiScaleX : 1.0;
        var scaleY = newDpi.DpiScaleY > 0 ? newDpi.DpiScaleY : 1.0;
        var (borderX, borderY, imgW, imgH, _, _) = ComputeLayoutPixels(scaleX, scaleY);
        ApplyVisualMetrics(scaleX, scaleY, borderX, borderY, imgW, imgH);

        // 拖拽模态循环中不强改窗口位置，避免和系统拖动冲突；松手后再校准物理尺寸。
        if (_isDragging)
            _pendingDpiSync = true;
        else
            ApplyZoom(anchorCenter: true);
    }

    private void SetupContextMenu()
    {
        var menu = new ContextMenu();
        void Add(string text, Action action)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("复制图片 (Ctrl+C)", () => { _copyToClipboard(_source); ShowHud("已复制"); });
        Add("提取图中文字 (OCR) (Shift+C)", () => _ = ExtractOcrTextAsync());
        Add("打开 OCR 排版面板… (Ctrl+O)", () => _openOcrPanel(_source));
        Add("另存为… (Ctrl+S)", SaveImageAs);
        menu.Items.Add(new Separator());
        Add("重置 100% 大小 (1)", () => { if (_isCollapsed) ToggleCollapseToIcon(); _zoom = 1.0; Opacity = 1.0; ApplyZoom(anchorCenter: true); ShowHud("100%"); });
        _collapseMenuItem = new MenuItem { Header = "收纳为小图标 (M)" };
        _collapseMenuItem.Click += (_, _) => ToggleCollapseToIcon();
        menu.Items.Add(_collapseMenuItem);
        Add("显示/隐藏外框 (H)", ToggleBorder);
        Add("切换置顶", () => { Topmost = !Topmost; ShowHud(Topmost ? "已置顶" : "取消置顶"); });
        menu.Items.Add(new Separator());
        Add("关闭当前贴图 (Esc / 双击)", Close);
        Add("关闭全部贴图", _closeAllPins);
        ContextMenu = menu;
    }

    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // 右键菜单弹出前无需额外动作，保留挂接点。
    }

    private void OnCollapseButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ToggleCollapseToIcon();
    }

    private void OnWindowMouseEnter(object sender, MouseEventArgs e)
    {
        if (!_isCollapsed) CollapseBtn.Visibility = Visibility.Visible;
        else CollapsedBadge.BorderBrush = (Brush)FindResource("WarmAccent");
    }

    private void OnWindowMouseLeave(object sender, MouseEventArgs e)
    {
        CollapseBtn.Visibility = Visibility.Collapsed;
        if (_isCollapsed) CollapsedBadge.BorderBrush = (Brush)FindResource("WarmBorder");
    }

    /// <summary>
    /// 在完整贴图与 56×56 桌面右侧收纳小图标之间零延迟切换；展开时严格还原到收纳前的物理像素位置与尺寸。
    /// </summary>
    public void ToggleCollapseToIcon()
    {
        if (!_isCollapsed)
        {
            if (TryGetPhysicalRect(out var rect))
            {
                _expandedLeftPx = rect.Left;
                _expandedTopPx = rect.Top;
                _hasExpandedRect = true;
            }
            _isCollapsed = true;
            CollapseBtn.Visibility = Visibility.Collapsed;
            PinImage.Visibility = Visibility.Collapsed;
            CollapsedBadge.Visibility = Visibility.Visible;
            FrameBorder.BorderThickness = new Thickness(0);
            FrameBorder.CornerRadius = new CornerRadius(0);
            FrameBorder.Background = Brushes.Transparent;
            if (_collapseMenuItem != null) _collapseMenuItem.Header = "展开还原贴图 (M)";
            _onCollapseChanged?.Invoke(this);
        }
        else
        {
            _isCollapsed = false;
            CollapsedBadge.Visibility = Visibility.Collapsed;
            PinImage.Visibility = Visibility.Visible;
            FrameBorder.CornerRadius = new CornerRadius(0);
            FrameBorder.Background = (Brush)FindResource("WarmSurface");

            var savedLeftPx = _hasExpandedRect ? _expandedLeftPx : _anchorLeftPx;
            var savedTopPx = _hasExpandedRect ? _expandedTopPx : _anchorTopPx;
            var (scaleX, scaleY) = GetDpiScaleAtPoint(savedLeftPx, savedTopPx);
            var (borderX, borderY, imgW, imgH, winW, winH) = ComputeLayoutPixels(scaleX, scaleY);
            ApplyVisualMetrics(scaleX, scaleY, borderX, borderY, imgW, imgH);

            var vs = System.Windows.Forms.SystemInformation.VirtualScreen;
            var targetLeftPx = Math.Clamp(savedLeftPx, vs.Left, Math.Max(vs.Left, vs.Right - winW));
            var targetTopPx = Math.Clamp(savedTopPx, vs.Top, Math.Max(vs.Top, vs.Bottom - winH));

            if (_collapseMenuItem != null) _collapseMenuItem.Header = "收纳为小图标 (M)";
            SetPhysicalBounds(targetLeftPx, targetTopPx, winW, winH);
            _onCollapseChanged?.Invoke(this);
            Activate();
            ShowHud("已还原");
        }
    }

    /// <summary>
    /// 由 CaptureService 调用：直接定位到桌面右侧对齐槽位，避免多窗口同时动画相互打断。
    /// </summary>
    internal void SetCollapsedSlot(double targetLeft, double targetTop, double iconSize = 56.0)
    {
        if (!_isCollapsed) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        var ps = PresentationSource.FromVisual(this);
        if (hwnd != 0 && ps?.CompositionTarget != null)
        {
            var m = ps.CompositionTarget.TransformToDevice;
            var px = (int)Math.Round(targetLeft * m.M11);
            var py = (int)Math.Round(targetTop * m.M22);
            var pw = Math.Max(24, (int)Math.Round(iconSize * m.M11));
            var ph = Math.Max(24, (int)Math.Round(iconSize * m.M22));
            SetWindowPos(hwnd, 0, px, py, pw, ph, SwpNoZOrder | SwpNoActivate);
            return;
        }
        Left = targetLeft;
        Top = targetTop;
        Width = iconSize;
        Height = iconSize;
    }

    private (double ScaleX, double ScaleY) GetCurrentDpiScale()
    {
        var ct = PresentationSource.FromVisual(this)?.CompositionTarget;
        if (ct != null)
        {
            var sx = ct.TransformToDevice.M11;
            var sy = ct.TransformToDevice.M22;
            if (sx > 0 && sy > 0) return (sx, sy);
        }
        return GetDpiScaleAtPoint(_anchorLeftPx, _anchorTopPx);
    }

    private static (double ScaleX, double ScaleY) GetDpiScaleAtPoint(int xPx, int yPx)
    {
        var monitor = MonitorFromPoint(new NativePoint { X = xPx, Y = yPx }, MonitorDefaultToNearest);
        if (monitor != 0 && GetDpiForMonitor(monitor, MdtEffectiveDpi, out var dpiX, out var dpiY) == 0 && dpiX > 0 && dpiY > 0)
            return (dpiX / 96.0, dpiY / 96.0);
        return (1.0, 1.0);
    }

    private int ComputeBorderPx(double dpiScale) =>
        _showBorder ? Math.Max(1, (int)Math.Round(2.0 * dpiScale)) : 0;

    /// <summary>
    /// 在物理像素空间计算边框、图像与窗口尺寸。最小 24px 保护仅作用于窗口槽位，
    /// 并将槽位与图像差值补为偶数，保证细长图居中起点始终落在整数物理像素上。
    /// </summary>
    private (int BorderX, int BorderY, int ImgW, int ImgH, int WinW, int WinH) ComputeLayoutPixels(double scaleX, double scaleY)
    {
        var borderX = ComputeBorderPx(scaleX);
        var borderY = ComputeBorderPx(scaleY);
        var isExact100 = Math.Abs(_zoom - 1.0) < 0.0001;
        var imgW = isExact100 ? _source.PixelWidth : Math.Max(1, (int)Math.Round(_source.PixelWidth * _zoom));
        var imgH = isExact100 ? _source.PixelHeight : Math.Max(1, (int)Math.Round(_source.PixelHeight * _zoom));

        var slotW = Math.Max(24, imgW);
        var slotH = Math.Max(24, imgH);
        if (slotW > imgW && ((slotW - imgW) & 1) != 0) slotW++;
        if (slotH > imgH && ((slotH - imgH) & 1) != 0) slotH++;

        return (borderX, borderY, imgW, imgH, slotW + borderX * 2, slotH + borderY * 2);
    }

    private void ApplyVisualMetrics(double scaleX, double scaleY, int borderX, int borderY, int imgW, int imgH)
    {
        FrameBorder.BorderThickness = new Thickness(borderX / scaleX, borderY / scaleY, borderX / scaleX, borderY / scaleY);
        PinImage.Width = imgW / scaleX;
        PinImage.Height = imgH / scaleY;
        var isExact1To1 = imgW == _source.PixelWidth && imgH == _source.PixelHeight;
        // 严格 1:1 时启用最近邻作为浮点尾差兜底保险；缩放态保持高质量插值。
        RenderOptions.SetBitmapScalingMode(PinImage, isExact1To1 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
    }

    private bool TryGetPhysicalRect(out NativeRect rect)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0 && GetWindowRect(hwnd, out rect))
            return true;
        rect = default;
        return false;
    }

    private void SetPhysicalBounds(int leftPx, int topPx, int widthPx, int heightPx)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            SetWindowPos(hwnd, 0, leftPx, topPx, widthPx, heightPx, SwpNoZOrder | SwpNoActivate);
            return;
        }
        var (scaleX, scaleY) = GetDpiScaleAtPoint(leftPx, topPx);
        Left = leftPx / scaleX;
        Top = topPx / scaleY;
        Width = widthPx / scaleX;
        Height = heightPx / scaleY;
    }

    private static BitmapSource CreateCollapsedThumbnail(BitmapSource source, int maxSide)
    {
        if (source.PixelWidth <= maxSide && source.PixelHeight <= maxSide)
            return source;
        var scale = Math.Min((double)maxSide / source.PixelWidth, (double)maxSide / source.PixelHeight);
        var tb = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        tb.Freeze();
        return tb;
    }

    private void ToggleBorder()
    {
        if (_isCollapsed) return;
        var (scaleX, scaleY) = GetCurrentDpiScale();
        var oldBorderX = ComputeBorderPx(scaleX);
        var oldBorderY = ComputeBorderPx(scaleY);
        var hasRect = TryGetPhysicalRect(out var rect);

        _showBorder = !_showBorder;
        var (borderX, borderY, imgW, imgH, winW, winH) = ComputeLayoutPixels(scaleX, scaleY);
        ApplyVisualMetrics(scaleX, scaleY, borderX, borderY, imgW, imgH);

        // 按边框像素差值反向平移左上角，切换外框时画面内容纹丝不动。
        if (hasRect)
            SetPhysicalBounds(rect.Left + (oldBorderX - borderX), rect.Top + (oldBorderY - borderY), winW, winH);
        else
            ApplyZoom(anchorCenter: false);
    }

    private void ApplyZoom(bool anchorCenter = true)
    {
        var (scaleX, scaleY) = GetCurrentDpiScale();
        var (borderX, borderY, imgW, imgH, winW, winH) = ComputeLayoutPixels(scaleX, scaleY);
        ApplyVisualMetrics(scaleX, scaleY, borderX, borderY, imgW, imgH);

        if (!TryGetPhysicalRect(out var rect))
        {
            SetPhysicalBounds(_anchorLeftPx - borderX, _anchorTopPx - borderY, winW, winH);
            return;
        }
        var nextLeftPx = rect.Left;
        var nextTopPx = rect.Top;
        if (anchorCenter && IsLoaded)
        {
            var cx = rect.Left + (rect.Right - rect.Left) / 2.0;
            var cy = rect.Top + (rect.Bottom - rect.Top) / 2.0;
            nextLeftPx = (int)Math.Round(cx - winW / 2.0);
            nextTopPx = (int)Math.Round(cy - winH / 2.0);
        }
        SetPhysicalBounds(nextLeftPx, nextTopPx, winW, winH);
    }

    private void ShowHud(string text)
    {
        HudText.Text = text;
        HudBadge.Visibility = Visibility.Visible;
        _hudTimer.Stop();
        _hudTimer.Start();
    }

    private void SaveImageAs()
    {
        var picker = new SaveFileDialog
        {
            Title = "保存贴图",
            Filter = "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg;*.jpeg)|*.jpg;*.jpeg",
            DefaultExt = ".png",
            FileName = $"QBox-Pin-{DateTime.Now:yyyyMMdd-HHmmss}.png"
        };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            CaptureService.SaveBitmapToFileAtomic(_source, picker.FileName);
            ShowHud("已保存图片");
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"保存失败：{error.Message}\n原文件未被修改，可重新按 Ctrl+S 另存为。", "QBox 贴图", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        var startLeft = Left;
        var startTop = Top;
        _isDragging = true;
        try { DragMove(); }
        catch (InvalidOperationException) { }
        finally { _isDragging = false; }

        if (!_isCollapsed && _pendingDpiSync)
        {
            _pendingDpiSync = false;
            ApplyZoom(anchorCenter: false);
        }
        // 收纳为小图标状态下，单击（未明显拖拽）即展开还原贴图
        if (_isCollapsed && Math.Abs(Left - startLeft) < 3 && Math.Abs(Top - startTop) < 3)
            ToggleCollapseToIcon();
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_isCollapsed) return;
        if (e.ChangedButton == MouseButton.Left) Close();
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle) Close();
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isCollapsed) return;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            Opacity = Math.Clamp(Opacity + (e.Delta > 0 ? 0.1 : -0.1), 0.15, 1.0);
            ShowHud($"透明度 {(int)Math.Round(Opacity * 100)}%");
            e.Handled = true;
            return;
        }
        var (scaleX, scaleY) = GetCurrentDpiScale();
        var borderX = ComputeBorderPx(scaleX);
        var borderY = ComputeBorderPx(scaleY);
        var hwnd = new WindowInteropHelper(this).Handle;
        var workPx = hwnd != 0
            ? System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea
            : System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;
        var maxScaleW = Math.Max(1.0, (workPx.Width * 0.96 - borderX * 2) / Math.Max(1.0, _source.PixelWidth));
        var maxScaleH = Math.Max(1.0, (workPx.Height * 0.96 - borderY * 2) / Math.Max(1.0, _source.PixelHeight));
        var maxZoom = Math.Min(5.0, Math.Min(maxScaleW, maxScaleH));

        var factor = e.Delta > 0 ? 1.1 : 1.0 / 1.1;
        _zoom = Math.Clamp(_zoom * factor, 0.2, maxZoom);
        // 磁吸回精确 1.0，避免反复滚轮缩放因浮点累乘无法回到严格 1:1。
        if (Math.Abs(_zoom - 1.0) < 0.015) _zoom = 1.0;
        ApplyZoom(anchorCenter: true);
        ShowHud($"{(int)Math.Round(_zoom * 100)}%");
        e.Handled = true;
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            _ => e.Key
        };
        var mods = Keyboard.Modifiers;
        if (key is Key.Escape or Key.Delete)
        {
            e.Handled = true;
            Close();
        }
        else if (mods == ModifierKeys.Control && key == Key.C)
        {
            e.Handled = true;
            _copyToClipboard(_source);
            ShowHud("已复制");
        }
        else if (mods == ModifierKeys.Shift && key == Key.C)
        {
            e.Handled = true;
            _ = ExtractOcrTextAsync();
        }
        else if (mods == ModifierKeys.Control && key == Key.O)
        {
            e.Handled = true;
            _openOcrPanel(_source);
        }
        else if (mods == ModifierKeys.Control && key == Key.S)
        {
            e.Handled = true;
            SaveImageAs();
        }
        else if (mods == ModifierKeys.None && key is Key.D1 or Key.NumPad1 or Key.D0)
        {
            e.Handled = true;
            _zoom = 1.0;
            Opacity = 1.0;
            ApplyZoom(anchorCenter: true);
            ShowHud("100%");
        }
        else if (mods == ModifierKeys.None && key == Key.H)
        {
            e.Handled = true;
            ToggleBorder();
        }
        else if (mods == ModifierKeys.None && key == Key.M)
        {
            e.Handled = true;
            ToggleCollapseToIcon();
        }
    }

    private async Task ExtractOcrTextAsync()
    {
        ShowHud("正在识别文字…");
        var res = await NativeWinRtOcr.RecognizeAsync(_source);
        if (res.IsEmpty)
        {
            ShowHud("未识别到文字");
            return;
        }
        _copyOcrToClipboard(res.FullText);
        ShowHud($"OCR 已复制 ({res.Lines.Count} 行)");
    }

    protected override void OnClosed(EventArgs e)
    {
        _hudTimer.Stop();
        PinImage.Source = null;
        CollapsedThumb.Source = null;
        _onClosedCallback(this);
        base.OnClosed(e);
    }

    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
