using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QBox.Desktop.Organization;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop;

internal sealed class ShellIconLoader : IDisposable
{
    private readonly BlockingCollection<(IconKey Key, Action<ImageSource?> Done, long Version)> _pending = new();
    private readonly object _gate = new();
    private long _version;
    private long _firstCacheVersion;
    private readonly Dictionary<IconKey, ImageSource?> _cache = new();
    private const int MaxCacheEntries = 2048;
    public ShellIconLoader(int workers = 1)
    {
        for (var index = 0; index < workers; index++)
        {
            var thread = new Thread(Work) { IsBackground = true, Name = "QBox icons" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
    }
    public bool TryGetCached(string path, out ImageSource? image, int size = 0, bool desktop = false)
    {
        lock (_gate) return _cache.TryGetValue(new(path, size, desktop), out image);
    }
    public void Load(string path, Action<ImageSource?> done, int size = 0, bool desktop = false)
    {
        lock (_gate)
            if (!_pending.IsAddingCompleted) _pending.Add((new(path, size, desktop), done, _version));
    }
    public async Task PreloadBatchAsync(IEnumerable<string> paths, int pixelSize, bool desktop, TimeSpan timeout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pending = new List<Task>();
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (TryGetCached(path, out _, pixelSize, desktop)) continue;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Add(ready.Task);
            Load(path, _ => ready.TrySetResult(), pixelSize, desktop);
        }
        // 等待有上限，慢速 Shell 请求仍在后台填充同一个缓存。
        try { await Task.WhenAll(pending).WaitAsync(timeout, token).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    internal void CancelObsoleteSizes(IReadOnlyDictionary<string, int> sizes)
    {
        lock (_gate)
        {
            // 只筛掉旧尺寸，保留同一加载器中格子的排队请求。已取走的任务由回调核验尺寸。
            var count = _pending.Count;
            for (var i = 0; i < count && _pending.TryTake(out var request); i++)
                if (!sizes.TryGetValue(request.Key.Path, out var size) || request.Key.Size == size)
                    _pending.Add(request);
        }
    }

    public void CancelPending()
    {
        lock (_gate)
        {
            // 先清过期队列再接收新批次；已进入 Shell 的调用仅丢弃回调，不强行中断 COM。
            Interlocked.Increment(ref _version);
            while (_pending.TryTake(out _)) { }
        }
    }
    public void ReleaseIdleCache()
    {
        lock (_gate)
        {
            _firstCacheVersion = Interlocked.Increment(ref _version);
            while (_pending.TryTake(out _)) { }
            _cache.Clear();
        }
    }
    private void Work()
    {
        var initialized = CoInitializeEx(IntPtr.Zero, 2) >= 0;
        try
        {
            foreach (var request in _pending.GetConsumingEnumerable())
            {
                if (request.Version != Volatile.Read(ref _version)) continue;
                ImageSource? image;
                var cached = false;
                lock (_gate) cached = _cache.TryGetValue(request.Key, out image);
                if (cached)
                {
                    if (request.Version == Volatile.Read(ref _version)) request.Done(image);
                    continue;
                }
                try
                {
                    image = request.Key.Desktop ? ReadDesktopIcon(request.Key) :
                        (request.Key.Size > 0 ? ReadAtSize(request.Key) : null) ?? Read(request.Key.Path, request.Key.Size);
                }
                catch (Exception error) when (error is COMException or ArgumentException or ExternalException or
                    System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    image = null;
                }
                if (image != null)
                {
                    lock (_gate)
                    {
                        // 清缓存前已进入 Shell 的调用，结束后也不能把旧图标写回去。
                        if (request.Version >= _firstCacheVersion)
                        {
                            if (_cache.Count >= MaxCacheEntries) _cache.Clear();
                            _cache[request.Key] = image;
                        }
                    }
                }
                if (request.Version == Volatile.Read(ref _version)) request.Done(image);
            }
        }
        finally { if (initialized) CoUninitialize(); }
    }
    private static readonly Guid ImageListId = new("46EB5926-582E-4017-9FDF-E8998DAA0950");
    private static readonly object ImageListGate = new();
    private static readonly HashSet<string> MediaThumbnailExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".heic", ".tif", ".tiff", ".avif",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm"
    };
    private const int SmallImageList = 1;
    private const int LargeImageList = 0;
    private static readonly int[] DesktopImageLists = [SmallImageList, LargeImageList, 2];

    private static ImageSource? ReadDesktopIcon(IconKey key)
    {
        var info = new ShellFileInfo();
        nint pidl = 0;
        try
        {
            if (SHParseDisplayName(key.Path, 0, out pidl, 0, out _) < 0 || pidl == 0)
                return ReadAtSize(key) ?? Read(key.Path, key.Size);
            const uint flags = 0x4000 | 0x0100 | 0x0040 | 0x0020 | 0x0008;
            if (SHGetFileInfoItem(pidl, 0, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), flags) == 0)
                return ReadAtSize(key) ?? Read(key.Path, key.Size);

            var overlay = (uint)info.IconIndex >> 24;
            var index = info.IconIndex & 0xffffff;
            var style = 1u | (overlay << 8); // ILD_TRANSPARENT 与 INDEXTOOVERLAYMASK 在 Shell 内部合成角标。
            var dpi = 96 * DesktopDisplay.Dpi(Screen.PrimaryScreen!);
            // 图片与视频文件优先尝试系统缩略图预览（SIIGBF_THUMBNAILONLY），无缩略图时回退文件类型图标。
            if (overlay == 0 && key.Size > 0 && !Directory.Exists(key.Path) &&
                MediaThumbnailExtensions.Contains(Path.GetExtension(key.Path)) &&
                ReadAtSize(key, 0x0008) is { } thumbnail)
                return AtDpi(thumbnail, dpi);
            // 实测缩放后的系统槽位能精确匹配底图，但槽内的快捷方式角标大于 Explorer。
            var separateBadge = overlay != 0 && dpi > 96;
            foreach (var kind in DesktopImageLists)
                if (ReadImageListIcon(kind, index, separateBadge ? 1 : style, key.Size) is { } image)
                    return separateBadge ? ComposeDesktopIcon(image, key, overlay, dpi) : AtDpi(image, dpi);

            // 非标准槽位也按物理尺寸提取快捷方式底图，角标单独使用系统叠加层。
            if (key.Size > 0 && ReadAtSize(key, 0x0004 | 0x0001) is { } sized)
            {
                if ((sized.PixelWidth > key.Size || sized.PixelHeight > key.Size) && ReadAtSize(key) is { } exact)
                    sized = exact;
                return ComposeDesktopIcon(sized, key, overlay, dpi);
            }
            return ReadImageListIcon(2, index, style, 0) ?? FromIcon(info.Icon);
        }
        catch (Exception error) when (error is COMException or ArgumentException or ExternalException or System.ComponentModel.Win32Exception)
        {
            return ReadAtSize(key) ?? Read(key.Path, key.Size);
        }
        finally
        {
            if (info.Icon != 0) DestroyIcon(info.Icon);
            if (pidl != 0) Marshal.FreeCoTaskMem(pidl);
        }
    }

    private static BitmapSource? ReadImageListIcon(int kind, int index, uint flags, int exactSize)
    {
        var icon = GetListIcon(kind, index, flags, exactSize);
        try { return FromIcon(icon); }
        finally { if (icon != 0) DestroyIcon(icon); }
    }

    private static nint GetListIcon(int kind, int index, uint flags, int exactSize, uint overlay = 0)
    {
        // SHGetImageList 返回进程级共享 IImageList COM 对象，非多 STA 线程安全，必须串行访问。
        lock (ImageListGate)
        {
            if (SHGetImageList(kind, in ImageListId, out var list) < 0 || list == 0) return 0;
            try
            {
                var table = Marshal.ReadIntPtr(list);
                var getSize = Marshal.GetDelegateForFunctionPointer<GetImageListSize>(Marshal.ReadIntPtr(table, 16 * nint.Size));
                if (exactSize > 0 && (getSize(list, out var width, out var height) < 0 || width != exactSize || height != exactSize)) return 0;
                if (overlay != 0)
                {
                    var getOverlay = Marshal.GetDelegateForFunctionPointer<GetOverlayImage>(Marshal.ReadIntPtr(table, 31 * nint.Size));
                    if (getOverlay(list, (int)overlay, out index) < 0 || index < 0) return 0;
                }
                var getIcon = Marshal.GetDelegateForFunctionPointer<GetImageListIcon>(Marshal.ReadIntPtr(table, 10 * nint.Size));
                return getIcon(list, index, flags, out var icon) >= 0 ? icon : 0;
            }
            finally { Marshal.Release(list); }
        }
    }

    private static BitmapSource ComposeDesktopIcon(BitmapSource source, IconKey key, uint overlay, double dpi)
    {
        var size = key.Size;
        if (source.PixelWidth != size || source.PixelHeight != size)
            source = new TransformedBitmap(source, new ScaleTransform((double)size / source.PixelWidth, (double)size / source.PixelHeight));
        source = AtDpi(source, dpi);
        if (overlay == 0) return source;

        // 桌面中、大图标使用常规列表的角标资源，避免把超大槽中的角标一起缩放。
        var kind = size < 40 * dpi / 96 ? SmallImageList : LargeImageList;
        var badge = GetListIcon(kind, 0, 1, 0, overlay);
        if (badge == 0 && Path.GetExtension(key.Path).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var stock = new StockIconInfo { Size = (uint)Marshal.SizeOf<StockIconInfo>() };
            if (SHGetStockIconInfo(29, 0x100 | (kind == SmallImageList ? 1u : 0u), ref stock) >= 0) badge = stock.Icon;
        }
        if (badge == 0) return source;
        try
        {
            using var dib = DesktopDib.Create(size, size);
            if (dib == null) return source;
            var pixels = new int[size * size];
            source.CopyPixels(pixels, size * 4, 0);
            dib.Write(pixels);
            // Win11 中图标的箭头使用常规叠加层较小的绘制区域，125% 下外框约 14 像素。
            var slotSize = FromIcon(badge)?.PixelHeight ?? size;
            var badgeSize = Math.Min(size, kind == LargeImageList ? (int)Math.Round(slotSize * 0.8) : slotSize);
            var badgeHeight = kind == LargeImageList && dpi > 96 ? Math.Max(1, badgeSize - 1) : badgeSize;
            return DrawIconEx(dib.Dc, 0, size - badgeHeight, badge, badgeSize, badgeHeight, 0, 0, 3)
                ? dib.ToBitmap(dib.Read(), dpi) : source;
        }
        finally { DestroyIcon(badge); }
    }

    internal static BitmapSource AtDpi(BitmapSource source, double dpi)
    {
        if (source.Format != PixelFormats.Pbgra32) source = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        if (source.DpiX != dpi || source.DpiY != dpi)
        {
            var pixels = new int[source.PixelWidth * source.PixelHeight];
            source.CopyPixels(pixels, source.PixelWidth * 4, 0);
            source = BitmapSource.Create(source.PixelWidth, source.PixelHeight, dpi, dpi, PixelFormats.Pbgra32, null,
                pixels, source.PixelWidth * 4);
        }
        source.Freeze();
        return source;
    }

    private static BitmapSource? FromIcon(nint icon)
    {
        if (icon == 0) return null;
        var source = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        source.Freeze();
        return source;
    }

    // 只请求系统缩略图，无处理器时由预览面板保留文件信息，不放大通用图标。
    internal static BitmapSource? PreviewThumbnail(string path) => ReadAtSize(new(path, 512), 0x0008);

    private static BitmapSource? ReadAtSize(IconKey key, uint flags = 0x0004)
    {
        var iid = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromParsingName(key.Path, 0, in iid, out var factory) < 0 || factory == null) return null;
        try
        {
            // 原生桌面图标用实际像素尺寸请求，避免放大搜索列表用的缩略图。
            if (factory.GetImage(new(key.Size, key.Size), flags, out var bitmap) < 0 || bitmap == 0) return null;
            try
            {
                var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally { DeleteObject(bitmap); }
        }
        catch (Exception error) when (error is ArgumentException or COMException) { return null; }
        finally { Marshal.ReleaseComObject(factory); }
    }
    private static ImageSource? Read(string path, int size = 0)
    {
        var info = new ShellFileInfo();
        nint item = 0;
        try
        {
            nint result;
            if (path.StartsWith(@"shell:AppsFolder\", StringComparison.Ordinal) || path.StartsWith("::{", StringComparison.Ordinal))
            {
                // 注册应用属于 Shell 虚拟目录，图标通过其 PIDL 获取，不能当作普通文件路径。
                if (SHParseDisplayName(path, 0, out item, 0, out _) < 0 || item == 0) return null;
                result = SHGetFileInfoItem(item, 0, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), 0x109);
            }
            else result = SHGetFileInfoW(path, 0, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), 0x101);
            if (result == 0 || info.Icon == 0) return null;
            var sizing = size > 0 ? BitmapSizeOptions.FromWidthAndHeight(size, size) : BitmapSizeOptions.FromWidthAndHeight(32, 32);
            var source = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, sizing);
            source.Freeze();
            return source;
        }
        catch (Exception error) when (error is ArgumentException or ExternalException or System.ComponentModel.Win32Exception) { return null; }
        finally
        {
            if (info.Icon != 0) DestroyIcon(info.Icon);
            if (item != 0) Marshal.FreeCoTaskMem(item);
        }
    }
    public void Dispose()
    {
        lock (_gate) { CancelPending(); _pending.CompleteAdding(); }
    }
    private readonly record struct IconKey(string Path, int Size, bool Desktop = false);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetImageListIcon(nint imageList, int index, uint flags, out nint icon);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetImageListSize(nint imageList, out int width, out int height);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetOverlayImage(nint imageList, int overlay, out int index);
    [DllImport("shell32.dll")]
    private static extern int SHGetImageList(int size, in Guid iid, out nint imageList);
    [StructLayout(LayoutKind.Sequential)] private readonly record struct BitmapSize(int Width, int Height);
    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(BitmapSize size, uint flags, out nint bitmap);
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public nint Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StockIconInfo
    {
        public uint Size;
        public nint Icon;
        public int ImageIndex, IconIndex;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Path;
    }
    [DllImport("shell32.dll")] private static extern int SHGetStockIconInfo(int id, uint flags, ref StockIconInfo info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DrawIconEx(nint dc, int x, int y, nint icon, int width, int height, uint step, nint brush, uint flags);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfoW(string path, uint attributes, ref ShellFileInfo info, uint size, uint flags);
    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfoItem(nint item, uint attributes, ref ShellFileInfo info, uint size, uint flags);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, nint context, out nint item, uint attributesIn, out uint attributesOut);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint context, in Guid iid, out IShellItemImageFactory? factory);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);
}
