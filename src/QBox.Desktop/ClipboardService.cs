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
/// 协调剪贴板系统监听、防抖持久化、图片编解码与缩略图内存缓存。
/// </summary>
internal sealed class ClipboardService : IDisposable
{
    private const int ThumbnailCacheLimit = 64;
    private readonly ClipboardStore _store;
    private readonly Action<Exception> _log;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _pruneTimer;
    private readonly Lock _cacheGate = new();
    private readonly Dictionary<string, ImageSource> _thumbnails = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _thumbnailOrder = [];
    private HwndSource? _hwndSource;
    private nint _hwnd;
    private bool _listening;
    private bool _dirty;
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

    public void UpdatePolicy(int maxEntries, int retentionDays)
    {
        _store.UpdatePolicy(maxEntries, retentionDays);
        ScheduleSave();
        Changed?.Invoke();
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
        FlushSave();
        return await Task.Run(() => _store.ExportArchive(archivePath, pinnedOnly));
    }

    public async Task<ClipboardImportResult> ImportArchiveAsync(string archivePath)
    {
        FlushSave();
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
    public ClipboardWriteStatus PublishCapturedTextGuarded(string text, string sourceApp = "QBox OCR", uint? expectedSequence = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return ClipboardWriteStatus.Failed;
        var status = NativeClipboard.TryWriteText(text, _hwnd, out var seq, expectedSequence);
        if (status != ClipboardWriteStatus.Written) return status;
        _suppressedSequence = seq;
        _lastObservedSequence = seq;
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

    public void FlushSave()
    {
        _saveTimer.Stop();
        if (!_dirty) return;
        try
        {
            _store.Save();
            _dirty = false;
        }
        catch (Exception error)
        {
            // 不清除待写标志，临时占用解除后重试，退出时也可再次提交。
            _log(error);
            _saveTimer.Interval = TimeSpan.FromSeconds(10);
            _saveTimer.Start();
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
        var sequence = NativeClipboard.GetSequenceNumber();
        if (sequence != 0 && sequence == _lastObservedSequence) return;
        _lastObservedSequence = sequence;
        // 只忽略已知的临时序列，用户期间另行复制的内容仍可进入历史。
        if (sequence == 0 || sequence != _suppressedSequence) CaptureFromSystemClipboard();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeClipboard.WmClipboardUpdate && _captureSuspensionCount == 0)
            ObserveClipboard();
        return 0;
    }

    private void CaptureFromSystemClipboard()
    {
        try
        {
            var capture = NativeClipboard.ReadCapture(DibToPng);
            if (capture == null) return;
            // 图片编码已在读取时完成，文本直接入库、落盘在后台防抖执行，避免阻塞消息循环。
            if (_store.Add(capture) != null)
            {
                ScheduleSave();
                Changed?.Invoke();
            }
        }
        catch (Exception error)
        {
            _log(error);
        }
    }

    private void ScheduleSave()
    {
        _dirty = true;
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

    public void Dispose()
    {
        _pruneTimer.Stop();
        FlushSave();
        _saveTimer.Stop();
        if (_listening && _hwnd != 0)
        {
            NativeClipboard.RemoveListener(_hwnd);
            _listening = false;
        }
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        ReleaseIdleCache();
    }
}
