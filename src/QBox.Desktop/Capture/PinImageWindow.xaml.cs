using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
    private double _expandedWidth;
    private double _expandedHeight;
    private MenuItem? _collapseMenuItem;
    private EventHandler? _boundsAnimHandler;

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
        CollapsedThumb.Source = source;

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
    /// 在完整贴图与 64×64 桌面右侧收纳小图标之间平滑过渡切换；展开时统一在桌面工作区居中显示。
    /// </summary>
    public void ToggleCollapseToIcon()
    {
        if (!_isCollapsed)
        {
            _expandedWidth = Width;
            _expandedHeight = Height;
            _isCollapsed = true;
            CollapseBtn.Visibility = Visibility.Collapsed;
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
            var work = SystemParameters.WorkArea;
            var targetLeft = work.Left + Math.Max(0, (work.Width - targetW) / 2.0);
            var targetTop = work.Top + Math.Max(0, (work.Height - targetH) / 2.0);

            if (_collapseMenuItem != null) _collapseMenuItem.Header = "收纳为小图标 (M)";
            _onCollapseChanged?.Invoke(this);
            Activate();
            AnimateBoundsTo(targetLeft, targetTop, targetW, targetH, () => ShowHud("已居中展开"));
        }
    }

    /// <summary>
    /// 由 CaptureService 调用：平滑滑行到桌面右侧垂直居中列对应槽位并切换为精致小图标。
    /// </summary>
    internal void AnimateToCollapsedSlot(double targetLeft, double targetTop, double iconSize = 64.0)
    {
        if (!_isCollapsed) return;
        AnimateBoundsTo(targetLeft, targetTop, iconSize, iconSize, () =>
        {
            if (!_isCollapsed) return;
            PinImage.Visibility = Visibility.Collapsed;
            CollapsedBadge.Visibility = Visibility.Visible;
            FrameBorder.BorderThickness = new Thickness(0);
            FrameBorder.CornerRadius = new CornerRadius(0);
            FrameBorder.Background = Brushes.Transparent;
        });
    }

    private void AnimateBoundsTo(double targetLeft, double targetTop, double targetWidth, double targetHeight, Action? onCompleted = null)
    {
        StopBoundsAnimation();
        var startLeft = Left;
        var startTop = Top;
        var startWidth = Width;
        var startHeight = Height;
        var startTicks = Environment.TickCount64;
        const double durationMs = 210.0;

        _boundsAnimHandler = (_, _) =>
        {
            var elapsed = Environment.TickCount64 - startTicks;
            var t = Math.Clamp(elapsed / durationMs, 0.0, 1.0);
            var ease = 1.0 - Math.Pow(1.0 - t, 3.0);

            Left = startLeft + (targetLeft - startLeft) * ease;
            Top = startTop + (targetTop - startTop) * ease;
            Width = Math.Max(24, startWidth + (targetWidth - startWidth) * ease);
            Height = Math.Max(24, startHeight + (targetHeight - startHeight) * ease);

            if (t >= 1.0)
            {
                StopBoundsAnimation();
                Left = targetLeft;
                Top = targetTop;
                Width = targetWidth;
                Height = targetHeight;
                onCompleted?.Invoke();
            }
        };
        CompositionTarget.Rendering += _boundsAnimHandler;
    }

    private void StopBoundsAnimation()
    {
        if (_boundsAnimHandler != null)
        {
            CompositionTarget.Rendering -= _boundsAnimHandler;
            _boundsAnimHandler = null;
        }
    }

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
        if (anchorCenter && IsLoaded)
        {
            var cx = Left + Width / 2.0;
            var cy = Top + Height / 2.0;
            Left = cx - nextW / 2.0;
            Top = cy - nextH / 2.0;
        }
        Width = nextW;
        Height = nextH;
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
        var factor = e.Delta > 0 ? 1.1 : 1.0 / 1.1;
        _zoom = Math.Clamp(_zoom * factor, 0.2, 5.0);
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
        StopBoundsAnimation();
        _hudTimer.Stop();
        _onClosedCallback(this);
        base.OnClosed(e);
    }
}
