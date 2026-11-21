using System.IO;
using System.Windows;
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
            _activeOverlay.Activate();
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
                (bmp, x, y) => CreatePin(bmp, x, y),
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

    public void PinFromClipboard()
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

        if (img == null) return;
        img.Freeze();
        var (cx, cy) = ScreenCapture.GetCursorPosition();
        var work = SystemParameters.WorkArea;
        CreatePin(img, Math.Clamp(cx * 0.8, work.Left + 20, work.Right - 200), Math.Clamp(cy * 0.8, work.Top + 20, work.Bottom - 200));
    }

    public PinImageWindow CreatePin(BitmapSource source, double leftDip, double topDip)
    {
        var pin = new PinImageWindow(source, leftDip, topDip, CopyBitmap, OnPinClosed, CloseAllPins);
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
            Clipboard.SetImage(source);
            if (_clipboard != null)
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                _clipboard.Store.Add(new ClipboardCapture(
                    ClipboardEntryKind.Image,
                    ImageBytes: ms.ToArray(),
                    ImageWidth: source.PixelWidth,
                    ImageHeight: source.PixelHeight,
                    SourceApp: "QBox 截图"));
            }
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
