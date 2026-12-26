using System.Buffers.Binary;
using System.IO;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QBox.Core.Clipboard;
using QBox.Windows.Clipboard;

namespace QBox.Desktop;

/// <summary>
/// 剪贴板落盘提交状态，供导出、导入与退出流程统一判断。
/// </summary>
public enum ClipboardSaveStatus
{
    Committed = 0,
    Pending = 1,
    Failed = 2
}

public readonly record struct ClipboardSaveResult(ClipboardSaveStatus Status, string? ErrorMessage = null);

/// <summary>
/// 协调剪贴板系统监听、防抖持久化、图片编解码与缩略图内存缓存。
/// </summary>
internal sealed class ClipboardService : IDisposable
{
    private const int ThumbnailCacheLimit = 64;
    private const int MaxPendingCaptureCount = 16;
    private const long MaxPendingCaptureBytes = 64L * 1024 * 1024;
    private readonly ClipboardStore _store;
    private readonly ClipboardPrivacyPolicy _privacyPolicy = new();
    private readonly Action<Exception> _log;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _pruneTimer;
    private readonly Lock _cacheGate = new();
    private readonly Lock _captureQueueGate = new();
    private readonly Queue<NativeClipboard.RawClipboardSnapshot> _pendingCaptures = new();
    private long _pendingCaptureBytes;
    private Task? _captureWorker;
    private readonly Dictionary<string, ImageSource> _thumbnails = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _thumbnailOrder = [];
    private HwndSource? _hwndSource;
    private nint _hwnd;
    private bool _listening;
    private volatile bool _acceptingCaptures = true;
    private bool _dirty;
    private bool _disposed;
    private long _changeVersion;
    private uint _suppressedSequence;
    private uint _lastObservedSequence;
    private int _captureSuspensionCount;

    public event Action? Changed;

    public ClipboardService(string stateDirectory, int maxEntries, int retentionDays, Dispatcher dispatcher, Action<Exception> log,
        bool policyAvailable = true)
    {
        _store = new ClipboardStore(Path.Combine(stateDirectory, "clipboard"), maxEntries, retentionDays, policyAvailable: policyAvailable);
        _dispatcher = dispatcher;
        _log = log;
        _saveTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(350)
        };
        _saveTimer.Tick += (_, _) => FlushSave();
        _pruneTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMinutes(30)
        };
        _pruneTimer.Tick += (_, _) => PruneExpired();
    }

    public ClipboardStore Store => _store;

    // 工作台切页会重建视图。记录的 ID 实例在置顶和排序时保持不变，移除后草稿随键回收。
    internal sealed record Draft(string Text, int Start, int Length);
    internal System.Runtime.CompilerServices.ConditionalWeakTable<string, Draft> Drafts { get; } = new();

    public void Initialize(nint hwnd)
    {
        try { _store.Load(); }
        catch (Exception error) { _log(error); }

        _pruneTimer.Start();
        if (hwnd == 0) return;
        _hwnd = hwnd;
        _hwndSource = HwndSource.FromHwnd(hwnd);
        if (_hwndSource != null)
        {
            _hwndSource.AddHook(WndProc);
            _lastObservedSequence = NativeClipboard.GetSequenceNumber();
            _listening = NativeClipboard.AddListener(hwnd);
        }
    }

    public void UpdatePolicy(int maxEntries, int retentionDays, int imageRetentionDays = 0)
    {
        _store.UpdatePolicy(maxEntries, retentionDays, imageRetentionDays);
        ScheduleSave();
        Changed?.Invoke();
    }

    public void UpdateExcludedApps(IEnumerable<string>? apps) => _privacyPolicy.SetExcludedApps(apps);
    public void PauseCapture(TimeSpan duration) => _privacyPolicy.Pause(duration, DateTimeOffset.UtcNow);
    public void ResumeCapture() => _privacyPolicy.Resume();
    public TimeSpan GetRemainingPause() => _privacyPolicy.RemainingPause(DateTimeOffset.UtcNow);

    public (int Count, long Bytes) PruneByTimeRange(DateTimeOffset fromUtc, DateTimeOffset toUtc, bool keepPinned = true, bool dryRun = false)
    {
        var result = _store.PruneByTimeRange(fromUtc, toUtc, keepPinned, dryRun);
        if (!dryRun && result.Count > 0)
        {
            Interlocked.Increment(ref _changeVersion);
            Volatile.Write(ref _dirty, true);
            ScheduleSave();
            Changed?.Invoke();
        }
        return result;
    }

    public IReadOnlyList<ClipboardEntry> Query(string? query, ClipboardFilterKind filter = ClipboardFilterKind.All, int limit = 200)
    {
        PruneExpired();
        return _store.Query(query, filter, limit);
    }

    internal async Task<IReadOnlyList<ClipboardEntry>> QueryAsync(string query, ClipboardFilterKind filter,
        int limit, CancellationToken token)
    {
        // 空查询只取前几行，快捷面板首次显示时同步就绪；连续输入合并后再读正文。
        if (string.IsNullOrWhiteSpace(query)) return Query(query, filter, limit);
        await Task.Delay(45, token);
        PruneExpired();
        return await Task.Run(() => _store.Query(query, filter, limit, token), token);
    }

    private void PruneExpired()
    {
        if (!_store.PruneExpired()) return;
        ScheduleSave();
        // 查询可能由 Changed 的订阅者发起，延迟通知可避免刷新过程中重入。
        _dispatcher.BeginInvoke(() => Changed?.Invoke());
    }

    public ClipboardEntry? TogglePin(string id)
    {
        var updated = _store.TogglePin(id);
        if (updated != null)
        {
            ScheduleSave();
            Changed?.Invoke();
        }
        return updated;
    }

    public bool MoveUp(string id) => Move(id, -1);

    public bool MoveDown(string id) => Move(id, 1);

    private bool Move(string id, int delta)
    {
        if (!_store.Move(id, delta)) return false;
        ScheduleSave();
        Changed?.Invoke();
        return true;
    }

    public ClipboardEntry? UpdateText(string id, string text)
    {
        var updated = _store.UpdateText(id, text);
        if (updated != null)
        {
            ScheduleSave();
            Changed?.Invoke();
        }
        return updated;
    }

    public bool Delete(string id)
    {
        if (!_store.Delete(id)) return false;
        RemoveThumbnailFromCache(id);
        ScheduleSave();
        Changed?.Invoke();
        return true;
    }

    public int ClearUnpinned()
    {
        var removed = _store.ClearUnpinned();
        if (removed > 0)
        {
            ReleaseIdleCache();
            ScheduleSave();
            Changed?.Invoke();
        }
        return removed;
    }

    public async Task<ClipboardExportResult> ExportArchiveAsync(string archivePath, bool pinnedOnly = false)
    {
        await DrainPendingCapturesAsync();
        var save = FlushSave();
        if (save.Status != ClipboardSaveStatus.Committed)
            throw new IOException(save.ErrorMessage ?? "剪贴板待写数据尚未提交，已中止导出并保留原备份。");
        return await Task.Run(() => _store.ExportArchive(archivePath, pinnedOnly));
    }

    public async Task<ClipboardImportResult> ImportArchiveAsync(string archivePath)
    {
        await DrainPendingCapturesAsync();
        var save = FlushSave();
        if (save.Status != ClipboardSaveStatus.Committed)
            throw new IOException(save.ErrorMessage ?? "剪贴板待写数据尚未提交，已中止导入以避免覆盖当前库。");
        var result = await Task.Run(() => _store.ImportArchive(archivePath));
        ReleaseIdleCache();
        Changed?.Invoke();
        return result;
    }

    public bool CopyToClipboard(ClipboardEntry entry, bool plainTextOnly) =>
        TryCopyToClipboard(entry, plainTextOnly, out _);

    public bool TryCopyToClipboard(ClipboardEntry entry, bool plainTextOnly, out uint sequenceAfterWrite)
    {
        sequenceAfterWrite = 0;
        try
        {
            if (!NativeClipboard.WriteEntry(entry, _store, plainTextOnly, out var seq, PngToDib, _hwnd))
                return false;
            _suppressedSequence = seq;
            _lastObservedSequence = seq;
            sequenceAfterWrite = seq;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log(error);
            return false;
        }
    }

    /// <summary>
    /// 将截图模块产出的 PNG 图像直接入库并写入系统剪贴板（同时提供 PNG 与 CF_DIB 格式）。
    /// </summary>
    public bool PublishCapturedImage(byte[] pngBytes, BitmapSource source, string sourceApp = "QBox 截图")
    {
        var tempEntry = new ClipboardEntry
        {
            Id = "temp",
            Kind = ClipboardEntryKind.Image,
            Hash = "temp",
            Summary = "图片"
        };
        if (_privacyPolicy.ShouldSkipHistory(sourceApp, DateTimeOffset.UtcNow))
        {
            var dibOnly = EncodeDib(source);
            var skipWritten = NativeClipboard.WriteEntry(tempEntry, _store, false, out var skipSeq, _ => dibOnly, _hwnd, pngBytes);
            if (skipWritten) _lastObservedSequence = _suppressedSequence = skipSeq;
            return skipWritten;
        }
        var entry = _store.Add(new ClipboardCapture(
            ClipboardEntryKind.Image,
            ImageBytes: pngBytes,
            ImageWidth: source.PixelWidth,
            ImageHeight: source.PixelHeight,
            SourceApp: sourceApp));
        if (entry == null) return false;
        ScheduleSave();
        // 在锁定系统剪贴板之前生成兼容位图，直接复用内存中的 PNG，避免写盘后读回解码。
        var dib = EncodeDib(source);
        var written = NativeClipboard.WriteEntry(entry, _store, false, out var sequence, _ => dib, _hwnd, pngBytes);
        if (written) _lastObservedSequence = _suppressedSequence = sequence;
        Changed?.Invoke();
        return written;
    }

    /// <summary>
    /// 将取色器等内部模块产出的文本直接入库并写入系统剪贴板。
    /// </summary>
    public bool PublishCapturedText(string text, string sourceApp = "QBox 取色") =>
        PublishCapturedTextGuarded(text, sourceApp, expectedSequence: null) == ClipboardWriteStatus.Written;

    /// <summary>
    /// 受剪贴板序列号保护的文本写入：若指定 expectedSequence 且期间剪贴板已变化，则跳过写入并保留原内容。
    /// </summary>
    public ClipboardWriteStatus PublishCapturedTextGuarded(string text, string sourceApp = "QBox OCR", uint? expectedSequence = null) =>
        TryPublishCapturedTextGuarded(text, sourceApp, out _, expectedSequence);

    /// <summary>
    /// 受剪贴板序列号保护的文本写入，并返回本次写入后的精确序列号供后续粘贴校验复用。
    /// </summary>
    public ClipboardWriteStatus TryPublishCapturedTextGuarded(
        string text,
        string sourceApp,
        out uint sequenceAfterWrite,
        uint? expectedSequence = null)
    {
        sequenceAfterWrite = 0;
        if (string.IsNullOrWhiteSpace(text)) return ClipboardWriteStatus.Failed;
        var status = NativeClipboard.TryWriteText(text, _hwnd, out var seq, expectedSequence);
        if (status != ClipboardWriteStatus.Written) return status;
        sequenceAfterWrite = seq;
        _suppressedSequence = seq;
        _lastObservedSequence = seq;
        if (_privacyPolicy.ShouldSkipHistory(sourceApp, DateTimeOffset.UtcNow))
            return ClipboardWriteStatus.Written;
        var entry = _store.Add(new ClipboardCapture(
            ClipboardEntryKind.Text,
            Text: text,
            SourceApp: sourceApp));
        if (entry != null)
        {
            ScheduleSave();
            Changed?.Invoke();
        }
        return ClipboardWriteStatus.Written;
    }

    internal int ThumbnailCount { get { lock (_cacheGate) return _thumbnails.Count; } }

    public bool TryGetCachedThumbnail(string entryId, out ImageSource? image)
    {
        lock (_cacheGate)
        {
            return _thumbnails.TryGetValue(entryId, out image);
        }
    }

    public void LoadThumbnailAsync(ClipboardEntry entry, Action<ImageSource?> onLoaded)
    {
        if (entry.Kind != ClipboardEntryKind.Image) { onLoaded(null); return; }
        if (TryGetCachedThumbnail(entry.Id, out var cached)) { onLoaded(cached); return; }
        var path = _store.GetImageBlobPath(entry);
        if (path == null) { onLoaded(null); return; }

        _ = Task.Run(() =>
        {
            ImageSource? bitmap = null;
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 120;
                image.UriSource = new Uri(path, UriKind.Absolute);
                image.EndInit();
                image.Freeze();
                bitmap = image;
                CacheThumbnail(entry.Id, bitmap);
            }
            catch
            {
                bitmap = null;
            }
            _dispatcher.BeginInvoke(() => onLoaded(bitmap));
        });
    }

    public ImageSource? LoadFullImage(ClipboardEntry entry)
    {
        var path = _store.GetImageBlobPath(entry);
        if (path == null) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    public void ReleaseIdleCache()
    {
        lock (_cacheGate)
        {
            _thumbnails.Clear();
            _thumbnailOrder.Clear();
        }
    }

    private readonly Lock _saveGate = new();

    public ClipboardSaveResult FlushSave()
    {
        var onUi = _dispatcher.CheckAccess();
        if (onUi) _saveTimer.Stop();
        return FlushSaveCore(fromUiThread: onUi);
    }

    private ClipboardSaveResult FlushSaveCore(bool fromUiThread)
    {
        lock (_saveGate)
        {
            if (!Volatile.Read(ref _dirty))
                return new(ClipboardSaveStatus.Committed);
            var targetVersion = Volatile.Read(ref _changeVersion);
            try
            {
                _store.Save();
                // 仅当保存期间没有新增变更时才清除待写标志，避免并发入库被误判为已落盘。
                if (Volatile.Read(ref _changeVersion) == targetVersion)
                {
                    Volatile.Write(ref _dirty, false);
                    return new(ClipboardSaveStatus.Committed);
                }
                if (fromUiThread && !_disposed)
                {
                    _saveTimer.Interval = TimeSpan.FromMilliseconds(350);
                    _saveTimer.Start();
                }
                return new(ClipboardSaveStatus.Pending, "保存期间产生了新的剪贴板变更，请重试。");
            }
            catch (Exception error)
            {
                // 不清除待写标志，临时占用解除后重试，退出时也可再次提交。
                _log(error);
                if (fromUiThread && !_disposed)
                {
                    _saveTimer.Interval = TimeSpan.FromSeconds(10);
                    _saveTimer.Start();
                }
                return new(ClipboardSaveStatus.Failed, $"剪贴板保存失败：{error.Message}");
            }
        }
    }

    public IDisposable SuspendCapture()
    {
        _dispatcher.VerifyAccess();
        _captureSuspensionCount++;
        return new CaptureSuspension(this);
    }

    internal void SuppressCaptureSequence(uint sequence) => _suppressedSequence = sequence;

    private sealed class CaptureSuspension(ClipboardService service) : IDisposable
    {
        private ClipboardService? _service = service;
    
    public void Dispose()
        {
            if (_service is not { } owner) return;
            _service = null;
            if (--owner._captureSuspensionCount == 0) owner.ObserveClipboard();
        }
    }

    private void ObserveClipboard()
    {
        if (!_acceptingCaptures || _disposed) return;
        var sequence = NativeClipboard.GetSequenceNumber();
        if (sequence != 0 && sequence == _lastObservedSequence) return;
        _lastObservedSequence = sequence;
        // 只忽略已知的临时序列，用户期间另行复制的内容仍可进入历史。
        if (sequence == 0 || sequence != _suppressedSequence) CaptureFromSystemClipboard();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeClipboard.WmClipboardUpdate && _captureSuspensionCount == 0 && _acceptingCaptures)
            ObserveClipboard();
        return 0;
    }

    private void CaptureFromSystemClipboard()
    {
        if (_disposed || !_acceptingCaptures) return;
        try
        {
            // 仅在系统剪贴板锁内快速读取原始字节，并在入队前执行隐私判定（防止暂停期间入队、恢复后漏入历史）。
            var raw = NativeClipboard.ReadRawSnapshot();
            if (raw == null) return;
            if (_privacyPolicy.ShouldSkipHistory(raw.SourceApp, DateTimeOffset.UtcNow)) return;
            var estimated = raw.EstimatedBytes;
            lock (_captureQueueGate)
            {
                if (_disposed) return;
                if (_pendingCaptures.Count >= MaxPendingCaptureCount || _pendingCaptureBytes + estimated > MaxPendingCaptureBytes)
                {
                    _log(new InvalidOperationException("剪贴板后台处理队列已满，已跳过当前采集以控制内存占用。"));
                    return;
                }
                _pendingCaptures.Enqueue(raw);
                _pendingCaptureBytes += estimated;
                if (_captureWorker == null || _captureWorker.IsCompleted)
                    _captureWorker = Task.Run(ProcessPendingCaptures);
            }
        }
        catch (Exception error)
        {
            _log(error);
        }
    }

    private void ProcessPendingCaptures()
    {
        while (true)
        {
            NativeClipboard.RawClipboardSnapshot raw;
            lock (_captureQueueGate)
            {
                // 队列判空与清除工作任务引用在同一临界区完成，消除新任务入队时的唤醒竞态。
                if (_pendingCaptures.Count == 0)
                {
                    _captureWorker = null;
                    // 若 Dispose 等待超时后后台线程才完成入库，退出前必须同步落盘以防最后一条丢失。
                    if (_disposed && Volatile.Read(ref _dirty))
                        FlushSaveCore(fromUiThread: false);
                    return;
                }
                raw = _pendingCaptures.Dequeue();
                _pendingCaptureBytes = Math.Max(0, _pendingCaptureBytes - raw.EstimatedBytes);
            }
            try
            {
                if (_privacyPolicy.ShouldSkipHistory(raw.SourceApp, DateTimeOffset.UtcNow))
                    continue;
                var capture = ConvertSnapshot(raw);
                if (capture != null && _store.Add(capture) != null)
                {
                    // 入库成功后同步置脏并递增变更代次，UI 回调仅负责防抖保存与刷新界面。
                    Interlocked.Increment(ref _changeVersion);
                    Volatile.Write(ref _dirty, true);
                    if (!_disposed)
                    {
                        _dispatcher.BeginInvoke(() =>
                        {
                            if (!_disposed)
                            {
                                _saveTimer.Stop();
                                _saveTimer.Interval = TimeSpan.FromMilliseconds(350);
                                _saveTimer.Start();
                                Changed?.Invoke();
                            }
                        });
                    }
                    else
                    {
                        // 已进入退出流程时直接同步提交，确保最后一次复制不依赖 UI 派发。
                        FlushSaveCore(fromUiThread: false);
                    }
                }
            }
            catch (Exception error)
            {
                _log(error);
            }
        }
    }

    private static ClipboardCapture? ConvertSnapshot(NativeClipboard.RawClipboardSnapshot raw)
    {
        switch (raw.Kind)
        {
            case ClipboardEntryKind.Files when raw.Files is { Length: > 0 }:
                return new(ClipboardEntryKind.Files, Files: raw.Files, SourceApp: raw.SourceApp);
            case ClipboardEntryKind.Html when raw.HtmlBytes is { Length: > 0 }:
                return new(ClipboardEntryKind.Html, Text: raw.Text, HtmlBytes: raw.HtmlBytes, SourceApp: raw.SourceApp);
            case ClipboardEntryKind.Text when !string.IsNullOrWhiteSpace(raw.Text):
                return new(ClipboardEntryKind.Text, Text: raw.Text, SourceApp: raw.SourceApp);
            case ClipboardEntryKind.Image when raw.PngBytes is { Length: > 24 }:
                if (raw.PngBytes[0] == 0x89 && raw.PngBytes[1] == 0x50 && raw.PngBytes[2] == 0x4E && raw.PngBytes[3] == 0x47)
                {
                    var w = BinaryPrimitives.ReadInt32BigEndian(raw.PngBytes.AsSpan(16, 4));
                    var h = BinaryPrimitives.ReadInt32BigEndian(raw.PngBytes.AsSpan(20, 4));
                    if (w > 0 && h > 0)
                        return new(ClipboardEntryKind.Image, ImageBytes: raw.PngBytes, ImageWidth: w, ImageHeight: h, SourceApp: raw.SourceApp);
                }
                return null;
            case ClipboardEntryKind.Image when raw.DibBytes is { Length: > 0 }:
                if (DibToPng(raw.DibBytes) is { Png.Length: > 0 } converted)
                    return new(ClipboardEntryKind.Image, ImageBytes: converted.Png, ImageWidth: converted.Width, ImageHeight: converted.Height, SourceApp: raw.SourceApp);
                return null;
            default:
                return null;
        }
    }

    internal async Task DrainPendingCapturesAsync()
    {
        Task? worker;
        lock (_captureQueueGate) worker = _captureWorker;
        if (worker != null && !worker.IsCompleted)
            await worker.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private void ScheduleSave()
    {
        Interlocked.Increment(ref _changeVersion);
        Volatile.Write(ref _dirty, true);
        if (_disposed) return;
        _saveTimer.Stop();
        _saveTimer.Interval = TimeSpan.FromMilliseconds(350);
        _saveTimer.Start();
    }

    private void CacheThumbnail(string id, ImageSource image)
    {
        lock (_cacheGate)
        {
            if (_thumbnails.ContainsKey(id)) return;
            while (_thumbnailOrder.Count >= ThumbnailCacheLimit && _thumbnailOrder.First is { } oldest)
            {
                _thumbnailOrder.RemoveFirst();
                _thumbnails.Remove(oldest.Value);
            }
            _thumbnails[id] = image;
            _thumbnailOrder.AddLast(id);
        }
    }

    private void RemoveThumbnailFromCache(string id)
    {
        lock (_cacheGate)
        {
            if (_thumbnails.Remove(id))
                _thumbnailOrder.Remove(id);
        }
    }

    private static (byte[] Png, int Width, int Height)? DibToPng(byte[] dib)
    {
        if (dib.Length < 40) return null;
        try
        {
            // 为 CF_DIB 补齐 14 字节 BITMAPFILEHEADER，交给 WIC/WPF 解码为标准 PNG。
            var headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(0, 4));
            if (headerSize < 40 || headerSize > dib.Length) return null;
            var bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14, 2));
            var clrUsed = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(32, 4));
            var compression = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(16, 4));
            var paletteEntries = clrUsed > 0 ? clrUsed : (bitCount <= 8 ? (1 << bitCount) : 0);
            var masksBytes = headerSize == 40 && compression == 3 ? 12 : 0;
            var pixelOffset = 14 + headerSize + masksBytes + paletteEntries * 4;

            var bmpBytes = new byte[14 + dib.Length];
            bmpBytes[0] = (byte)'B';
            bmpBytes[1] = (byte)'M';
            BinaryPrimitives.WriteInt32LittleEndian(bmpBytes.AsSpan(2, 4), bmpBytes.Length);
            BinaryPrimitives.WriteInt32LittleEndian(bmpBytes.AsSpan(10, 4), Math.Min(pixelOffset, bmpBytes.Length));
            Buffer.BlockCopy(dib, 0, bmpBytes, 14, dib.Length);

            using var input = new MemoryStream(bmpBytes, writable: false);
            var decoder = new BmpBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return null;
            var frame = decoder.Frames[0];
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            using var output = new MemoryStream();
            encoder.Save(output);
            return (output.ToArray(), frame.PixelWidth, frame.PixelHeight);
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? EncodeDib(BitmapSource source)
    {
        try
        {
            var encoder = new BmpBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var output = new MemoryStream();
            encoder.Save(output);
            // 直接从流缓冲区剥离 BMP 的 14 字节文件头，少复制一份整图。
            return output.Length > 14 ? output.GetBuffer().AsSpan(14, (int)output.Length - 14).ToArray() : null;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or NotSupportedException
            or System.Runtime.InteropServices.COMException) { return null; }
    }

    private static byte[]? PngToDib(byte[] png)
    {
        try
        {
            using var input = new MemoryStream(png, writable: false);
            var decoder = new PngBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return null;
            return EncodeDib(decoder.Frames[0]);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 退出前准备：停止接受新采集、在指定超时内异步排空后台任务，并复用 FlushSave 返回真实提交结果。
    /// </summary>
    internal async Task<ClipboardSaveResult> PrepareShutdownAsync(TimeSpan timeout)
    {
        _acceptingCaptures = false;
        if (_listening && _hwnd != 0)
        {
            NativeClipboard.RemoveListener(_hwnd);
            _listening = false;
        }
        Task? worker;
        lock (_captureQueueGate) worker = _captureWorker;
        if (worker != null && !worker.IsCompleted)
        {
            var finished = await Task.WhenAny(worker, Task.Delay(timeout));
            if (!ReferenceEquals(finished, worker))
                return new(ClipboardSaveStatus.Pending, "剪贴板后台入库任务尚未完成，是否继续等待？");
            try { await worker; }
            catch (Exception error) { _log(error); }
        }
        return FlushSave();
    }

    /// <summary>
    /// 用户取消退出后恢复剪贴板监听，避免丢失取消期间的新复制内容或重复采集当前剪贴板。
    /// </summary>
    internal void ResumeAfterCancelledShutdown()
    {
        if (_disposed) return;
        _acceptingCaptures = true;
        _lastObservedSequence = NativeClipboard.GetSequenceNumber();
        if (!_listening && _hwnd != 0)
            _listening = NativeClipboard.AddListener(_hwnd);
    }

    public void Dispose()
    {
        _disposed = true;
        _pruneTimer.Stop();
        _saveTimer.Stop();
        // 先停止系统监听，再排空后台队列并同步落盘，确保退出前最后一条变更被提交。
        if (_listening && _hwnd != 0)
        {
            NativeClipboard.RemoveListener(_hwnd);
            _listening = false;
        }
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;

        Task? worker;
        lock (_captureQueueGate) worker = _captureWorker;
        if (worker != null && !worker.IsCompleted)
        {
            try { worker.Wait(TimeSpan.FromSeconds(5)); }
            catch (AggregateException) { }
        }
        FlushSave();
        ReleaseIdleCache();
    }
}
