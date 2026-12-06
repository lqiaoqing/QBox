using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace QBox.Desktop.Organization;

internal static class DesktopFileContextMenu
{
    private const uint FirstShellCommand = 1;
    private const uint LastShellCommand = 0x6FFF;
    private const uint ReleaseCommand = 0x7000;

    // WS_CHILD 桌面子窗口不能作为 SetForegroundWindow 目标；按 Win32 KB Q135788 统一借用本进程顶层窗口承接菜单焦点与 Esc/点击外部自动关闭。
    private static HwndSource ResolveMenuOwner(HwndSource fallback)
    {
        if (Application.Current?.MainWindow is { } main)
        {
            var handle = new WindowInteropHelper(main).Handle;
            if (handle != 0 && HwndSource.FromHwnd(handle) is { } top) return top;
        }
        return fallback;
    }

    internal static bool Show(HwndSource source, IReadOnlyList<string> targets, int x, int y, Action? release)
    {
        if (targets.Count == 0) return false;
        var owner = ResolveMenuOwner(source);
        var items = new nint[targets.Count];
        nint popup = 0;
        IShellFolder? parent = null;
        IContextMenu? shell = null;
        try
        {
            var folderId = typeof(IShellFolder).GUID;
            var menuId = typeof(IContextMenu).GUID;
            for (var index = 0; index < items.Length; index++)
                if (SHParseDisplayName(targets[index], 0, out items[index], 0, out _) < 0 || items[index] == 0) return false;
            var children = items;
            if (targets.Count == 1 || (targets.All(Path.IsPathFullyQualified) &&
                targets.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1))
            {
                if (SHBindToParent(items[0], in folderId, out parent, out _) < 0 || parent == null) return false;
                children = items.Select(ILFindLastID).ToArray();
            }
            // 用户桌面和公共桌面的混合选区统一交给桌面命名空间处理。
            else if (SHGetDesktopFolder(out parent) < 0 || parent == null) return false;
            if (parent.GetUIObjectOf(owner.Handle, (uint)children.Length, children, in menuId, 0, out shell) < 0 ||
                shell == null) return false;
            popup = CreatePopupMenu();
            if (popup == 0) return false;
            var result = shell.QueryContextMenu(popup, 0, FirstShellCommand, LastShellCommand, 0);
            if (result < 0) return false;
            if (release != null)
            {
                if ((result & 0xffff) != 0) AppendMenuW(popup, 0x0800, 0, null);
                AppendMenuW(popup, 0, ReleaseCommand, "放回桌面");
            }

            var receiver3 = shell as IContextMenu3;
            var receiver2 = receiver3 == null ? shell as IContextMenu2 : null;
            // 子菜单和自绘项目由 Shell 扩展处理，窗口钩子仅在此菜单会话期间接收对应消息。
            nint ForwardMessage(nint window, int message, nint wp, nint lp, ref bool handled)
            {
                if (message is not (0x0117 or 0x002B or 0x002C or 0x0120)) return 0;
                if (message is 0x002B or 0x002C && wp != 0) return 0;
                if (receiver3 != null && receiver3.HandleMenuMsg2((uint)message, wp, lp, out var reply) == 0)
                {
                    handled = true;
                    return reply;
                }
                handled = message != 0x0120 && receiver2?.HandleMenuMsg((uint)message, wp, lp) == 0;
                return 0;
            }

            uint command;
            SetForegroundWindow(owner.Handle);
            owner.AddHook(ForwardMessage);
            try
            {
                command = TrackPopupMenuEx(popup, 0x0102, x, y, owner.Handle, 0);
            }
            finally
            {
                owner.RemoveHook(ForwardMessage);
                PostMessageW(owner.Handle, 0, 0, 0);
            }
            if (command == ReleaseCommand) release?.Invoke();
            else if (command >= FirstShellCommand && command <= LastShellCommand)
            {
                var invoke = new InvokeInfo { Size = Marshal.SizeOf<InvokeInfo>(), Window = owner.Handle,
                    Verb = (nint)(command - FirstShellCommand), Show = 1 };
                shell.InvokeCommand(ref invoke);
            }
            return true;
        }
        catch (Exception error) when (error is COMException or InvalidCastException or ArgumentException) { return false; }
        finally
        {
            if (popup != 0) DestroyMenu(popup);
            if (shell != null) Marshal.ReleaseComObject(shell);
            if (parent != null) Marshal.ReleaseComObject(parent);
            foreach (var item in items)
                if (item != 0) Marshal.FreeCoTaskMem(item);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InvokeInfo
    {
        public int Size;
        public uint Mask;
        public nint Window, Verb, Parameters, Directory;
        public int Show;
        public uint HotKey;
        public nint Icon;
    }

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        void ParseDisplayName();
        void EnumObjects();
        void BindToObject();
        void BindToStorage();
        void CompareIDs();
        void CreateViewObject();
        void GetAttributesOf();
        [PreserveSig] int GetUIObjectOf(nint owner, uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] nint[] children,
            in Guid iid, nint reserved, [MarshalAs(UnmanagedType.Interface)] out IContextMenu? menu);
    }

    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(nint menu, uint index, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref InvokeInfo info);
        [PreserveSig] int GetCommandString(nuint command, uint flags, nint reserved,
            [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, uint length);
    }

    [ComImport, Guid("000214F4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu2
    {
        void QueryContextMenu();
        void InvokeCommand();
        void GetCommandString();
        [PreserveSig] int HandleMenuMsg(uint message, nint wp, nint lp);
    }

    [ComImport, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu3
    {
        void QueryContextMenu();
        void InvokeCommand();
        void GetCommandString();
        void HandleMenuMsg();
        [PreserveSig] int HandleMenuMsg2(uint message, nint wp, nint lp, out nint result);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, nint binding, out nint pidl, uint requested, out uint attributes);
    [DllImport("shell32.dll")]
    private static extern int SHBindToParent(nint pidl, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellFolder? parent, out nint child);
    [DllImport("shell32.dll")] private static extern nint ILFindLastID(nint pidl);
    [DllImport("shell32.dll")]
    private static extern int SHGetDesktopFolder([MarshalAs(UnmanagedType.Interface)] out IShellFolder? folder);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string? title);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint owner, nint parameters);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")][return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hwnd, uint message, nint wp, nint lp);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyMenu(nint menu);
}
