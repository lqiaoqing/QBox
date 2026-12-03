using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using QBox.Core.Organization;
using QBox.Windows.Applications;

namespace QBox.Windows;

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

    public static DesktopIcon[] Read(IReadOnlySet<string>? deselect = null) => ShellApartment.Run(() => ReadView(deselect));

    private static DesktopIcon[] ReadView(IReadOnlySet<string>? deselect)
    {
        var iconList = DesktopIconVisibility.FindIconList();
        var origin = new Point();
        if (iconList == 0 || !ClientToScreen(iconList, ref origin)) throw new IOException("无法找到 Explorer 桌面视图");
        var type = Type.GetTypeFromCLSID(ShellWindowsClass) ?? throw new IOException("无法访问 Explorer 桌面");
        object windows = Activator.CreateInstance(type) ?? throw new IOException("无法访问 Explorer 桌面");
        object? browser = null;
        object? view = null;
        object? dispatch = null;
        nint desktop = 0;
        try
        {
            // 桌面命名空间还包含磁盘等非桌面图标，必须按 Explorer 当前视图逐项读取。
            object location = 0;
            object root = null!;
            int handle;
            dispatch = ((dynamic)windows).FindWindowSW(ref location, ref root, 8, out handle, 1);
            if (dispatch is not IServiceProvider service) throw new IOException("无法访问 Explorer 桌面浏览器");
            var serviceId = TopLevelBrowser;
            var browserId = typeof(IShellBrowser).GUID;
            Marshal.ThrowExceptionForHR(service.QueryService(ref serviceId, ref browserId, out browser));
            Marshal.ThrowExceptionForHR(((IShellBrowser)browser!).QueryActiveShellView(out view));
            var folder = (IFolderView)view!;
            Marshal.ThrowExceptionForHR(folder.ItemCount(AllItems, out var count));
            Marshal.ThrowExceptionForHR(folder.GetSpacing(out var spacing));
            var size = ReadIconSize(view!);
            if (count < 0 || spacing.X <= 0 || spacing.Y <= 0 || size <= 0)
                throw new IOException("Explorer 未返回有效的桌面图标布局");
            Marshal.ThrowExceptionForHR(SHGetSpecialFolderLocation(0, 0, out desktop));
            var results = new List<DesktopIcon>(count);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var geometry = DesktopListViewGeometry.Open(iconList, origin.X, origin.Y);
            var focused = deselect is { Count: > 0 } && folder.GetFocusedItem(out var focusedIndex) >= 0 ? focusedIndex : -1;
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
                        // 拖放完成后收起所拖项目展开的文件名，避免把邻近图标算入裁剪区域。
                        var clearSelection = deselect?.Contains(target) == true;
                        if (clearSelection) Marshal.ThrowExceptionForHR(folder.SelectItem(index, 0));
                        var position = new DesktopIconPosition(point.X + origin.X, point.Y + origin.Y, spacing.X, spacing.Y, size);
                        results.Add(new(name, target, physical && Directory.Exists(target), !physical, position,
                            geometry?.Read(index, position.X, position.Y, size, clearSelection && index == focused)));
                    }
                    finally { Marshal.FreeCoTaskMem(full); }
                }
                finally { Marshal.FreeCoTaskMem(child); }
            }
            if (DesktopIconVisibility.FindIconList() != iconList || DesktopIconVisibility.ReadIconCount(iconList) != count)
                throw new IOException("读取期间 Explorer 桌面视图发生了变化");
            return [.. results];
        }
        finally
        {
            if (desktop != 0) Marshal.FreeCoTaskMem(desktop);
            if (view != null) Marshal.ReleaseComObject(view);
            if (browser != null) Marshal.ReleaseComObject(browser);
            if (dispatch != null) Marshal.ReleaseComObject(dispatch);
            Marshal.ReleaseComObject(windows);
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
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("shell32.dll")] private static extern int SHGetSpecialFolderLocation(nint window, int folder, out nint pidl);
    [DllImport("shell32.dll")] private static extern nint ILCombine(nint parent, nint child);
    [DllImport("shell32.dll")] private static extern int SHGetNameFromIDList(nint pidl, uint style, [MarshalAs(UnmanagedType.LPWStr)] out string name);
}
