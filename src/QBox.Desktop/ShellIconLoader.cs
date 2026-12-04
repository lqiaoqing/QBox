using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QBox.Desktop;

internal sealed class ShellIconLoader : IDisposable
{
    private readonly BlockingCollection<(IconKey Key, Action<ImageSource?> Done, long Version)> _pending = new();
    private readonly object _gate = new();
    private long _version;
    private readonly Dictionary<IconKey, ImageSource?> _cache = new();
    private const int MaxCacheEntries = 2048;
    public ShellIconLoader()
    {
        var thread = new Thread(Work) { IsBackground = true, Name = "QBox icons" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }
    public bool TryGetCached(string path, out ImageSource? image, int size = 0)
    {
        lock (_gate) return _cache.TryGetValue(new(path, size), out image);
    }
    public void Load(string path, Action<ImageSource?> done, int size = 0, bool desktop = false)
    {
        lock (_gate)
            if (!_pending.IsAddingCompleted) _pending.Add((new(path, size, desktop), done, _version));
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
            Interlocked.Increment(ref _version);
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
                image = request.Key.Desktop ? ReadDesktopIcon(request.Key) :
                    (request.Key.Size > 0 ? ReadAtSize(request.Key) : null) ?? Read(request.Key.Path);
                lock (_gate)
                {
                    if (_cache.Count >= MaxCacheEntries) _cache.Clear();
                    _cache[request.Key] = image;
                }
                if (request.Version == Volatile.Read(ref _version)) request.Done(image);
            }
        }
        finally { if (initialized) CoUninitialize(); }
    }
    private static ImageSource? ReadDesktopIcon(IconKey key)
    {
        var info = new ShellFileInfo();
        nint icon = 0, badge = 0, list = 0, pidl = 0;
        try
        {
            if (SHParseDisplayName(key.Path, 0, out pidl, 0, out _) < 0 || pidl == 0) return Read(key.Path);
            // 保留 Shell 返回的覆盖层索引，从对应尺寸的系统图标集中取得带角标的图形。
            const uint flags = 0x0008 | 0x0100 | 0x0040 | 0x0020;
            if (SHGetFileInfoItem(pidl, 0, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), flags) == 0)
                return Read(key.Path);
            var hints = key.Size <= 24 ? 1 : key.Size <= 36 ? 0 : key.Size <= 72 ? 2 : 4;
            var iid = new Guid("46EB5926-582E-4017-9FDF-E8998DAA0950");
            if (SHGetImageList(hints, in iid, out list) == 0)
            {
                var table = Marshal.ReadIntPtr(list);
                var getIcon = Marshal.GetDelegateForFunctionPointer<GetImageListIcon>(Marshal.ReadIntPtr(table, 10 * nint.Size));
                var overlay = (int)((uint)info.IconIndex >> 24);
                getIcon(list, info.IconIndex & 0xffffff, 1, out icon);
                if (icon != 0 && overlay != 0)
                {
                    var readOverlay = Marshal.GetDelegateForFunctionPointer<GetOverlayImage>(Marshal.ReadIntPtr(table, 31 * nint.Size));
                    if (readOverlay(list, overlay, out var index) == 0) getIcon(list, index, 1, out badge);
                }
            }
            var sourceIcon = icon != 0 ? icon : info.Icon;
            if (sourceIcon == 0) return null;
            var source = Imaging.CreateBitmapSourceFromHIcon(sourceIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            if (badge == 0) return source;
            return ComposeBadge(source, badge, key.Size);
        }
        catch (Exception error) when (error is COMException or ArgumentException) { return Read(key.Path); }
        finally
        {
            if (list != 0) Marshal.Release(list);
            if (icon != 0) DestroyIcon(icon);
            if (badge != 0) DestroyIcon(badge);
            if (info.Icon != 0) DestroyIcon(info.Icon);
            if (pidl != 0) Marshal.FreeCoTaskMem(pidl);
        }
    }

    private static ImageSource ComposeBadge(BitmapSource source, nint badge, int size)
    {
        var glyph = Imaging.CreateBitmapSourceFromHIcon(badge, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        var pixels = new FormatConvertedBitmap(glyph, PixelFormats.Bgra32, null, 0);
        var width = pixels.PixelWidth;
        var height = pixels.PixelHeight;
        var stride = width * 4;
        var values = new byte[stride * height];
        pixels.CopyPixels(values, stride, 0);
        var left = width;
        var top = height;
        var right = -1;
        var bottom = -1;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                if (values[y * stride + x * 4 + 3] == 0) continue;
                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x);
                bottom = Math.Max(bottom, y);
            }
        if (right < left || bottom < top) return source;
        var cropped = new CroppedBitmap(pixels, new(left, top, right - left + 1, bottom - top + 1));
        cropped.Freeze();
        // 按 Windows 11 桌面原生比例绘制左下角快捷方式角标，避免在缩放屏下显得过小或失真。
        var edge = Math.Max(10, Math.Round(size * 0.33));
        var group = new DrawingGroup();
        group.Children.Add(new ImageDrawing(source, new Rect(0, 0, size, size)));
        group.Children.Add(new ImageDrawing(cropped, new Rect(0, size - edge, edge, edge)));
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }
    private static ImageSource? ReadAtSize(IconKey key)
    {
        var iid = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromParsingName(key.Path, 0, in iid, out var factory) < 0 || factory == null) return null;
        try
        {
            // 原生桌面图标用实际像素尺寸请求，避免放大搜索列表用的缩略图。
            if (factory.GetImage(new(key.Size, key.Size), 0x0004, out var bitmap) < 0 || bitmap == 0) return null;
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
    private static ImageSource? Read(string path)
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
            var source = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(32, 32));
            source.Freeze();
            return source;
        }
        catch (Exception error) when (error is ArgumentException or System.Runtime.InteropServices.COMException) { return null; }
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
