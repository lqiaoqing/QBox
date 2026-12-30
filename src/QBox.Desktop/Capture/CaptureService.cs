using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using QBox.Core.Capture;
using QBox.Core.Clipboard;
using QBox.Windows.Capture;
using QBox.Windows.Clipboard;

namespace QBox.Desktop.Capture;

/// <summary>
/// 统一协调全屏截图会话、置顶贴图生命周期、离线 OCR、截图历史快照及工作台状态同步。
/// </summary>
internal sealed partial class CaptureService : IDisposable
{
    private readonly ClipboardService? _clipboard;
    private readonly Func<string?> _getSaveDirectory;
    private readonly Action<Exception> _log;
    private readonly Action<string>? _openTranslate;
    private readonly Func<string?, string, byte[]?, bool>? _saveToNotes;
    private readonly Action<bool>? _onEnhancedEngineChanged;
    private readonly CaptureRegionHistory _regionHistory = new();
    private readonly CaptureHistoryStore _historyStore;
    private readonly Lock _historyGate = new();
    private readonly SemaphoreSlim _historySlots = new(2);
    private Task _historyTail = Task.CompletedTask;
    private int _historyGeneration;
    private bool _disposed;
    // 仅同一张冻结的成品图复用编码，位图释放后不持有历史 PNG 缓冲。
    private readonly ConditionalWeakTable<BitmapSource, Lazy<byte[]>> _encoded = new();
    private readonly List<PinImageWindow> _pins = [];
    private CaptureOverlayWindow? _activeOverlay;
    private bool _preferOpenOcrPanelOnShiftC = true;
    private CancellationTokenSource? _reclaimCts;

    public event Action? PinsChanged;
    public event Action? HistoryChanged;
    public event Action? CaptureRendered;
    public event Action? CaptureSessionEnded;
    /// <summary>原生或 WPF 截图覆盖层出现/关闭时触发，用于同步轮盘暂停原因。</summary>
    public event Action? OverlayStateChanged;

    public CaptureService(
        ClipboardService? clipboard,
        Func<string?> getSaveDirectory,
        Action<Exception> log,
        int historyMaxEntries,
        string? stateDirectory = null,
        Action<string>? openTranslate = null,
        Action<bool>? onEnhancedEngineChanged = null,
        Func<string?, string, byte[]?, bool>? saveToNotes = null)
    {
        _clipboard = clipboard;
        _getSaveDirectory = getSaveDirectory;
        _log = log;
        _openTranslate = openTranslate;
        _onEnhancedEngineChanged = onEnhancedEngineChanged;
        _saveToNotes = saveToNotes;
        var baseDir = string.IsNullOrWhiteSpace(stateDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QBox")
            : stateDirectory;
        _historyStore = new CaptureHistoryStore(Path.Combine(baseDir, "capture-history"), historyMaxEntries);
    }

    public IReadOnlyList<PinImageWindow> ActivePins => _pins;
    public CaptureHistoryStore HistoryStore => _historyStore;
    public bool HasActiveOverlay => _activeOverlay != null || _native != null;

    public void StartCapture(string? initialHistoryId = null)
    {
        if (_native != null) { _native.FocusCapture(); return; }
        if (_activeOverlay != null)
        {
            _activeOverlay.ForceForegroundFocus();
            return;
        }
        try
        {
            var history = _historyStore.Entries.ToArray();
            var initialHistoryIndex = initialHistoryId == null ? -1 : Array.FindIndex(history, item => item.Id == initialHistoryId);
            if (initialHistoryId != null && initialHistoryIndex < 0) return;
            var (cx, cy) = ScreenCapture.GetCursorPosition();
            NativeUiaSession.WarmupAtPoint(cx, cy);
            // 保留旧画布用于兼容性排查；原生初始化失败也自动回退。
            if (Environment.GetEnvironmentVariable("QBOX_NATIVE_CAPTURE") != "0" &&
                TryStartNative(history, initialHistoryIndex)) return;
            var screen = ScreenCapture.CaptureAllScreens();
            var overlay = new CaptureOverlayWindow(
                screen,
                _regionHistory,
                history,
                TryLoadHistoryScreen,
                RecordCaptureHistory,
                CopyBitmap,
                CopyColorText,
                CopyOcrText,
                _openTranslate,
                text => _saveToNotes?.Invoke(text, "来自截图 OCR", null),
                (bmp, res) => OpenOcrWorkbench(bmp, res, autoCopyWhenReady: res == null),
                () => _preferOpenOcrPanelOnShiftC,
                (bmp, xPx, yPx) => CreatePin(bmp, xPx, yPx),
                SaveBitmap,
                initialHistoryIndex);
            _activeOverlay = overlay;
            overlay.ContentRendered += (_, _) =>
            {
                if (ReferenceEquals(_activeOverlay, overlay)) CaptureRendered?.Invoke();
            };
            overlay.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activeOverlay, overlay)) _activeOverlay = null;
                OverlayStateChanged?.Invoke();
                ScheduleReclaimLargeCaptureBuffers();
            };
            overlay.Show();
            OverlayStateChanged?.Invoke();
        }
        catch (Exception error)
        {
            _activeOverlay = null;
            OverlayStateChanged?.Invoke();
            _log(error);
        }
    }

    public void OpenOcrWorkbench(BitmapSource source, CaptureOcrResult? precomputed = null, bool autoCopyWhenReady = false,
        string? initialStatusNotice = null)
    {
        _ = Application.Current.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                // 立即弹出排版面板展示原图并后台异步执行 OCR，消除 Shift+C 弹出延迟
                var win = new OcrWorkbenchWindow(
                    source,
                    precomputed,
                    CopyOcrTextGuarded,
                    CopyBitmap,
                    _openTranslate,
                    _preferOpenOcrPanelOnShiftC,
                    prefer => _preferOpenOcrPanelOnShiftC = prefer,
                    autoCopyWhenReady,
                    _onEnhancedEngineChanged,
                    initialStatusNotice,
                    _saveToNotes == null
                        ? null
                        : (text, imageBytes) =>
                        {
                            try { return _saveToNotes(text, "来自截图 OCR", imageBytes); }
                            catch (Exception ex) { _log(ex); return false; }
                        });
                win.Show();
                win.Activate();
            }
            catch (Exception error)
            {
                _log(error);
            }
        });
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
        var work = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(cx, cy)).WorkingArea;
        var maxZoomW = Math.Max(0.2, (work.Width * 0.90) / Math.Max(1, img.PixelWidth));
        var maxZoomH = Math.Max(0.2, (work.Height * 0.90) / Math.Max(1, img.PixelHeight));
        var initialZoom = Math.Min(1.0, Math.Min(maxZoomW, maxZoomH));
        var estW = (int)Math.Round(img.PixelWidth * initialZoom);
        var estH = (int)Math.Round(img.PixelHeight * initialZoom);
        var leftPx = Math.Clamp(cx, work.Left + 24, Math.Max(work.Left + 24, work.Right - Math.Min(estW, work.Width - 48) - 24));
        var topPx = Math.Clamp(cy, work.Top + 24, Math.Max(work.Top + 24, work.Bottom - Math.Min(estH, work.Height - 48) - 24));
        CreatePin(img, leftPx, topPx, initialZoom);
        return true;
    }

    public PinImageWindow CreatePin(BitmapSource source, int anchorLeftPx, int anchorTopPx, double initialZoom = 1.0)
    {
        var pin = new PinImageWindow(source, anchorLeftPx, anchorTopPx, initialZoom, CopyBitmap, CopyOcrText, s => OpenOcrWorkbench(s), OnPinClosed, CloseAllPins, OnPinCollapseChanged);
        _pins.Add(pin);
        pin.Show();
        PinsChanged?.Invoke();
        return pin;
    }

    public void CollapseAllPins()
    {
        foreach (var pin in _pins.ToArray())
            pin.CollapseToIcon();
    }

    public void CloseAllPins()
    {
        foreach (var pin in _pins.ToArray())
            pin.Close();
    }

    private void OnPinCollapseChanged(PinImageWindow _)
    {
        ArrangeCollapsedPins();
        PinsChanged?.Invoke();
    }

    /// <summary>
    /// 将所有已收纳的贴图小图标按顺序从上到下垂直居中排列在桌面右侧边缘；超出单列高度时自动向左分列，避免溢出屏幕或互相重叠。
    /// </summary>
    private void ArrangeCollapsedPins()
    {
        var collapsed = _pins.Where(p => p.IsCollapsed).ToList();
        if (collapsed.Count == 0) return;
        var work = SystemParameters.WorkArea;
        const double iconSize = 56.0;
        const double gap = 8.0;
        var step = iconSize + gap;
        var maxPerCol = Math.Max(1, (int)Math.Floor((work.Height - 40.0) / step));

        for (var i = 0; i < collapsed.Count; i++)
        {
            var col = i / maxPerCol;
            var row = i % maxPerCol;
            var itemsInThisCol = Math.Min(maxPerCol, collapsed.Count - col * maxPerCol);
            var colHeight = itemsInThisCol * iconSize + (itemsInThisCol - 1) * gap;
            var startY = work.Top + Math.Max(8.0, (work.Height - colHeight) / 2.0);
            var targetLeft = Math.Max(work.Left + 8.0, work.Right - iconSize - 12.0 - col * step);
            collapsed[i].SetCollapsedSlot(targetLeft, startY + row * step, iconSize);
        }
    }

    private void OnPinClosed(PinImageWindow pin)
    {
        if (_pins.Remove(pin))
        {
            ArrangeCollapsedPins();
            PinsChanged?.Invoke();
            ScheduleReclaimLargeCaptureBuffers();
        }
    }

    private void ScheduleReclaimLargeCaptureBuffers()
    {
        if (_disposed) return;
        // 必须等 Close() 退栈后再回收，且严禁使用阻塞式 LOH 压缩（blocking: true）：
        // 阻塞 GC 会暂停 UI 线程超过 LowLevelHooksTimeout，导致双击 Ctrl 的 WH_KEYBOARD_LL 钩子被系统静默摘除。
        _reclaimCts?.Cancel();
        _reclaimCts?.Dispose();
        var cts = new CancellationTokenSource();
        _reclaimCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(800, token);
                if (cts.IsCancellationRequested || HasActiveOverlay) return;
                GC.Collect(2, GCCollectionMode.Forced, blocking: false);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Forced, blocking: false);
                CaptureSessionEnded?.Invoke();
            }
            catch (OperationCanceledException) { }
        });
    }

    public void CopyBitmap(BitmapSource source)
    {
        try
        {
            // RenderTargetBitmap 默认 Pbgra32，转为标准 Bgra32 确保所有第三方软件粘贴无透明通道伪影。
            BitmapSource normalized = source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            if (!normalized.IsFrozen) normalized.Freeze();

            // 复制仍在用户操作内完成，避免稍后覆盖用户新复制的内容。直接用当前像素生成 DIB。
            var pngBytes = CropPng(source);
            var published = _clipboard?.PublishCapturedImage(pngBytes, normalized) ?? false;
            if (!published)
                Clipboard.SetImage(normalized);
        }
        catch (Exception error)
        {
            _log(error);
        }
    }

    public void CopyColorText(string colorText)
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

    public void CopyOcrText(string ocrText) => _ = CopyOcrTextGuarded(ocrText, expectedSequence: null);

    /// <summary>
    /// 复制 OCR 文本并返回真实写入状态；受保护检查失败或跳过冲突时严禁走无条件覆盖的备用路径。
    /// </summary>
    public ClipboardWriteStatus CopyOcrTextGuarded(string ocrText, uint? expectedSequence = null)
    {
        if (string.IsNullOrWhiteSpace(ocrText)) return ClipboardWriteStatus.Failed;
        try
        {
            if (_clipboard != null)
                return _clipboard.PublishCapturedTextGuarded(ocrText, "QBox OCR", expectedSequence);
            if (expectedSequence.HasValue && QBox.Windows.Clipboard.NativeClipboard.GetSequenceNumber() != expectedSequence.Value)
                return ClipboardWriteStatus.SkippedConflict;
            Clipboard.SetText(ocrText);
            return ClipboardWriteStatus.Written;
        }
        catch (Exception error)
        {
            _log(error);
            return ClipboardWriteStatus.Failed;
        }
    }

    public void DeleteHistoryEntry(string id)
    {
        lock (_historyGate)
            if (!_historyStore.Delete(id)) return;
        HistoryChanged?.Invoke();
    }

    public void SetHistoryMaxEntries(int maxEntries)
    {
        lock (_historyGate)
        {
            var previousCount = _historyStore.Count;
            _historyStore.SetMaxEntries(maxEntries);
            if (_historyStore.Count == previousCount) return;
        }
        HistoryChanged?.Invoke();
    }

    public void ClearHistory()
    {
        try
        {
            lock (_historyGate)
            {
                _historyStore.Clear();
                // 排队中或正在编码的旧截图不能在清空之后重新出现。
                _historyGeneration++;
            }
            HistoryChanged?.Invoke();
        }
        catch (IOException error) { _log(error); }
    }

    public BitmapSource? LoadHistoryCropBitmap(CaptureHistoryEntry entry, int decodePixelWidth = 0)
    {
        var path = _historyStore.GetCropPath(entry);
        if (!File.Exists(path)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (decodePixelWidth > 0 && entry.Selection.Width > decodePixelWidth)
                bmp.DecodePixelWidth = decodePixelWidth;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception error)
        {
            _log(error);
            return null;
        }
    }

    private CapturedScreen? TryLoadHistoryScreen(CaptureHistoryEntry entry)
    {
        var path = _historyStore.GetScreenPath(entry);
        if (!File.Exists(path)) path = _historyStore.GetCropPath(entry);
        if (!File.Exists(path)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();

            BitmapSource bgra = bmp.Format == PixelFormats.Bgra32
                ? bmp
                : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
            var w = bgra.PixelWidth;
            var h = bgra.PixelHeight;
            var stride = w * 4;
            var pixels = new byte[h * stride];
            bgra.CopyPixels(pixels, stride, 0);
            return new CapturedScreen(entry.VirtualLeft, entry.VirtualTop, w, h, pixels, null, []);
        }
        catch (Exception error)
        {
            _log(error);
            return null;
        }
    }

    private void RecordCaptureHistory(CapturedScreen screen, CaptureRect selection, BitmapSource cropBitmap, BitmapSource? desktop)
    {
        // 仅将冻结底图交给后台，既不重复创建整屏位图，也不在队列里同时持有原始像素数组。
        if (desktop is { IsFrozen: false, CanFreeze: true }) desktop.Freeze();
        if (desktop?.IsFrozen != true) desktop = null;
        var pixels = desktop == null ? screen.BgraPixels : null;
        var (left, top, width, height) = (screen.VirtualLeft, screen.VirtualTop, screen.Width, screen.Height);
        var generation = _historyGeneration;
        var capturedAt = DateTimeOffset.Now;
        // 后台依次编码和提交，最多保留两份待写整屏，避免高频截图堆积无界像素缓冲。
        _historySlots.Wait();
        _historyTail = _historyTail.ContinueWith(_ =>
        {
            try
            {
                if (generation != Volatile.Read(ref _historyGeneration)) return;
                var cropBytes = CropPng(cropBitmap);
                var screenSource = desktop ?? BitmapSource.Create(
                    width, height, 96, 96, PixelFormats.Bgra32, null, pixels!, width * 4);
                var screenBytes = EncodePng(screenSource);
                lock (_historyGate)
                {
                    if (generation != _historyGeneration) return;
                    _historyStore.Record(screenBytes, cropBytes, left, top, width, height, selection, capturedAt);
                }
                HistoryChanged?.Invoke();
            }
            catch (Exception error) { _log(error); }
            finally { _historySlots.Release(); }
        }, TaskScheduler.Default);
    }

    private byte[] CropPng(BitmapSource source)
    {
        static byte[] Encode(BitmapSource bitmap) => EncodePng(bitmap.Format == PixelFormats.Bgra32
            ? bitmap : new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0));
        if (!source.IsFrozen) return Encode(source);
        return _encoded.GetValue(source, static bitmap => new Lazy<byte[]>(() => Encode(bitmap))).Value;
    }

    private static byte[] EncodePng(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    internal enum CaptureSaveStatus { Saved, Cancelled, Failed }

    internal readonly record struct CaptureSaveResult(CaptureSaveStatus Status, string? Path = null, string? ErrorMessage = null);

    /// <summary>
    /// 按目标扩展名选择编码器，先完整写入同目录临时文件再原子替换目标，避免失败时截断旧文件。
    /// </summary>
    internal static void SaveBitmapToFileAtomic(BitmapSource source, string targetPath)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        var fullPath = Path.GetFullPath(targetPath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException("无效的保存路径。", nameof(targetPath));
        Directory.CreateDirectory(directory);

        var ext = Path.GetExtension(fullPath);
        BitmapEncoder encoder = ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            ? new JpegBitmapEncoder { QualityLevel = 95 }
            : new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));

        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                encoder.Save(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, fullPath, overwrite: true);
            created = false;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(tempPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public CaptureSaveResult SaveBitmapWithResult(BitmapSource source)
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
                Filter = "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg;*.jpeg)|*.jpg;*.jpeg",
                DefaultExt = ".png",
                InitialDirectory = initialDir,
                FileName = $"QBox-Capture-{DateTime.Now:yyyyMMdd-HHmmss}.png"
            };
            if (picker.ShowDialog() != true) return new(CaptureSaveStatus.Cancelled);
            SaveBitmapToFileAtomic(source, picker.FileName);
            return new(CaptureSaveStatus.Saved, picker.FileName);
        }
        catch (Exception error)
        {
            _log(error);
            return new(CaptureSaveStatus.Failed, ErrorMessage: error.Message);
        }
    }

    public bool SaveBitmap(BitmapSource source) =>
        SaveBitmapWithResult(source).Status == CaptureSaveStatus.Saved;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // 写入任务不会同步回调 UI；正常退出等待已确认的截图落盘。
        _historyTail.GetAwaiter().GetResult();
        _historySlots.Dispose();
        _reclaimCts?.Cancel();
        _reclaimCts?.Dispose();
        _reclaimCts = null;
        _native?.Close();
        _activeOverlay?.Close();
        _activeOverlay = null;
        CloseAllPins();
        RapidOcrBridge.ShutdownWorker();
    }
}
