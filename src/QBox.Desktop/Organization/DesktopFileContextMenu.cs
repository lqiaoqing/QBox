using System.ComponentModel;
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

    // Shell 可调用第三方信息提示处理程序，不能在桌面输入线程同步等待。
    internal static async void UpdateTip(FrameworkElement element, DesktopIcon icon)
    {
        var context = element.DataContext;
        var fallback = icon.Name;
        if (!icon.IsShellItem && icon.ModifiedUtc is { } modified)
            fallback += $"\n修改日期: {modified.ToLocalTime():yyyy/MM/dd HH:mm}";
        element.SetCurrentValue(FrameworkElement.ToolTipProperty, fallback);
        var tip = await Task.Run(() => ReadTip(icon));
        if (element.IsLoaded && element.IsMouseOver && ReferenceEquals(element.DataContext, context) && !string.IsNullOrWhiteSpace(tip))
            element.SetCurrentValue(FrameworkElement.ToolTipProperty, tip);
    }

    internal static string? ReadTip(DesktopIcon icon)
    {
        nint pidl = 0;
        IShellFolder? parent = null;
        object? handler = null;
        try
        {
            var folderId = typeof(IShellFolder).GUID;
            var tipId = typeof(IQueryInfo).GUID;
            if (SHParseDisplayName(icon.Target, 0, out pidl, 0, out _) >= 0 && pidl != 0 &&
                SHBindToParent(pidl, in folderId, out parent, out var child) >= 0 && parent != null &&
                parent.GetUIObjectOf(0, 1, [child], in tipId, 0, out handler) >= 0 && handler is IQueryInfo query &&
                query.GetInfoTip(0, out var text) >= 0 && !string.IsNullOrWhiteSpace(text)) return text;
            if (icon.IsShortcut) return DesktopShellActions.ReadShortcutTarget(icon.Target);
            return null;
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or ArgumentException or InvalidCastException) { return null; }
        finally
        {
            if (handler != null) Marshal.ReleaseComObject(handler);
            if (parent != null) Marshal.ReleaseComObject(parent);
            if (pidl != 0) Marshal.FreeCoTaskMem(pidl);
        }
    }

    [ComImport, Guid("00021500-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IQueryInfo
    {
        [PreserveSig] int GetInfoTip(uint flags, [MarshalAs(UnmanagedType.LPWStr)] out string? text);
        void GetInfoFlags();
    }

    internal static bool Show(HwndSource source, IReadOnlyList<string> targets, int x, int y, Action? release, Action? rename = null, bool properties = false, bool extended = false, Action? cutFiles = null)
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
            if (parent.GetUIObjectOf(owner.Handle, (uint)children.Length, children, in menuId, 0, out var handler) < 0 ||
                handler is not IContextMenu menuHandler) return false;
            shell = menuHandler;
            popup = CreatePopupMenu();
            if (popup == 0) return false;
            var queryFlags = rename != null ? 0x00000010u /* CMF_CANRENAME */ : 0u;
            if (extended) queryFlags |= 0x100; // CMF_EXTENDEDVERBS
            var result = shell.QueryContextMenu(popup, 0, FirstShellCommand, LastShellCommand, queryFlags);
            if (result < 0) return false;
            if (properties)
            {
                var verb = Marshal.StringToHGlobalAnsi("properties");
                try
                {
                    var invoke = new InvokeInfo { Size = Marshal.SizeOf<InvokeInfo>(), Window = owner.Handle, Verb = verb, Show = 1 };
                    return shell.InvokeCommand(ref invoke) >= 0;
                }
                finally { Marshal.FreeHGlobal(verb); }
            }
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
                var verb = new StringBuilder(64);
                var cmdOffset = (nuint)(command - FirstShellCommand);
                if (shell.GetCommandString(cmdOffset, 0x0004 /* GCS_VERBW */, 0, verb, (uint)verb.Capacity) == 0)
                {
                    var name = verb.ToString().ToLowerInvariant();
                    if (rename != null && name == "rename") { rename(); return true; }
                }
                var invoke = new InvokeInfo { Size = Marshal.SizeOf<InvokeInfo>(), Window = owner.Handle,
                    Verb = (nint)cmdOffset, Show = 1 };
                if (shell.InvokeCommand(ref invoke) == 0 && verb.ToString().Equals("cut", StringComparison.OrdinalIgnoreCase))
                    cutFiles?.Invoke();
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

    internal static bool ShowDesktopBackground(HwndSource source, int x, int y, Action refresh, Action<Func<bool>> createShellItem,
        Action<DesktopAction> command, Func<DesktopWidgetKind, bool> widgetEnabled, Action<DesktopFenceSortMode> sort,
        DesktopFenceSortMode? currentSort, Action<int> resize, Action toggleIcons, bool iconsVisible, int? iconSize, Action paste,
        Action newFolder, Action newTextFile, Action displaySettings, Action personalization, Action addNote, Action addTodo, bool layoutPaste)
    {
        var populateCascades = 0x00001000u | (System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift) ? 0x100u : 0u); // CMF_SYNCCASCADEMENU，要求 Shell 在搬移之前填充级联命令。
        var owner = ResolveMenuOwner(source);
        var popup = CreatePopupMenu();
        if (popup == 0) return false;
        IShellFolder? desktop = null;
        IContextMenu? shell = null;
        ShellMenuEntry[] native = [];
        NewMenuIcons? newIcons = null;
        try
        {
            var menuId = typeof(IContextMenu).GUID;
            try
            {
                shell = DesktopIconCatalog.WithDesktopView(view =>
                {
                    if (((IShellView)view).GetItemObject(0, in menuId, out var background) < 0 || background == null) return null;
                    // 注册表级联命令通过桌面站点获取浏览器服务；缺少站点时 Shell 会返回空子菜单。
                    IUnknown_SetSite(background, view);
                    return background;
                });
            }
            catch (Exception error) when (error is COMException or InvalidCastException or IOException or UnauthorizedAccessException)
            {
                // Explorer 正在重建或活动视图不可访问时，仍从桌面命名空间取 Shell 扩展菜单。
            }
            if (shell == null || shell.QueryContextMenu(popup, 0, FirstShellCommand, LastShellCommand, populateCascades) < 0 ||
                GetMenuItemCount(popup) <= 0)
            {
                if (shell != null) Marshal.ReleaseComObject(shell);
                shell = null;
                DestroyMenu(popup);
                popup = CreatePopupMenu();
                if (popup == 0) return false;
                if (SHGetDesktopFolder(out desktop) >= 0 && desktop != null &&
                    desktop.CreateViewObject(owner.Handle, in menuId, out shell) >= 0)
                    shell?.QueryContextMenu(popup, 0, FirstShellCommand, LastShellCommand, populateCascades);
            }

            native = ReadShellMenu(popup, shell);
            var layout = DesktopBackgroundMenu.Plan(native.Select(item => item.Item).ToArray());
            var newMenu = layout.Primary.TryGetValue(DesktopMenuSlot.New, out var newIndex) ? native[newIndex].Data.Submenu : 0;
            for (var index = native.Length - 1; index >= 0; index--)
            {
                // 保留 Shell 菜单的子句柄、位图及原始 ID，稍后将高频项和扩展重新挂回。
                if (!RemoveMenu(popup, (uint)index, MfByPosition)) throw new Win32Exception(Marshal.GetLastWin32Error());
                native[index].Detached = true;
            }

            bool AddNative(DesktopMenuSlot slot)
            {
                if (!layout.Primary.TryGetValue(slot, out var index)) return false;
                AppendShellItem(popup, native[index]);
                return true;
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
            void AddSubmenu(nint parent, string title, Action<nint> fill)
            {
                var child = CreatePopupMenu();
                if (child == 0) return;
                if (!AppendMenuW(parent, MfPopup, (nuint)child, title))
                {
                    DestroyMenu(child);
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                fill(child);
            }

            AddSubmenu(popup, "查看(&V)", view =>
            {
                foreach (var (size, label) in new[] { (64, "大图标"), (48, "中等图标"), (32, "小图标") })
                    Add(view, label, () => resize(size), iconSize.GetValueOrDefault(48) == size ? MfChecked : MfString);
                AppendMenuW(view, MfSeparator, 0, null);
                Add(view, "显示桌面图标", toggleIcons, iconsVisible ? MfChecked : MfString);
            });
            AddSubmenu(popup, "排序方式(&O)", order =>
            {
                foreach (var (mode, label) in new[]
                {
                    (DesktopFenceSortMode.NameAscending, "名称"), (DesktopFenceSortMode.SizeAscending, "大小"),
                    (DesktopFenceSortMode.Type, "项目类型"), (DesktopFenceSortMode.ModifiedTime, "修改日期")
                })
                    Add(order, label, () => sort(mode), currentSort == mode ? MfChecked : MfString);
            });
            Add(popup, "刷新(&E)", refresh);
            AppendMenuW(popup, MfSeparator, 0, null);

            if (layoutPaste || !AddNative(DesktopMenuSlot.Paste)) Add(popup, "粘贴(&P)", paste, IsClipboardFormatAvailable(15) ? MfString : MfGrayed);
            AddNative(DesktopMenuSlot.Undo);
            AddNative(DesktopMenuSlot.Redo);
            if (!AddNative(DesktopMenuSlot.New)) AddSubmenu(popup, "新建(&W)", create =>
            {
                Add(create, "文件夹", newFolder);
                Add(create, "文本文档", newTextFile);
            });
            AddNative(DesktopMenuSlot.Terminal);
            AppendMenuW(popup, MfSeparator, 0, null);
            if (!AddNative(DesktopMenuSlot.Display)) Add(popup, "显示设置(&D)", displaySettings);
            if (!AddNative(DesktopMenuSlot.Personalize)) Add(popup, "个性化(&R)", personalization);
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
                        if (kind is DesktopWidgetKind.Assistant or DesktopWidgetKind.ClockWeather)
                            Add(widgets, label, () => command(action), widgetEnabled(kind) ? MfChecked : MfString);
                });
            });

            if (layout.More.Length != 0) AddSubmenu(popup, "显示更多选项", more =>
            {
                foreach (var index in layout.More)
                    if (index is { } item) AppendShellItem(more, native[item]);
                    else AppendMenuW(more, MfSeparator, 0, null);
            });

            var receiver3 = shell as IContextMenu3;
            var receiver2 = receiver3 == null ? shell as IContextMenu2 : null;
            var originalPositions = native.Select((item, index) => (item.Data.Submenu, index))
                .Where(item => item.Submenu != 0).ToDictionary(item => item.Submenu, item => item.index);
            nint ForwardMessage(nint window, int message, nint wp, nint lp, ref bool handled)
            {
                if (message is not (0x0117 or 0x002B or 0x002C or 0x0120)) return 0;
                if (message is 0x002B or 0x002C && wp != 0) return 0;
                // 延迟生成的子菜单仍用 Shell 插入时的位置初始化。
                if (message == 0x0117 && originalPositions.TryGetValue(wp, out var index))
                    lp = (lp & ~0xffff) | index;
                nint reply = 0;
                handled = receiver3?.HandleMenuMsg2((uint)message, wp, lp, out reply) == 0 ||
                    (message != 0x0120 && receiver2?.HandleMenuMsg((uint)message, wp, lp) == 0);
                if (message == 0x0117 && wp != 0 && wp == newMenu && desktop == null)
                {
                    try
                    {
                        newIcons ??= new NewMenuIcons(owner.Handle);
                        newIcons.ApplyTo(wp);
                    }
                    catch (Exception error) when (error is COMException or Win32Exception) { }
                }
                return reply;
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
                bool InvokeShell()
                {
                    var invoke = new InvokeInfo { Size = Marshal.SizeOf<InvokeInfo>(), Window = owner.Handle,
                        Verb = (nint)(selected - FirstShellCommand), Show = 1 };
                    return shell.InvokeCommand(ref invoke) == 0;
                }

                if (newMenu != 0 && ReadShellMenu(newMenu, null).Any(item => item.Data.Id == selected)) createShellItem(InvokeShell);
                else
                {
                    InvokeShell();
                    refresh();
                }
            }
            return true;
        }
        catch (Exception error) when (error is COMException or InvalidCastException or ArgumentException or Win32Exception) { return false; }
        finally
        {
            if (popup != 0) DestroyMenu(popup);
            foreach (var item in native)
                if (item.Detached && item.Data.Submenu != 0) DestroyMenu(item.Data.Submenu);
            newIcons?.Dispose();
            if (shell != null) Marshal.ReleaseComObject(shell);
            if (desktop != null) Marshal.ReleaseComObject(desktop);
        }
    }

    private sealed class NewMenuIcons : IDisposable
    {
        private const uint GdiBitmap = 7;
        private readonly nint _menu;
        private readonly IShellFolder? _desktop;
        private readonly IContextMenu? _shell;
        private readonly Dictionary<string, nint> _bitmaps = new(StringComparer.Ordinal);

        internal NewMenuIcons(nint owner)
        {
            _menu = CreatePopupMenu();
            try
            {
                var id = typeof(IContextMenu).GUID;
                if (_menu == 0 || SHGetDesktopFolder(out _desktop) < 0 || _desktop == null ||
                    _desktop.CreateViewObject(owner, in id, out _shell) < 0 || _shell == null ||
                    _shell.QueryContextMenu(_menu, 0, FirstShellCommand, LastShellCommand, 0) < 0) return;

                var items = ReadShellMenu(_menu, null);
                var layout = DesktopBackgroundMenu.Plan(items.Select(item => item.Item).ToArray());
                if (!layout.Primary.TryGetValue(DesktopMenuSlot.New, out var index)) return;
                var submenu = items[index].Data.Submenu;
                if (submenu == 0) return;
                if (_shell is IContextMenu3 third) third.HandleMenuMsg2(0x0117, submenu, index, out _);
                else if (_shell is IContextMenu2 second) second.HandleMenuMsg(0x0117, submenu, index);
                // Explorer 的 GDI 位图只能在 Explorer 进程使用。从同一系统的本地 Shell 菜单借用对应位图。
                foreach (var entry in ReadShellMenu(submenu, null))
                    if (GetObjectType(entry.Data.ItemBitmap) == GdiBitmap) _bitmaps.TryAdd(entry.Item.Label, entry.Data.ItemBitmap);
            }
            catch (Exception error) when (error is COMException or Win32Exception) { }
        }

        internal void ApplyTo(nint menu)
        {
            if (_bitmaps.Count == 0) return;
            var items = ReadShellMenu(menu, null);
            for (var index = 0; index < items.Length; index++)
            {
                var entry = items[index];
                if (GetObjectType(entry.Data.ItemBitmap) == GdiBitmap || !_bitmaps.TryGetValue(entry.Item.Label, out var bitmap)) continue;
                var info = new MenuItemInfo { Size = (uint)Marshal.SizeOf<MenuItemInfo>(), Mask = 0x80, ItemBitmap = bitmap };
                SetMenuItemInfoW(menu, (uint)index, true, in info);
            }
        }

        public void Dispose()
        {
            if (_menu != 0) DestroyMenu(_menu);
            if (_shell != null) Marshal.ReleaseComObject(_shell);
            if (_desktop != null) Marshal.ReleaseComObject(_desktop);
        }
    }

    private static ShellMenuEntry[] ReadShellMenu(nint menu, IContextMenu? shell)
    {
        var count = GetMenuItemCount(menu);
        if (count < 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        var entries = new ShellMenuEntry[count];
        for (var index = 0; index < entries.Length; index++)
        {
            var info = new MenuItemInfo { Size = (uint)Marshal.SizeOf<MenuItemInfo>(), Mask = 0x01ef };
            if (!GetMenuItemInfoW(menu, (uint)index, true, ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var label = "";
            if (info.TextLength != 0)
            {
                var buffer = Marshal.AllocHGlobal(checked(((int)info.TextLength + 1) * sizeof(char)));
                info.Text = buffer;
                try
                {
                    info.TextLength++;
                    if (!GetMenuItemInfoW(menu, (uint)index, true, ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    label = Marshal.PtrToStringUni(info.Text) ?? "";
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                    info.Text = 0;
                }
            }
            var item = new DesktopShellMenuItem(label, Separator: (info.Type & MfSeparator) != 0);
            if (!item.Separator && info.Submenu == 0 && info.Id is >= FirstShellCommand and <= LastShellCommand &&
                DesktopBackgroundMenu.Classify(item) == DesktopMenuSlot.Extension && shell != null)
            {
                var verb = new StringBuilder(128);
                if (shell.GetCommandString(info.Id - FirstShellCommand, 4, 0, verb, (uint)verb.Capacity) == 0)
                    item = item with { Verb = verb.ToString() };
            }
            entries[index] = new(info, item);
        }
        return entries;
    }

    // 每次按键都从当前桌面视图取最新命令，不缓存菜单编号，也不向前台窗口发送组合键。
    internal static bool SystemHistory(nint owner, bool redo, bool execute)
    {
        return DesktopIconCatalog.WithDesktopView(view =>
        {
            var menuId = typeof(IContextMenu).GUID;
            if (((IShellView)view).GetItemObject(0, in menuId, out var shell) < 0 || shell == null) return false;
            var popup = CreatePopupMenu();
            try
            {
                IUnknown_SetSite(shell, view);
                if (popup == 0 || shell.QueryContextMenu(popup, 0, FirstShellCommand, LastShellCommand, 0) < 0) return false;
                var slot = redo ? DesktopMenuSlot.Redo : DesktopMenuSlot.Undo;
                var entry = ReadShellMenu(popup, shell).FirstOrDefault(item => DesktopBackgroundMenu.Classify(item.Item) == slot);
                if (entry == null || (entry.Data.State & 3) != 0 || entry.Data.Submenu != 0 ||
                    entry.Data.Id is < FirstShellCommand or > LastShellCommand) return false;
                if (!execute) return true;
                var command = new InvokeInfo { Size = Marshal.SizeOf<InvokeInfo>(), Window = owner,
                    Verb = (nint)(entry.Data.Id - FirstShellCommand), Show = 1 };
                return shell.InvokeCommand(ref command) == 0;
            }
            finally
            {
                if (popup != 0) DestroyMenu(popup);
                Marshal.ReleaseComObject(shell);
            }
        });
    }

    internal static void RefreshNativeDesktop() =>
        DesktopIconCatalog.WithDesktopView(view => ((IShellView)view).Refresh());

    private static void AppendShellItem(nint menu, ShellMenuEntry item)
    {
        var data = item.Data;
        data.Text = Marshal.StringToHGlobalUni(item.Item.Label);
        data.TextLength = (uint)item.Item.Label.Length;
        try
        {
            if (!InsertMenuItemW(menu, (uint)GetMenuItemCount(menu), true, in data)) throw new Win32Exception(Marshal.GetLastWin32Error());
            item.Detached = false;
        }
        finally { Marshal.FreeHGlobal(data.Text); }
    }

    private sealed class ShellMenuEntry(MenuItemInfo data, DesktopShellMenuItem item)
    {
        internal MenuItemInfo Data { get; } = data;
        internal DesktopShellMenuItem Item { get; } = item;
        internal bool Detached { get; set; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MenuItemInfo
    {
        internal uint Size, Mask, Type, State, Id;
        internal nint Submenu, CheckedBitmap, UncheckedBitmap;
        internal nuint ItemData;
        internal nint Text;
        internal uint TextLength;
        internal nint ItemBitmap;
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
            in Guid iid, nint reserved, [MarshalAs(UnmanagedType.IUnknown)] out object? handler);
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
    [DllImport("shlwapi.dll", ExactSpelling = true)]
    private static extern int IUnknown_SetSite([MarshalAs(UnmanagedType.IUnknown)] object target,
        [MarshalAs(UnmanagedType.IUnknown)] object? site);
    [DllImport("shell32.dll")]
    private static extern int SHBindToParent(nint pidl, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellFolder? parent, out nint child);
    [DllImport("shell32.dll")] private static extern nint ILFindLastID(nint pidl);
    [DllImport("shell32.dll")]
    private static extern int SHGetDesktopFolder([MarshalAs(UnmanagedType.Interface)] out IShellFolder? folder);
    [DllImport("user32.dll")] private static extern int GetMenuItemCount(nint menu);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMenuItemInfoW(nint menu, uint index, [MarshalAs(UnmanagedType.Bool)] bool byPosition, ref MenuItemInfo info);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InsertMenuItemW(nint menu, uint index, [MarshalAs(UnmanagedType.Bool)] bool byPosition, in MenuItemInfo info);
    [DllImport("user32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuItemInfoW(nint menu, uint index, [MarshalAs(UnmanagedType.Bool)] bool byPosition, in MenuItemInfo info);
    [DllImport("gdi32.dll")] private static extern uint GetObjectType(nint handle);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveMenu(nint menu, uint index, uint flags);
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
