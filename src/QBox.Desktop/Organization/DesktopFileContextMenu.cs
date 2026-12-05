using System.Runtime.InteropServices;
using System.Text;
using QBox.Windows;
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
    private const uint MfGrayed = 0x0001;
    private const uint MfByPosition = 0x0400;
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

    internal static bool ShowDesktopBackground(HwndSource source, int x, int y, Action refresh,
        Action<DesktopAction> command, Func<DesktopWidgetKind, bool> widgetEnabled, Action<DesktopFenceSortMode> sort,
        Action<int> resize, Action toggleIcons, bool iconsVisible, int? iconSize, Action paste,
        Action newFolder, Action newTextFile, Action displaySettings, Action personalization, Action addNote, Action addTodo)
    {
        var owner = ResolveMenuOwner(source);
        var popup = CreatePopupMenu();
        if (popup == 0) return false;
        IShellFolder? desktop = null;
        IContextMenu? shell = null;
        try
        {
            var menuId = typeof(IContextMenu).GUID;
            try
            {
                shell = DesktopIconCatalog.WithDesktopView(view =>
                    ((IShellView)view).GetItemObject(0, in menuId, out var background) >= 0 ? background : null);
            }
            catch (Exception error) when (error is COMException or InvalidCastException or IOException or UnauthorizedAccessException)
            {
                // Explorer 正在重建或活动视图不可访问时，仍从桌面命名空间取 Shell 扩展菜单。
            }
            if (shell == null || shell.QueryContextMenu(popup, 0, FirstShellCommand, LastShellCommand, 0) < 0 ||
                GetMenuItemCount(popup) <= 0)
            {
                if (shell != null) Marshal.ReleaseComObject(shell);
                shell = null;
                DestroyMenu(popup);
                popup = CreatePopupMenu();
                if (popup == 0) return false;
                if (SHGetDesktopFolder(out desktop) >= 0 && desktop != null &&
                    desktop.CreateViewObject(owner.Handle, in menuId, out shell) >= 0)
                    shell?.QueryContextMenu(popup, 0, FirstShellCommand, LastShellCommand, 0);
            }

            var hasPaste = false;
            var hasNew = false;
            var hasDisplay = false;
            var hasPersonalize = false;
            for (var index = GetMenuItemCount(popup) - 1; index >= 0; index--)
            {
                var label = new StringBuilder(256);
                GetMenuStringW(popup, (uint)index, label, label.Capacity, MfByPosition);
                var name = label.ToString().Replace("&", "").Split('(', '（', '	')[0].Trim();
                // 散放图标由 QBox 绘制，查看与排序必须操作画布，而不是后台隐藏的图标列表。
                if (name is "查看" or "View" or "排序方式" or "Sort by" or "刷新" or "Refresh" or "QBox 桌面整理")
                    DeleteMenu(popup, (uint)index, MfByPosition);
                hasPaste |= name is "粘贴" or "Paste";
                hasNew |= name is "新建" or "New";
                hasDisplay |= name is "显示设置" or "Display settings";
                hasPersonalize |= name is "个性化" or "Personalize";
            }

            var actions = new Dictionary<uint, Action>();
            var id = QBoxCommandBase;
            uint Register(Action action)
            {
                actions[id] = action;
                return id++;
            }
            void Add(nint menu, string label, Action action, uint flags = MfString) =>
                AppendMenuW(menu, flags, Register(action), label);
            void AddSubmenu(nint parent, string title, Action<nint> fill, uint? index = null)
            {
                var child = CreatePopupMenu();
                if (child == 0) return;
                fill(child);
                var added = index is { } at
                    ? InsertMenuW(parent, at, MfByPosition | MfPopup, (nuint)child, title)
                    : AppendMenuW(parent, MfPopup, (nuint)child, title);
                if (!added) DestroyMenu(child);
            }

            AddSubmenu(popup, "查看(&V)", view =>
            {
                foreach (var (size, label) in new[] { (64, "大图标"), (48, "中等图标"), (32, "小图标") })
                    Add(view, label, () => resize(size), iconSize.GetValueOrDefault(48) == size ? MfChecked : MfString);
                AppendMenuW(view, MfSeparator, 0, null);
                Add(view, "显示桌面图标", toggleIcons, iconsVisible ? MfChecked : MfString);
            }, 0);
            AddSubmenu(popup, "排序方式(&O)", order =>
            {
                foreach (var (mode, label) in new[]
                {
                    (DesktopFenceSortMode.NameAscending, "名称"), (DesktopFenceSortMode.SizeAscending, "大小"),
                    (DesktopFenceSortMode.Type, "项目类型"), (DesktopFenceSortMode.ModifiedTime, "修改日期")
                })
                    Add(order, label, () => sort(mode));
            }, 1);
            InsertMenuW(popup, 2, MfByPosition, Register(() =>
            {
                try { DesktopIconCatalog.WithDesktopView(view => ((IShellView)view).Refresh()); }
                catch (Exception error) when (error is COMException or InvalidCastException or IOException or UnauthorizedAccessException)
                {
                    // 活动视图暂时不可用时，仍刷新 QBox 的桌面目录。
                }
                refresh();
            }), "刷新(&E)");
            InsertMenuW(popup, 3, MfByPosition | MfSeparator, 0, null);

            if (!hasPaste) Add(popup, "粘贴(&P)", paste, IsClipboardFormatAvailable(15) ? MfString : MfGrayed);
            if (!hasNew) AddSubmenu(popup, "新建(&W)", create =>
            {
                Add(create, "文件夹", newFolder);
                Add(create, "文本文档", newTextFile);
            });
            if (!hasDisplay) Add(popup, "显示设置", displaySettings);
            if (!hasPersonalize) Add(popup, "个性化", personalization);
            AppendMenuW(popup, MfSeparator, 0, null);
            AddSubmenu(popup, "QBox 桌面整理", qbox =>
            {
                foreach (var (action, _, label) in DesktopActions.ArrangementCommands)
                    Add(qbox, label, () => command(action));
                AddSubmenu(qbox, "桌面小组件", widgets =>
                {
                    Add(widgets, "新建桌面便签", addNote);
                    Add(widgets, "新建桌面待办", addTodo);
                    AppendMenuW(widgets, MfSeparator, 0, null);
                    foreach (var (kind, action, _, label) in DesktopActions.WidgetCommands)
                        Add(widgets, label, () => command(action), widgetEnabled(kind) ? MfChecked : MfString);
                });
            });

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
            try { selected = TrackPopupMenuEx(popup, 0x0102, x, y, owner.Handle, 0); }
            finally
            {
                owner.RemoveHook(ForwardMessage);
                PostMessageW(owner.Handle, 0, 0, 0);
            }

            if (actions.TryGetValue(selected, out var invokeAction)) invokeAction();
            else if (selected >= FirstShellCommand && selected <= LastShellCommand && shell != null)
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
            if (popup != 0) DestroyMenu(popup);
            if (shell != null) Marshal.ReleaseComObject(shell);
            if (desktop != null) Marshal.ReleaseComObject(desktop);
        }
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        void GetWindow();
        void ContextSensitiveHelp();
        void TranslateAccelerator();
        void EnableModeless();
        void UIActivate();
        [PreserveSig] int Refresh();
        void CreateViewWindow();
        void DestroyViewWindow();
        void GetCurrentInfo();
        void AddPropertySheetPages();
        void SaveViewState();
        void SelectItem();
        [PreserveSig] int GetItemObject(uint part, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IContextMenu? menu);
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
    [DllImport("user32.dll")] private static extern int GetMenuItemCount(nint menu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetMenuStringW(nint menu, uint id, StringBuilder text, int capacity, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteMenu(nint menu, uint id, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InsertMenuW(nint menu, uint index, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);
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
