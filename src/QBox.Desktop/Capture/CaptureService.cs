using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using QBox.Core.Capture;
using QBox.Core.Clipboard;
using QBox.Windows.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 统一协调全屏截图会话、置顶贴图生命周期、剪贴板联动及工作台状态同步。
/// </summary>
internal sealed class CaptureService : IDisposable
{
    private readonly ClipboardService? _clipboard;
    private readonly Func<string?> _getSaveDirectory;
    private readonly Action<Exception> _log;
    private readonly CaptureRegionHistory _regionHistory = new();
    private readonly List<PinImageWindow> _pins = [];
    private CaptureOverlayWindow? _activeOverlay;

    public event Action? PinsChanged;

    public CaptureService(ClipboardService? clipboard, Func<string?> getSaveDirectory, Action<Exception> log)
    {
        _clipboard = clipboard;
        _getSaveDirectory = getSaveDirectory;
        _log = log;
    }

    public IReadOnlyList<PinImageWindow> ActivePins => _pins;
    public bool HasActiveOverlay => _activeOverlay != null;

    public void StartCapture()
    {
        if (_activeOverlay != null)
        {
            _activeOverlay.ForceForegroundFocus();
            return;
        }
        try
        {
            var (cx, cy) = ScreenCapture.GetCursorPosition();
            NativeUiaSession.WarmupAtPoint(cx, cy);
            var screen = ScreenCapture.CaptureAllScreens();
            var overlay = new CaptureOverlayWindow(
                screen,
                _regionHistory,
                CopyBitmap,
                CopyColorText,
                (bmp, x, y, w, h) => CreatePin(bmp, x, y, w, h),
                SaveBitmap);
            _activeOverlay = overlay;
            overlay.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activeOverlay, overlay)) _activeOverlay = null;
                GC.Collect(1, GCCollectionMode.Optimized, blocking: false);
            };
            overlay.Show();
        }
        catch (Exception error)
        {
            _activeOverlay = null;
            _log(error);
        }
    }

    public bool PinFromClipboard()
    {
        BitmapSource? img = null;
        try
        {
            if (Clipboard.ContainsImage())
                img = Clipboard.GetImage();
        }
        catch (Exception error) { _log(error); }

        if (img == null && _clipboard != null)
        {
            var latestImage = _clipboard.Query(null, ClipboardFilterKind.Image, 1).FirstOrDefault();
            if (latestImage != null) img = _clipboard.LoadFullImage(latestImage) as BitmapSource;
        }

        if (img == null) return false;
        img.Freeze();
        var (cx, cy) = ScreenCapture.GetCursorPosition();
        var work = SystemParameters.WorkArea;
        var left = Math.Clamp(cx * 0.8, work.Left + 24, Math.Max(work.Left + 24, work.Right - 240));
        var top = Math.Clamp(cy * 0.8, work.Top + 24, Math.Max(work.Top + 24, work.Bottom - 240));
        CreatePin(img, left, top, null, null);
        return true;
    }

    public PinImageWindow CreatePin(BitmapSource source, double leftDip, double topDip, double? widthDip = null, double? heightDip = null)
    {
        var pin = new PinImageWindow(source, leftDip, topDip, widthDip, heightDip, CopyBitmap, OnPinClosed, CloseAllPins);
        _pins.Add(pin);
        pin.Show();
        PinsChanged?.Invoke();
        return pin;
    }

    public void CloseAllPins()
    {
        foreach (var pin in _pins.ToArray())
            pin.Close();
    }

    private void OnPinClosed(PinImageWindow pin)
    {
        if (_pins.Remove(pin))
            PinsChanged?.Invoke();
    }

    private void CopyBitmap(BitmapSource source)
    {
        try
        {
            // RenderTargetBitmap 默认 Pbgra32，转为标准 Bgra32 确保所有第三方软件粘贴无透明通道伪影。
            BitmapSource normalized = source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            if (!normalized.IsFrozen) normalized.Freeze();

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(normalized));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            var pngBytes = ms.ToArray();

            var published = _clipboard?.PublishCapturedImage(pngBytes, normalized.PixelWidth, normalized.PixelHeight) ?? false;
            if (!published)
                Clipboard.SetImage(normalized);
        }
        catch (Exception error)
        {
            _log(error);
        }
    }

    private void CopyColorText(string colorText)
    {
        try
        {
            var published = _clipboard?.PublishCapturedText(colorText, "QBox 取色") ?? false;
            if (!published)
                Clipboard.SetText(colorText);
        }
        catch (Exception error)
        {
            _log(error);
        }
    }

    private void SaveBitmap(BitmapSource source)
    {
        try
        {
            var initialDir = _getSaveDirectory();
            if (string.IsNullOrWhiteSpace(initialDir))
                initialDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "QBox");
            Directory.CreateDirectory(initialDir);

            var picker = new SaveFileDialog
            {
                Title = "保存截图",
                Filter = "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg)|*.jpg",
                DefaultExt = ".png",
                InitialDirectory = initialDir,
                FileName = $"QBox-Capture-{DateTime.Now:yyyyMMdd-HHmmss}.png"
            };
            if (picker.ShowDialog() != true) return;
            BitmapEncoder encoder = Path.GetExtension(picker.FileName).Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                ? new JpegBitmapEncoder { QualityLevel = 95 }
                : new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var fs = File.Create(picker.FileName);
            encoder.Save(fs);
        }
        catch (Exception error)
        {
            _log(error);
        }
    }

    public void Dispose()
    {
        _activeOverlay?.Close();
        _activeOverlay = null;
        CloseAllPins();
    }
}
