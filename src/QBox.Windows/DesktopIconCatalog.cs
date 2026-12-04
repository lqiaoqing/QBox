using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using QBox.Core.Organization;
using QBox.Windows.Applications;

namespace QBox.Windows;

public sealed record DesktopIconMetrics(string FontFamily, double FontSize, int FontWeight, bool Italic, bool Wrap,
    int CellWidth, int CellHeight, int IconSize, int OriginX, int OriginY, int IconOffsetX = 0, int IconOffsetY = 5);
public sealed record DesktopIconSnapshot(nint NativeView, DesktopIconMetrics Metrics, DesktopIcon[] Icons, int NativeItemCount = -1);

[SupportedOSPlatform("windows")]
public static class DesktopIconCatalog
{
    private static readonly Guid ShellWindowsClass = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid TopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private static readonly Guid FolderView2 = new("1AF3A467-214F-4298-908E-06B03E0B39F9");
    private const uint AllItems = 2;
    private const uint DisplayName = 0;
    private const uint ParsingName = 0x80028000;
    private const uint FileSystemPath = 0x80058000;

    private const string ExplorerSettings = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    public static DesktopIconSnapshot Read() => ShellApartment.Run(() => ReadView(false));
    public static DesktopIconSnapshot ReadWithPendingFiles() => ShellApartment.Run(() => ReadView(true));

    private static DesktopIconSnapshot ReadView(bool includePendingFiles)
    {
        var iconList = NativeDesktopGuard.FindIconList();
        var origin = new Point();
        if (iconList == 0 || !ClientToScreen(iconList, ref origin)) throw new IOException("无法找到 Explorer 桌面视图");
        return WithDesktopView<DesktopIconSnapshot>(view => ReadViewItems(view, iconList, origin, includePendingFiles));
    }

    public static T WithDesktopView<T>(Func<object, T> read)
    {
        var type = Type.GetTypeFromCLSID(ShellWindowsClass) ?? throw new IOException("无法访问 Explorer 桌面");
        object windows = Activator.CreateInstance(type) ?? throw new IOException("无法访问 Explorer 桌面");
        object? browser = null;
        object? view = null;
        object? dispatch = null;
        try
        {
            // SWC_DESKTOP 返回真实桌面浏览器，供目录读取和背景菜单共用。
            object location = 0;
            object root = null!;
            int handle;
            dispatch = ((dynamic)windows).FindWindowSW(ref location, ref root, 8, out handle, 1);
            if (dispatch is not IServiceProvider service) throw new IOException("无法访问 Explorer 桌面浏览器");
            var serviceId = TopLevelBrowser;
            var browserId = typeof(IShellBrowser).GUID;
            Marshal.ThrowExceptionForHR(service.QueryService(ref serviceId, ref browserId, out browser));
            Marshal.ThrowExceptionForHR(((IShellBrowser)browser!).QueryActiveShellView(out view));
            return read(view ?? throw new IOException("Explorer 未返回活动桌面视图"));
        }
        finally
        {
            if (view != null) Marshal.ReleaseComObject(view);
            if (browser != null) Marshal.ReleaseComObject(browser);
            if (dispatch != null) Marshal.ReleaseComObject(dispatch);
            Marshal.ReleaseComObject(windows);
        }
    }

    private static DesktopIconSnapshot ReadViewItems(object view, nint iconList, Point origin, bool includePendingFiles)
    {
        nint desktop = 0;
        try
        {
            var folder = (IFolderView)view!;
            Marshal.ThrowExceptionForHR(folder.ItemCount(AllItems, out var count));
            Marshal.ThrowExceptionForHR(folder.GetSpacing(out var spacing));
            var logicalSize = ReadIconSize(view!);
            if (count < 0 || spacing.X <= 0 || spacing.Y <= 0 || logicalSize <= 0)
                throw new IOException("Explorer 未返回有效的桌面图标布局");
            // IFolderView2 返回 96 DPI 的图标尺寸，IFolderView 的落点和间距已经是物理像素。
            var dpi = GetDpiForWindow(iconList);
            var dpiScale = (dpi == 0 ? 96 : dpi) / 96.0;
            var size = (int)Math.Round(logicalSize * dpiScale, MidpointRounding.AwayFromZero);
            Marshal.ThrowExceptionForHR(SHGetSpecialFolderLocation(0, 0, out desktop));
            var results = new List<DesktopIcon>(count);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var geometry = DesktopListViewGeometry.Open(iconList, origin.X, origin.Y);
            for (var index = 0; index < count; index++)
            {
                Marshal.ThrowExceptionForHR(folder.Item(index, out var child));
                try
                {
                    Marshal.ThrowExceptionForHR(folder.GetItemPosition(child, out var point));
                    var full = ILCombine(desktop, child);
                    if (full == 0) throw new IOException("无法解析桌面图标");
                    try
                    {
                        var physical = SHGetNameFromIDList(full, FileSystemPath, out var target) >= 0;
                        if (!physical) Marshal.ThrowExceptionForHR(SHGetNameFromIDList(full, ParsingName, out target));
                        Marshal.ThrowExceptionForHR(SHGetNameFromIDList(full, DisplayName, out var name));
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(target) || !paths.Add(target))
                            throw new IOException("Explorer 返回了无法唯一识别的桌面图标");
                        var position = new DesktopIconPosition(point.X + origin.X, point.Y + origin.Y, spacing.X, spacing.Y, size);
                        results.Add(ReadIcon(name, target, physical, position) with { NativeBounds = geometry?.Read(index, position.X, position.Y, size) });
                    }
                    finally { Marshal.FreeCoTaskMem(full); }
                }
                finally { Marshal.FreeCoTaskMem(child); }
            }
            if (NativeDesktopGuard.FindIconList() != iconList || NativeDesktopGuard.ReadIconCount(iconList) != count)
                throw new IOException("读取期间 Explorer 桌面视图发生了变化");
            var metrics = ReadSystemIconMetrics(spacing, size, origin, 0, 0);
            if (includePendingFiles) MergePendingFiles(results, paths, metrics);
            return new(iconList, metrics, [.. results], count);
        }
        finally
        {
            if (desktop != 0) Marshal.FreeCoTaskMem(desktop);
        }
    }

    public static void PositionIcons(DesktopIconSnapshot snapshot, IReadOnlyDictionary<string, DesktopLoosePosition> positions)
    {
        if (positions.Count == 0) return;
        ShellApartment.Run(() => WithDesktopView(view =>
        {
            if (NativeDesktopGuard.FindIconList() != snapshot.NativeView) return false;
            var folder = (IFolderView)view;
            if (folder.GetAutoArrange() == 0) return false;
            Marshal.ThrowExceptionForHR(folder.ItemCount(AllItems, out var count));
            var children = new List<nint>();
            var points = new List<Point>();
            Marshal.ThrowExceptionForHR(SHGetSpecialFolderLocation(0, 0, out var desktop));
            try
            {
                for (var index = 0; index < count; index++)
                {
                    Marshal.ThrowExceptionForHR(folder.Item(index, out var child));
                    try
                    {
                        var full = ILCombine(desktop, child);
                        if (full == 0) continue;
                        try
                        {
                            if (SHGetNameFromIDList(full, FileSystemPath, out var target) < 0 &&
                                SHGetNameFromIDList(full, ParsingName, out target) < 0) continue;
                            if (!positions.TryGetValue(target, out var slot)) continue;
                            children.Add(child);
                            child = 0;
                            points.Add(new Point { X = slot.X - snapshot.Metrics.OriginX, Y = slot.Y - snapshot.Metrics.OriginY });
                        }
                        finally { Marshal.FreeCoTaskMem(full); }
                    }
                    finally { if (child != 0) Marshal.FreeCoTaskMem(child); }
                }
                if (children.Count != 0)
                    Marshal.ThrowExceptionForHR(folder.SelectAndPositionItems((uint)children.Count, children.ToArray(), points.ToArray(), 0x80));
            }
            finally
            {
                foreach (var child in children) Marshal.FreeCoTaskMem(child);
                Marshal.FreeCoTaskMem(desktop);
            }
            return true;
        }));
    }

    private static void MergePendingFiles(List<DesktopIcon> items, HashSet<string> known, DesktopIconMetrics metrics)
    {
        // 文件系统通知可能先于 Explorer 完成枚举，待显示的新项目在下一次几何读取时再进入裁剪。
        items.RemoveAll(item =>
        {
            if (item.IsShellItem) return false;
            try { _ = File.GetAttributes(item.Target); return false; }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        });
        var hidden = Equals(Registry.GetValue(ExplorerSettings, "Hidden", 2), 1);
        var system = Equals(Registry.GetValue(ExplorerSettings, "ShowSuperHidden", 0), 1);
        var desktops = new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory) };
        var position = new DesktopIconPosition(metrics.OriginX, metrics.OriginY, metrics.CellWidth, metrics.CellHeight, metrics.IconSize);
        var options = new EnumerationOptions { AttributesToSkip = (hidden ? 0 : FileAttributes.Hidden) |
            (system ? 0 : FileAttributes.System), IgnoreInaccessible = true };
        foreach (var path in desktops.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase)
                     .SelectMany(directory => Directory.EnumerateFileSystemEntries(directory, "*", options)))
        {
            if (!known.Add(path) || Path.GetFileName(path).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
            var name = Path.GetFileName(path);
            if (SHParseDisplayName(path, 0, out var pidl, 0, out _) >= 0 && pidl != 0)
            {
                try
                {
                    if (SHGetNameFromIDList(pidl, DisplayName, out var title) >= 0 && title.Length != 0) name = title;
                }
                finally { Marshal.FreeCoTaskMem(pidl); }
            }
            items.Add(ReadIcon(name, path, true, position) with { HasNativePosition = false });
        }
    }

    private static DesktopIcon ReadIcon(string name, string path, bool physical, DesktopIconPosition position)
    {
        if (!physical) return new(name, path, false, true, position);
        try
        {
            var directory = File.GetAttributes(path).HasFlag(FileAttributes.Directory);
            FileSystemInfo info = directory ? new DirectoryInfo(path) : new FileInfo(path);
            return new(name, path, directory, false, position, info is FileInfo file ? file.Length : 0,
                info.CreationTimeUtc, info.LastWriteTimeUtc);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(name, path, Directory.Exists(path), false, position);
        }
    }

    private static DesktopIconMetrics ReadSystemIconMetrics(Point spacing, int size, Point origin, int offsetX, int offsetY)
    {
        if (!ReadIconTitleFont(0x001F, (uint)Marshal.SizeOf<LogFont>(), out var font, 0) || string.IsNullOrEmpty(font.FaceName))
            throw new IOException("无法读取系统桌面图标字体");
        var dpi = GetDpiForSystem();
        // LOGFONT 以系统 DPI 表示，画布使用 DIP 再由所在屏幕转换为像素。
        var fontSize = Math.Abs(font.Height) * 96.0 / Math.Max(dpi, 96);
        return new(font.FaceName, fontSize, font.Weight, font.Italic != 0,
            !ReadIconTitleWrap(0x0019, 0, out var wrap, 0) || wrap != 0,
            spacing.X, spacing.Y, size, origin.X, origin.Y, offsetX, offsetY);
    }

    private static int ReadIconSize(object view)
    {
        var unknown = Marshal.GetIUnknownForObject(view);
        try
        {
            var iid = FolderView2;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in iid, out var pointer));
            try
            {
                // Windows SDK 的 IFolderView2 在 IUnknown 及 IFolderView 后第 20 个方法返回原生图标大小。
                const int getViewModeAndIconSize = 3 + 14 + 19;
                var vtable = Marshal.ReadIntPtr(pointer);
                var method = Marshal.ReadIntPtr(vtable, getViewModeAndIconSize * nint.Size);
                var getSize = Marshal.GetDelegateForFunctionPointer<GetViewModeAndIconSize>(method);
                Marshal.ThrowExceptionForHR(getSize(pointer, out _, out var size));
                return size;
            }
            finally { Marshal.Release(pointer); }
        }
        finally { Marshal.Release(unknown); }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetViewModeAndIconSize(nint self, out int mode, out int size);

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig] int QueryService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object? result);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        [PreserveSig] int GetWindow(out nint window);
        [PreserveSig] int ContextSensitiveHelp(int enter);
        [PreserveSig] int InsertMenusSB(nint menu, nint widths);
        [PreserveSig] int SetMenuSB(nint menu, nint oleMenu, nint active);
        [PreserveSig] int RemoveMenusSB(nint menu);
        [PreserveSig] int SetStatusTextSB(nint text);
        [PreserveSig] int EnableModelessSB(int enable);
        [PreserveSig] int TranslateAcceleratorSB(nint message, ushort id);
        [PreserveSig] int BrowseObject(nint pidl, uint flags);
        [PreserveSig] int GetViewStateStream(uint mode, out nint stream);
        [PreserveSig] int GetControlWindow(uint id, out nint window);
        [PreserveSig] int SendControlMsg(uint id, uint message, nint wParam, nint lParam, out nint result);
        [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out object? view);
    }

    [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFolderView
    {
        [PreserveSig] int GetCurrentViewMode(out uint mode);
        [PreserveSig] int SetCurrentViewMode(uint mode);
        [PreserveSig] int GetFolder(ref Guid iid, out nint folder);
        [PreserveSig] int Item(int index, out nint pidl);
        [PreserveSig] int ItemCount(uint flags, out int count);
        [PreserveSig] int Items(uint flags, ref Guid iid, out nint items);
        [PreserveSig] int GetSelectionMarkedItem(out int index);
        [PreserveSig] int GetFocusedItem(out int index);
        [PreserveSig] int GetItemPosition(nint pidl, out Point position);
        [PreserveSig] int GetSpacing(out Point spacing);
        [PreserveSig] int GetDefaultSpacing(out Point spacing);
        [PreserveSig] int GetAutoArrange();
        [PreserveSig] int SelectItem(int index, uint flags);
        [PreserveSig] int SelectAndPositionItems(uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] nint[] items,
            [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] Point[] positions, uint flags);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LogFont
    {
        public int Height, Width, Escapement, Orientation, Weight;
        public byte Italic, Underline, StrikeOut, CharacterSet, OutPrecision, ClipPrecision, Quality, PitchAndFamily;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FaceName;
    }
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool ReadIconTitleFont(uint action, uint size, out LogFont font, uint flags);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool ReadIconTitleWrap(uint action, uint size, out int wrap, uint flags);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("shell32.dll")] private static extern int SHGetSpecialFolderLocation(nint window, int folder, out nint pidl);
    [DllImport("shell32.dll")] private static extern nint ILCombine(nint parent, nint child);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, nint bindContext, out nint pidl, uint requested, out uint attributes);
    [DllImport("shell32.dll")] private static extern int SHGetNameFromIDList(nint pidl, uint style, [MarshalAs(UnmanagedType.LPWStr)] out string name);
}
