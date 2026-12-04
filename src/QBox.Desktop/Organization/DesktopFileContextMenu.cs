using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using QBox.Core.Organization;

namespace QBox.Desktop.Organization;

internal static class DesktopFileContextMenu
{
    private const uint FirstShellCommand = 1;
    private const uint LastShellCommand = 0x6FFF;
    private const uint ReleaseCommand = 0x7000;
    private const uint QBoxCommandBase = 0x7100;
    private const uint MfString = 0x0000;
    private const uint MfChecked = 0x0008;
    private const uint MfPopup = 0x0010;
    private const uint MfSeparator = 0x0800;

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

    /// <summary>
    /// 弹出真实的 Windows 桌面背景原生 Shell 右键菜单，并在底部以子菜单形式附带 QBox 桌面整理入口。
    /// </summary>
    internal static bool ShowDesktopBackground(HwndSource source, int x, int y, Action refresh,
        Action<DesktopAction> command, Func<DesktopWidgetKind, bool> widgetEnabled)
    {
        var owner = ResolveMenuOwner(source);
        nint popup = 0;
        nint qboxSub = 0;
        nint widgetSub = 0;
        IShellFolder? desktop = null;
        IContextMenu? shell = null;
        try
        {
            var menuId = typeof(IContextMenu).GUID;
            if (SHGetDesktopFolder(out desktop) < 0 || desktop == null) return false;
            if (desktop.CreateViewObject(owner.Handle, in menuId, out shell) < 0 || shell == null) return false;
            popup = CreatePopupMenu();
            if (popup == 0) return false;
            var result = shell.QueryContextMenu(popup, 0, FirstShellCommand, LastShellCommand, 0);
            if (result < 0) return false;

            // 将 QBox 整理项收拢到原生桌面菜单底部的单独子菜单中，不替换系统桌面右键菜单。
            var actionMap = new Dictionary<uint, DesktopAction>();
            var nextId = QBoxCommandBase;
            qboxSub = CreatePopupMenu();
            if (qboxSub != 0)
            {
                foreach (var (action, _, label) in DesktopActions.ArrangementCommands)
                {
                    var id = nextId++;
                    actionMap[id] = action;
                    AppendMenuW(qboxSub, MfString, id, label);
                }
                widgetSub = CreatePopupMenu();
                if (widgetSub != 0)
                {
                    foreach (var (kind, action, _, label) in DesktopActions.WidgetCommands)
                    {
                        var id = nextId++;
                        actionMap[id] = action;
                        AppendMenuW(widgetSub, MfString | (widgetEnabled(kind) ? MfChecked : 0u), id, label);
                    }
                    AppendMenuW(qboxSub, MfSeparator, 0, null);
                    AppendMenuW(qboxSub, MfPopup, (nuint)widgetSub, "桌面小组件");
                }
                if ((result & 0xffff) != 0) AppendMenuW(popup, MfSeparator, 0, null);
                AppendMenuW(popup, MfPopup, (nuint)qboxSub, "QBox 桌面整理");
            }

            var receiver3 = shell as IContextMenu3;
            var receiver2 = receiver3 == null ? shell as IContextMenu2 : null;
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

            uint selected;
            SetForegroundWindow(owner.Handle);
            owner.AddHook(ForwardMessage);
            try
            {
                selected = TrackPopupMenuEx(popup, 0x0102, x, y, owner.Handle, 0);
            }
            finally
            {
                owner.RemoveHook(ForwardMessage);
                PostMessageW(owner.Handle, 0, 0, 0);
            }

            if (actionMap.TryGetValue(selected, out var qboxAction))
            {
                command(qboxAction);
            }
            else if (selected >= FirstShellCommand && selected <= LastShellCommand)
            {
                var invoke = new InvokeInfo { Size = Marshal.SizeOf<InvokeInfo>(), Window = owner.Handle,
                    Verb = (nint)(selected - FirstShellCommand), Show = 1 };
                shell.InvokeCommand(ref invoke);
                refresh();
            }
            return true;
        }
        catch (Exception error) when (error is COMException or InvalidCastException or ArgumentException) { return false; }
        finally
        {
            // DestroyMenu 会连同挂在 popup 下的子菜单一并销毁；若尚未挂载则单独清理。
            if (popup != 0) DestroyMenu(popup);
            else
            {
                if (widgetSub != 0) DestroyMenu(widgetSub);
                if (qboxSub != 0) DestroyMenu(qboxSub);
            }
            if (shell != null) Marshal.ReleaseComObject(shell);
            if (desktop != null) Marshal.ReleaseComObject(desktop);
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
        // 保留 GetUIObjectOf 之前的 COM 槽位，未使用的方法无需封送参数。
        void ParseDisplayName();
        void EnumObjects();
        void BindToObject();
        void BindToStorage();
        void CompareIDs();
        [PreserveSig] int CreateViewObject(nint owner, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IContextMenu? menu);
        void GetAttributesOf();
        [PreserveSig] int GetUIObjectOf(nint owner, uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] nint[] children,
            in Guid iid, nint reserved, [MarshalAs(UnmanagedType.Interface)] out IContextMenu? menu);
    }

    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(nint menu, uint index, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref InvokeInfo info);
        void GetCommandString();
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
