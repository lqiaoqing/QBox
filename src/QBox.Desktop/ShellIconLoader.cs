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
    private static readonly Guid ImageListId = new("46EB5926-582E-4017-9FDF-E8998DAA0950");
    private static readonly int[] DesktopImageLists = [1, 0, 2];

    private static ImageSource? ReadDesktopIcon(IconKey key)
    {
        var info = new ShellFileInfo();
        nint pidl = 0;
        try
        {
            if (SHParseDisplayName(key.Path, 0, out pidl, 0, out _) < 0 || pidl == 0) return Read(key.Path);
            const uint flags = 0x4000 | 0x0100 | 0x0040 | 0x0020 | 0x0008;
            if (SHGetFileInfoItem(pidl, 0, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), flags) == 0)
                return Read(key.Path);

            var overlay = (uint)info.IconIndex >> 24;
            var index = info.IconIndex & 0xffffff;
            var style = 1u | (overlay << 8); // ILD_TRANSPARENT 与 INDEXTOOVERLAYMASK 在 Shell 内部合成角标。
            foreach (var kind in DesktopImageLists)
                if (ReadImageListIcon(kind, index, style, key.Size) is { } image) return image;

            // 普通项目优先按请求尺寸提取，避免使用包含大量留白的 256 像素系统槽位。
            if (overlay == 0 && ReadAtSize(key) is { } sized) return sized;
            return ReadImageListIcon(4, index, style, key.Size) ??
                ReadImageListIcon(2, index, style, 0) ?? FromIcon(info.Icon);
        }
        catch (Exception error) when (error is COMException or ArgumentException) { return Read(key.Path); }
        finally
        {
            if (info.Icon != 0) DestroyIcon(info.Icon);
            if (pidl != 0) Marshal.FreeCoTaskMem(pidl);
        }
    }

    private static BitmapSource? ReadImageListIcon(int kind, int index, uint flags, int minimumSize)
    {
        if (SHGetImageList(kind, in ImageListId, out var list) < 0 || list == 0) return null;
        nint icon = 0;
        try
        {
            var table = Marshal.ReadIntPtr(list);
            // 图像列表会跟随系统 DPI，先查真实槽位尺寸再决定是否使用。
            var getSize = Marshal.GetDelegateForFunctionPointer<GetImageListSize>(Marshal.ReadIntPtr(table, 16 * nint.Size));
            if (getSize(list, out var width, out var height) < 0 || Math.Min(width, height) < minimumSize) return null;
            var getIcon = Marshal.GetDelegateForFunctionPointer<GetImageListIcon>(Marshal.ReadIntPtr(table, 10 * nint.Size));
            return getIcon(list, index, flags, out icon) >= 0 ? FromIcon(icon) : null;
        }
        finally
        {
            if (icon != 0) DestroyIcon(icon);
            Marshal.Release(list);
        }
    }

    private static BitmapSource? FromIcon(nint icon)
    {
        if (icon == 0) return null;
        var source = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        source.Freeze();
        return source;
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
    private delegate int GetImageListSize(nint imageList, out int width, out int height);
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
