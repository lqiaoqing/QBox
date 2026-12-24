using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Media.Imaging;
using QBox.Core.Capture;
using QBox.Windows.Capture;

namespace QBox.Desktop.Capture;

internal sealed partial class CaptureService
{
    private NativeCanvas? _native;
    private int _quickOcrGeneration;
    internal CaptureRegionHistory Regions => _regionHistory;
    internal CapturedScreen? LoadSnapshot(CaptureHistoryEntry entry) => TryLoadHistoryScreen(entry);
    internal void LogNative(Exception error) => _log(error);
    internal void TranslateRecognition(string text) => _openTranslate?.Invoke(text);
    internal void NoteRecognition(string text) => _saveToNotes?.Invoke(text, "来自截图 OCR", null);

    private bool TryStartNative(CaptureHistoryEntry[] entries, int index)
    {
        NativeCanvas? window = null;
        try
        {
            System.Windows.Forms.Integration.WindowsFormsHost.EnableWindowsFormsInterop();
            window = new NativeCanvas(true) { TopMost = true, Text = "QBox 截图" };
            _native = window;
            window.OpenDesktop(SystemInformation.VirtualScreen);
            window.Connect(this, entries);
            if (index >= 0 && !window.SwitchHistory(index)) throw new InvalidOperationException("无法加载截图快照");
            window.FormClosed += (_, _) =>
            {
                if (_native != window) return;
                _native = null;
                OverlayStateChanged?.Invoke();
                ScheduleReclaimLargeCaptureBuffers();
            };
            window.Show();
            OverlayStateChanged?.Invoke();
            window.FocusCapture();
            window.Update();
            CaptureRendered?.Invoke();
            return true;
        }
        catch (Exception error)
        {
            _native = null;
            window?.Dispose();
            OverlayStateChanged?.Invoke();
            _log(error);
            return false;
        }
    }

    internal async void FinishNative(NativeCanvas.ActionKind kind, BitmapSource image, CaptureRect rect,
        CapturedScreen? snapshot, double scale, Point origin, CaptureOcrResult? result)
    {
        try
        {
            if (kind == NativeCanvas.ActionKind.Save)
            {
                while (true)
                {
                    var saveResult = SaveBitmapWithResult(image);
                    if (saveResult.Status == CaptureSaveStatus.Saved) break;
                    if (saveResult.Status == CaptureSaveStatus.Cancelled) return;
                    // 画布已关闭，失败时提供重试另存为入口以保留当前已截取的图像。
                    var retry = System.Windows.MessageBox.Show(
                        $"保存失败：{saveResult.ErrorMessage}\n是否重新选择位置另存为？",
                        "QBox 截图",
                        System.Windows.MessageBoxButton.YesNo,
                        System.Windows.MessageBoxImage.Warning);
                    if (retry != System.Windows.MessageBoxResult.Yes) return;
                }
            }
            if (snapshot != null) RecordCaptureHistory(snapshot, rect, image, null);
            switch (kind)
            {
                case NativeCanvas.ActionKind.Pin:
                    CreatePin(image, (origin.X + rect.X) * scale, (origin.Y + rect.Y) * scale,
                        rect.Width * scale, rect.Height * scale);
                    break;
                case NativeCanvas.ActionKind.Copy: CopyBitmap(image); break;
                case NativeCanvas.ActionKind.Quick when !_preferOpenOcrPanelOnShiftC:
                    var startSeq = QBox.Windows.Clipboard.NativeClipboard.GetSequenceNumber();
                    var generation = System.Threading.Interlocked.Increment(ref _quickOcrGeneration);
                    var recognized = await NativeWinRtOcr.RecognizeAsync(image);
                    // 仅允许最新一次快速识字结果响应，避免逆序返回覆盖剪贴板。
                    if (_disposed || generation != _quickOcrGeneration || recognized.IsEmpty) break;
                    var writeStatus = CopyOcrTextGuarded(recognized.FullText, startSeq);
                    if (writeStatus != QBox.Windows.Clipboard.ClipboardWriteStatus.Written)
                    {
                        var notice = writeStatus == QBox.Windows.Clipboard.ClipboardWriteStatus.SkippedConflict
                            ? "剪贴板已变化，未自动覆盖，请手动复制"
                            : "剪贴板正忙，未自动复制，请手动复制";
                        OpenOcrWorkbench(image, recognized, autoCopyWhenReady: false, initialStatusNotice: notice);
                    }
                    break;
                case NativeCanvas.ActionKind.Quick or NativeCanvas.ActionKind.Panel:
                    OpenOcrWorkbench(image, result, autoCopyWhenReady: result == null);
                    break;
            }
        }
        catch (Exception error) { _log(error); }
    }
}

internal sealed partial class NativeCanvas
{
    internal enum ActionKind { Copy, Pin, Save, Quick, Panel }
    private CaptureService? service;
    private CaptureHistoryEntry[] history = [];
    private int historyIndex = -1, reuseIndex = -1;
    private Surface? live;
    private Bitmap? pointer;
    private Point pointerAt;
    private bool showPointer;

    internal void FocusCapture()
    {
        if (ocrPanel != null) { ocrPanel.Activate(); return; }
        CaptureOverlayWindow.FocusCaptureHandle(Handle);
        Activate();
        if (editor != null) editor.Focus(); else Focus();
    }

    internal void Connect(CaptureService owner, CaptureHistoryEntry[] entries)
    {
        service = owner;
        history = entries;
        RefreshRegion(null);
    }

    private void ReleaseSession()
    {
        CloseRecognition();
        live?.Dispose();
        live = null;
        pointer?.Dispose();
        pointer = null;
        showPointer = false;
        historyIndex = reuseIndex = -1;
        history = [];
        service = null;
    }

    private void CapturePointer(Rectangle b)
    {
        if (ScreenCapture.TryCaptureCursor(b.Left, b.Top, b.Width, b.Height) is not { } cur) return;
        pointerAt = new Point(cur.X, cur.Y);
        pointer = new Bitmap(cur.Width, cur.Height, PixelFormat.Format32bppArgb);
        var bits = pointer.LockBits(new Rectangle(Point.Empty, pointer.Size), ImageLockMode.WriteOnly, pointer.PixelFormat);
        try { Marshal.Copy(cur.BgraPixels, 0, bits.Scan0, cur.BgraPixels.Length); }
        finally { pointer.UnlockBits(bits); }
    }

    private void DrawPointer(Graphics g, bool export)
    {
        if (!showPointer || pointer == null || historyIndex >= 0) return;
        var at = pointerAt;
        if (export) at = Local(at);
        g.DrawImageUnscaled(pointer, at);
    }

    internal bool SwitchHistory(int index)
    {
        if (index == historyIndex || index < -1 || index >= history.Length) return false;
        if (index < 0)
        {
            source!.Dispose();
            source = live!;
            live = null;
            historyIndex = -1;
            Reselect(cursor);
            return true;
        }
        var entry = history[index];
        if (service?.LoadSnapshot(entry) is not { } image) return false;
        // 旧屏幕尺寸可能与当前拓扑不同，按物理像素放置，不拉伸原图。
        var next = new Surface(Frame.Width, Frame.Height);
        try
        {
            if (image.Width == next.Width && image.Height == next.Height) next.Load(image.BgraPixels);
            else
            {
                using var old = new Surface(image.Width, image.Height);
                old.Load(image.BgraPixels);
                using var crop = old.Crop(new Rectangle(0, 0, Math.Min(next.Width, image.Width), Math.Min(next.Height, image.Height)));
                using var g = next.Draw();
                g.Clear(Color.Black);
                g.DrawImageUnscaled(crop, 0, 0);
            }
        }
        catch { next.Dispose(); throw; }
        if (historyIndex < 0) live = source; else source!.Dispose();
        source = next;
        historyIndex = index;
        var rect = image.Width == entry.ScreenWidth && image.Height == entry.ScreenHeight ? entry.Selection :
            new CaptureRect(0, 0, image.Width, image.Height);
        SelectArea(rect, true);
        return true;
    }

    internal BitmapSource FreezeResult()
    {
        using var bitmap = RenderResult();
        var bits = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            var image = BitmapSource.Create(bitmap.Width, bitmap.Height, 96, 96,
                System.Windows.Media.PixelFormats.Bgr32, null, bits.Scan0, checked(bits.Stride * bitmap.Height), bits.Stride);
            image.Freeze();
            return image;
        }
        finally { bitmap.UnlockBits(bits); }
    }

    private void Complete(ActionKind kind)
    {
        if (service is not { } owner || selection.IsEmpty) return;
        EndText(true);
        try
        {
            var image = kind == ActionKind.Panel && ocrImage != null ? ocrImage : FreezeResult();
            var rect = new CaptureRect(selection.X, selection.Y, selection.Width, selection.Height);
            owner.Regions.Record(rect);
            // 取消、悬停和交互识字均不生成整屏托管副本，完成输出时才交给历史队列。
            var snapshot = historyIndex >= 0 ? null : new CapturedScreen(desktop.X, desktop.Y,
                Frame.Width, Frame.Height, source!.Snapshot(), null, []);
            double scale = 96.0 / DeviceDpi;
            var result = ocrResult;
            Close();
            owner.FinishNative(kind, image, rect, snapshot, scale, new Point(desktop.X, desktop.Y), result);
        }
        catch (Exception error) { owner.LogNative(error); }
    }
}
