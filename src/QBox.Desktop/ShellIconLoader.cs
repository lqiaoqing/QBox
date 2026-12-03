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
    public bool TryGetCached(string path, out ImageSource? image, int size = 0, bool shortcutOverlay = false)
    {
        lock (_gate) return _cache.TryGetValue(new(path, size, shortcutOverlay), out image);
    }
    public void Load(string path, Action<ImageSource?> done, int size = 0, bool shortcutOverlay = false)
    {
        lock (_gate)
            if (!_pending.IsAddingCompleted) _pending.Add((new(path, size, shortcutOverlay), done, _version));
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
                var key = request.Key;
                image = (key.ShortcutOverlay ? Read(key.Path, key.Size, shortcutOverlay: true) : null)
                    ?? (key.Size > 0 ? ReadAtSize(key) : null) ?? Read(key.Path);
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
    private static ImageSource? Read(string path, int size = 32, bool shortcutOverlay = false)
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
            else
            {
                // SHGFI_LINKOVERLAY 让 Shell 绘制快捷方式徽标，避免接管后散放项变成普通图标。
                var flags = shortcutOverlay ? 0x8100u : 0x101u;
                result = SHGetFileInfoW(path, 0, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), flags);
            }
            if (result == 0 || info.Icon == 0) return null;
            var source = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(size, size));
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
    private readonly record struct IconKey(string Path, int Size, bool ShortcutOverlay);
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
