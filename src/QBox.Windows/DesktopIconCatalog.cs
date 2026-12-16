using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using QBox.Core.Organization;
using QBox.Windows.Applications;

namespace QBox.Windows;

public sealed record DesktopIconMetrics(string FontFamily, double FontSize, int FontWeight, bool Italic, bool Wrap,
    int CellWidth, int CellHeight, int IconSize, int OriginX, int OriginY, int IconOffsetX = 0, int IconOffsetY = 5, double Scale = 1);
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
            // 切换显示缩放后，Explorer 列表句柄可能仍报告进程启动时的 DPI，网格却已按主屏重排。
            var monitor = MonitorFromPoint(default, 1);
            var dpi = GetDpiForMonitor(monitor, 0, out var desktopDpi, out _) >= 0 ? desktopDpi : GetDpiForWindow(iconList);
            var dpiScale = (dpi == 0 ? 96 : dpi) / 96.0;
            var size = (int)Math.Round(logicalSize * dpiScale, MidpointRounding.AwayFromZero);
            Marshal.ThrowExceptionForHR(SHGetSpecialFolderLocation(0, 0, out desktop));
            var results = new List<(string Name, string Target, bool Physical, int X, int Y)>(count);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            (int X, int Y)? firstPosition = null;
            for (var index = 0; index < count; index++)
            {
                Marshal.ThrowExceptionForHR(folder.Item(index, out var child));
                try
                {
                    Marshal.ThrowExceptionForHR(folder.GetItemPosition(child, out var point));
                    firstPosition ??= (point.X, point.Y);
                    var full = ILCombine(desktop, child);
                    if (full == 0) throw new IOException("无法解析桌面图标");
                    try
                    {
                        var physical = SHGetNameFromIDList(full, FileSystemPath, out var target) >= 0;
                        if (!physical) Marshal.ThrowExceptionForHR(SHGetNameFromIDList(full, ParsingName, out target));
                        Marshal.ThrowExceptionForHR(SHGetNameFromIDList(full, DisplayName, out var name));
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(target) || !paths.Add(target))
                            throw new IOException("Explorer 返回了无法唯一识别的桌面图标");
                        results.Add((name, target, physical, point.X + origin.X, point.Y + origin.Y));
                    }
                    finally { Marshal.FreeCoTaskMem(full); }
                }
                finally { Marshal.FreeCoTaskMem(child); }
            }
            if (NativeDesktopGuard.FindIconList() != iconList || NativeDesktopGuard.ReadIconCount(iconList) != count)
                throw new IOException("读取期间 Explorer 桌面视图发生了变化");
            var (cellWidth, cellHeight) = NormalizeSpacing(spacing.X, spacing.Y, size, dpiScale,
                results.Select(item => (item.X, item.Y)).ToArray());
            var icons = results.Select(item => ReadIcon(item.Name, item.Target, item.Physical,
                new DesktopIconPosition(item.X, item.Y, cellWidth, cellHeight, size))).ToList();
            var (offsetX, offsetY) = ReadIconOffset(iconList, firstPosition, cellWidth, size, dpiScale);
            var metrics = ReadSystemIconMetrics(new Point { X = cellWidth, Y = cellHeight }, size, origin, offsetX, offsetY);
            if (includePendingFiles) MergePendingFiles(icons, paths, metrics);
            return new(iconList, metrics with { Scale = dpiScale }, [.. icons], count);
        }
        finally
        {
            if (desktop != 0) Marshal.FreeCoTaskMem(desktop);
        }
    }

    private static void MergePendingFiles(List<DesktopIcon> items, HashSet<string> known, DesktopIconMetrics metrics)
    {
        // 隐藏 SysListView32 后，Explorer 可能延迟列出普通新文件；文件事件以桌面目录为准，虚拟项仍从 Shell 视图读取。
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
        var options = new EnumerationOptions { AttributesToSkip = (hidden ? 0 : FileAttributes.Hidden) |
            (system ? 0 : FileAttributes.System), IgnoreInaccessible = true };
        foreach (var path in desktops.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase)
                     .SelectMany(directory => Directory.EnumerateFileSystemEntries(directory, "*", options)))
        {
            if (!known.Add(path) || Path.GetFileName(path).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
            items.Add(ReadPendingIcon(path, metrics));
        }
    }

    public static DesktopIcon ReadPendingIcon(string path, DesktopIconMetrics metrics)
    {
        var name = Path.GetFileName(path);
        if (SHParseDisplayName(path, 0, out var pidl, 0, out _) >= 0 && pidl != 0)
        {
            try
            {
                if (SHGetNameFromIDList(pidl, DisplayName, out var title) >= 0 && title.Length != 0) name = title;
            }
            finally { Marshal.FreeCoTaskMem(pidl); }
        }
        var position = new DesktopIconPosition(metrics.OriginX, metrics.OriginY, metrics.CellWidth, metrics.CellHeight, metrics.IconSize);
        return ReadIcon(name, path, true, position) with { HasNativePosition = false };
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

    /// <summary>
    /// 部分高 DPI 环境下 IFolderView.GetSpacing 返回未缩放的 96-DPI 值（如 200% 缩放仍返回 75×102），
    /// 结合实际图标坐标间距与图标像素尺寸校准为真实物理网格步长，避免格子过窄导致图标被压扁。
    /// </summary>
    public static (int CellWidth, int CellHeight) NormalizeSpacing(
        int spacingX, int spacingY, int iconSize, double dpiScale, IReadOnlyList<(int X, int Y)> positions)
    {
        if (dpiScale <= 1.05 || spacingX <= 0 || spacingY <= 0) return (spacingX, spacingY);
        // 若 GetSpacing 已明显大于当前 DPI 下图标与标签所需空间，说明已是缩放后的物理步长，
        // 避免图标碰巧隔列/隔行摆放时被误判为未缩放并重复乘以 dpiScale。
        var minScaledWidth = iconSize + (int)Math.Round(20 * dpiScale, MidpointRounding.AwayFromZero);
        var minScaledHeight = iconSize + (int)Math.Round(36 * dpiScale, MidpointRounding.AwayFromZero);
        if (spacingX >= minScaledWidth && spacingY >= minScaledHeight) return (spacingX, spacingY);

        var scaledX = (int)Math.Round(spacingX * dpiScale, MidpointRounding.AwayFromZero);
        var scaledY = (int)Math.Round(spacingY * dpiScale, MidpointRounding.AwayFromZero);

        var observedDx = MinPositiveStep(positions.Select(p => p.X));
        var observedDy = MinPositiveStep(positions.Select(p => p.Y));

        // 若实际坐标步长明显更接近放大后的值，或原值连图标本身都放不下，则判定 GetSpacing 未缩放。
        var unscaledByX = observedDx > 0
            ? Math.Abs(observedDx - scaledX) < Math.Abs(observedDx - spacingX) && scaledX >= iconSize
            : spacingX <= iconSize && scaledX > iconSize;
        var unscaledByY = observedDy > 0
            ? Math.Abs(observedDy - scaledY) < Math.Abs(observedDy - spacingY) && scaledY >= iconSize
            : unscaledByX && spacingY <= iconSize + 20;

        var useScaled = unscaledByX || unscaledByY;
        return useScaled ? (scaledX, scaledY) : (spacingX, spacingY);
    }

    private static int MinPositiveStep(IEnumerable<int> values)
    {
        var sorted = values.Distinct().OrderBy(v => v).ToArray();
        var min = int.MaxValue;
        for (var i = 1; i < sorted.Length; i++)
        {
            var diff = sorted[i] - sorted[i - 1];
            if (diff > 16 && diff < min) min = diff;
        }
        return min == int.MaxValue ? 0 : min;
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

    private static (int OffsetX, int OffsetY) ReadIconOffset(nint iconList, (int X, int Y)? firstPosition,
        int cellWidth, int iconSize, double dpiScale)
    {
        var fallbackY = (int)Math.Round(4 * dpiScale);
        if (firstPosition is not { } pos || GetWindowThreadProcessId(iconList, out var pid) == 0 || pid == 0)
            return (0, fallbackY);
        var process = OpenProcess(0x0038, false, pid);
        if (process == 0) return (0, fallbackY);
        nint remote = 0;
        try
        {
            var size = (nuint)Marshal.SizeOf<NativeRect>();
            remote = VirtualAllocEx(process, 0, size, 0x3000, 4);
            if (remote == 0) return (0, fallbackY);
            // LVIR_ICON = 1：只读取第 0 个图标图形相对于网格锚点的真实像素偏移，避免不同 DPI 下硬编码偏移不准。
            var query = new NativeRect { Left = 1 };
            if (!WriteProcessMemory(process, remote, in query, size, out var written) || written != size)
                return (0, fallbackY);
            if (SendMessageTimeoutW(iconList, 0x100E, 0, remote, 0x0003, 200, out var result) == 0 || result == 0)
                return (0, fallbackY);
            if (!ReadProcessMemory(process, remote, out NativeRect iconRect, size, out var read) || read != size)
                return (0, fallbackY);
            var actualWidth = iconRect.Right - iconRect.Left;
            if (actualWidth <= 0) return (0, fallbackY);
            var offsetX = iconRect.Left - pos.X + (actualWidth - iconSize) / 2;
            var offsetY = iconRect.Top - pos.Y;
            if (Math.Abs(offsetX) > cellWidth || offsetY < -10 || offsetY > 40) return (0, fallbackY);
            return (offsetX, offsetY);
        }
        finally
        {
            if (remote != 0) VirtualFreeEx(process, remote, 0, 0x8000);
            CloseHandle(process);
        }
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
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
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
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeoutW(nint window, uint message, nint wp, nint lp, uint flags, uint timeout, out nint result);
    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint access, bool inherit, uint process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] private static extern nint VirtualAllocEx(nint process, nint address, nuint size, uint allocation, uint protection);
    [DllImport("kernel32.dll")] private static extern bool VirtualFreeEx(nint process, nint address, nuint size, uint freeType);
    [DllImport("kernel32.dll")] private static extern bool WriteProcessMemory(nint process, nint address, in NativeRect value, nuint size, out nuint written);
    [DllImport("kernel32.dll")] private static extern bool ReadProcessMemory(nint process, nint address, out NativeRect value, nuint size, out nuint read);
    [DllImport("shell32.dll")] private static extern int SHGetSpecialFolderLocation(nint window, int folder, out nint pidl);
    [DllImport("shell32.dll")] private static extern nint ILCombine(nint parent, nint child);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, nint bindContext, out nint pidl, uint requested, out uint attributes);
    [DllImport("shell32.dll")] private static extern int SHGetNameFromIDList(nint pidl, uint style, [MarshalAs(UnmanagedType.LPWStr)] out string name);
}
