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

    public ClipboardService(string stateDirectory, int maxEntries, int retentionDays, Dispatcher dispatcher, Action<Exception> log)
    {
        _store = new ClipboardStore(Path.Combine(stateDirectory, "clipboard"), maxEntries, retentionDays);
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

    public bool CopyToClipboard(ClipboardEntry entry, bool plainTextOnly)
    {
        try
        {
            if (!NativeClipboard.WriteEntry(entry, _store, plainTextOnly, out var seq, PngToDib, _hwnd))
                return false;
            _suppressedSequence = seq;
            _lastObservedSequence = seq;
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
    public bool PublishCapturedImage(byte[] pngBytes, int width, int height, string sourceApp = "QBox 截图")
    {
        var entry = _store.Add(new ClipboardCapture(
            ClipboardEntryKind.Image,
            ImageBytes: pngBytes,
            ImageWidth: width,
            ImageHeight: height,
            SourceApp: sourceApp));
        if (entry == null) return false;
        ScheduleSave();
        var written = CopyToClipboard(entry, plainTextOnly: false);
        Changed?.Invoke();
        return written;
    }

    /// <summary>
    /// 将取色器等内部模块产出的文本直接入库并写入系统剪贴板。
    /// </summary>
    public bool PublishCapturedText(string text, string sourceApp = "QBox 取色")
    {
        var entry = _store.Add(new ClipboardCapture(
            ClipboardEntryKind.Text,
            Text: text,
            SourceApp: sourceApp));
        if (entry == null) return false;
        ScheduleSave();
        var written = CopyToClipboard(entry, plainTextOnly: true);
        Changed?.Invoke();
        return written;
    }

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
        _dirty = false;
        try { _store.Save(); }
        catch (Exception error) { _log(error); }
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

    private static byte[]? PngToDib(byte[] png)
    {
        try
        {
            using var input = new MemoryStream(png, writable: false);
            var decoder = new PngBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return null;
            var encoder = new BmpBitmapEncoder();
            encoder.Frames.Add(decoder.Frames[0]);
            using var output = new MemoryStream();
            encoder.Save(output);
            var bmp = output.ToArray();
            // 剥离 14 字节 BITMAPFILEHEADER 即为标准 CF_DIB。
            return bmp.Length > 14 ? bmp[14..] : null;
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
