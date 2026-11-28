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
    private double _zoom = 1.0;
    private double _baseWidthDip;
    private double _baseHeightDip;
    private bool _showBorder = true;
    private bool _isCollapsed;
    private double _expandedLeft;
    private double _expandedTop;
    private double _expandedWidth;
    private double _expandedHeight;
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
        double leftDip,
        double topDip,
        double? initialWidthDip,
        double? initialHeightDip,
        Action<BitmapSource> copyToClipboard,
        Action<string> copyOcrToClipboard,
        Action<BitmapSource> openOcrPanel,
        Action<PinImageWindow> onClosedCallback,
        Action closeAllPins,
        Action<PinImageWindow>? onCollapseChanged = null)
    {
        _source = source;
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

        _baseWidthDip = Math.Max(24, initialWidthDip ?? source.PixelWidth);
        _baseHeightDip = Math.Max(24, initialHeightDip ?? source.PixelHeight);
        var borderPad = _showBorder ? 4.0 : 0.0;
        Width = _baseWidthDip + borderPad;
        Height = _baseHeightDip + borderPad;
        // 原位贴图：直接贴在截图选区对应的虚拟桌面 DIP 坐标（扣除 2px 外框偏移），兼容多显示器。
        Left = leftDip - (_showBorder ? 2.0 : 0.0);
        Top = topDip - (_showBorder ? 2.0 : 0.0);

        Loaded += (_, _) =>
        {
            if (initialWidthDip == null || initialHeightDip == null)
            {
                var ps = PresentationSource.FromVisual(this);
                var scaleX = ps?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
                var scaleY = ps?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;
                _baseWidthDip = Math.Max(24, source.PixelWidth * scaleX);
                _baseHeightDip = Math.Max(24, source.PixelHeight * scaleY);
                ApplyZoom(anchorCenter: false);
            }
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
        else CollapsedBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB));
    }

    private void OnWindowMouseLeave(object sender, MouseEventArgs e)
    {
        CollapseBtn.Visibility = Visibility.Collapsed;
        if (_isCollapsed) CollapsedBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));
    }

    /// <summary>
    /// 在完整贴图与 56×56 桌面右侧收纳小图标之间零延迟切换；展开时严格还原到收纳前的原位置与原大小。
    /// </summary>
    public void ToggleCollapseToIcon()
    {
        if (!_isCollapsed)
        {
            _expandedLeft = Left;
            _expandedTop = Top;
            _expandedWidth = Width;
            _expandedHeight = Height;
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
            FrameBorder.BorderThickness = _showBorder ? new Thickness(2) : new Thickness(0);
            FrameBorder.Background = Brushes.White;

            var borderPad = _showBorder ? 4.0 : 0.0;
            var targetW = _expandedWidth >= 24 ? _expandedWidth : Math.Max(28, _baseWidthDip * _zoom + borderPad);
            var targetH = _expandedHeight >= 24 ? _expandedHeight : Math.Max(28, _baseHeightDip * _zoom + borderPad);
            var minX = SystemParameters.VirtualScreenLeft;
            var minY = SystemParameters.VirtualScreenTop;
            var maxX = minX + SystemParameters.VirtualScreenWidth - targetW;
            var maxY = minY + SystemParameters.VirtualScreenHeight - targetH;
            var targetLeft = Math.Clamp(_expandedLeft, minX, Math.Max(minX, maxX));
            var targetTop = Math.Clamp(_expandedTop, minY, Math.Max(minY, maxY));

            if (_collapseMenuItem != null) _collapseMenuItem.Header = "收纳为小图标 (M)";
            SetBoundsAtomic(targetLeft, targetTop, targetW, targetH);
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
        SetBoundsAtomic(targetLeft, targetTop, iconSize, iconSize);
    }

    private void SetBoundsAtomic(double leftDip, double topDip, double widthDip, double heightDip)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var ps = PresentationSource.FromVisual(this);
        if (hwnd != 0 && ps?.CompositionTarget != null)
        {
            var m = ps.CompositionTarget.TransformToDevice;
            var px = (int)Math.Round(leftDip * m.M11);
            var py = (int)Math.Round(topDip * m.M22);
            var pw = Math.Max(24, (int)Math.Round(widthDip * m.M11));
            var ph = Math.Max(24, (int)Math.Round(heightDip * m.M22));
            SetWindowPos(hwnd, 0, px, py, pw, ph, 0x0014); // SWP_NOZORDER | SWP_NOACTIVATE
            return;
        }
        Left = leftDip;
        Top = topDip;
        Width = widthDip;
        Height = heightDip;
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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private void ToggleBorder()
    {
        if (_isCollapsed) return;
        _showBorder = !_showBorder;
        FrameBorder.BorderThickness = _showBorder ? new Thickness(2) : new Thickness(0);
        ApplyZoom(anchorCenter: true);
    }

    private void ApplyZoom(bool anchorCenter = true)
    {
        var borderPad = _showBorder ? 4.0 : 0.0;
        var nextW = Math.Max(28, _baseWidthDip * _zoom + borderPad);
        var nextH = Math.Max(28, _baseHeightDip * _zoom + borderPad);
        var nextL = Left;
        var nextT = Top;
        if (anchorCenter && IsLoaded)
        {
            var cx = Left + Width / 2.0;
            var cy = Top + Height / 2.0;
            nextL = cx - nextW / 2.0;
            nextT = cy - nextH / 2.0;
        }
        SetBoundsAtomic(nextL, nextT, nextW, nextH);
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
            Filter = "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg)|*.jpg",
            DefaultExt = ".png",
            FileName = $"QBox-Pin-{DateTime.Now:yyyyMMdd-HHmmss}.png"
        };
        if (picker.ShowDialog(this) != true) return;
        BitmapEncoder encoder = Path.GetExtension(picker.FileName).Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            ? new JpegBitmapEncoder { QualityLevel = 95 }
            : new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(_source));
        using var fs = File.Create(picker.FileName);
        encoder.Save(fs);
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        var startLeft = Left;
        var startTop = Top;
        try { DragMove(); }
        catch (InvalidOperationException) { }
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
        var borderPad = _showBorder ? 4.0 : 0.0;
        var work = SystemParameters.WorkArea;
        var maxScaleW = Math.Max(1.0, (work.Width * 0.96 - borderPad) / Math.Max(1.0, _baseWidthDip));
        var maxScaleH = Math.Max(1.0, (work.Height * 0.96 - borderPad) / Math.Max(1.0, _baseHeightDip));
        var maxZoom = Math.Min(5.0, Math.Min(maxScaleW, maxScaleH));

        var factor = e.Delta > 0 ? 1.1 : 1.0 / 1.1;
        _zoom = Math.Clamp(_zoom * factor, 0.2, maxZoom);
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
}
