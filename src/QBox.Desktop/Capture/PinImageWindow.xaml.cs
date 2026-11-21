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
    private readonly Action<PinImageWindow> _onClosedCallback;
    private readonly Action _closeAllPins;
    private readonly DispatcherTimer _hudTimer;
    private double _zoom = 1.0;
    private double _baseWidthDip;
    private double _baseHeightDip;

    public string PinId { get; } = Guid.NewGuid().ToString("N");
    public int PixelWidth => _source.PixelWidth;
    public int PixelHeight => _source.PixelHeight;
    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.Now;
    public BitmapSource SourceBitmap => _source;
    public string SummaryText => $"贴图 · {PixelWidth} × {PixelHeight} · {(int)Math.Round(_zoom * 100)}%";

    internal PinImageWindow(
        BitmapSource source,
        double leftDip,
        double topDip,
        Action<BitmapSource> copyToClipboard,
        Action<PinImageWindow> onClosedCallback,
        Action closeAllPins)
    {
        _source = source;
        _copyToClipboard = copyToClipboard;
        _onClosedCallback = onClosedCallback;
        _closeAllPins = closeAllPins;

        InitializeComponent();
        PinImage.Source = source;

        _hudTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(900)
        };
        _hudTimer.Tick += (_, _) => { _hudTimer.Stop(); HudBadge.Visibility = Visibility.Collapsed; };

        Loaded += (_, _) =>
        {
            var ps = PresentationSource.FromVisual(this);
            var scaleX = ps?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
            var scaleY = ps?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;
            _baseWidthDip = Math.Max(24, source.PixelWidth * scaleX);
            _baseHeightDip = Math.Max(24, source.PixelHeight * scaleY);
            ApplyZoom();
        };

        var work = SystemParameters.WorkArea;
        _baseWidthDip = Math.Max(24, source.PixelWidth);
        _baseHeightDip = Math.Max(24, source.PixelHeight);
        Width = _baseWidthDip + 3;
        Height = _baseHeightDip + 3;
        Left = Math.Clamp(leftDip, work.Left, Math.Max(work.Left, work.Right - 40));
        Top = Math.Clamp(topDip, work.Top, Math.Max(work.Top, work.Bottom - 40));

        SetupContextMenu();
    }

    public void FocusAndReveal()
    {
        if (!IsVisible) Show();
        WindowState = WindowState.Normal;
        Activate();
        ShowHud($"{(int)Math.Round(_zoom * 100)}%");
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
        Add("复制图片 (Ctrl+C)", () => _copyToClipboard(_source));
        Add("另存为… (Ctrl+S)", SaveImageAs);
        menu.Items.Add(new Separator());
        Add("重置 100% 大小", () => { _zoom = 1.0; ApplyZoom(); ShowHud("100%"); });
        Add("切换置顶", () => { Topmost = !Topmost; ShowHud(Topmost ? "已置顶" : "取消置顶"); });
        menu.Items.Add(new Separator());
        Add("关闭当前贴图 (Esc)", Close);
        Add("关闭全部贴图", _closeAllPins);
        ContextMenu = menu;
    }

    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // 右键菜单弹出前无需额外动作，保留挂接点。
    }

    private void ApplyZoom()
    {
        Width = Math.Max(28, _baseWidthDip * _zoom + 3);
        Height = Math.Max(28, _baseHeightDip * _zoom + 3);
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
        try { DragMove(); }
        catch (InvalidOperationException) { }
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) Close();
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle) Close();
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            Opacity = Math.Clamp(Opacity + (e.Delta > 0 ? 0.1 : -0.1), 0.2, 1.0);
            ShowHud($"透明度 {(int)Math.Round(Opacity * 100)}%");
            e.Handled = true;
            return;
        }
        var factor = e.Delta > 0 ? 1.1 : 1.0 / 1.1;
        _zoom = Math.Clamp(_zoom * factor, 0.2, 5.0);
        ApplyZoom();
        ShowHud($"{(int)Math.Round(_zoom * 100)}%");
        e.Handled = true;
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.C)
        {
            e.Handled = true;
            _copyToClipboard(_source);
            ShowHud("已复制");
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.S)
        {
            e.Handled = true;
            SaveImageAs();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _hudTimer.Stop();
        _onClosedCallback(this);
        base.OnClosed(e);
    }
}
