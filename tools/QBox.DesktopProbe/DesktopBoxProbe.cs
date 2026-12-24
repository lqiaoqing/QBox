using System.IO;
using Expression = System.Linq.Expressions.Expression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using QBox.Core.Organization;
using QBox.Desktop;
using QBox.Windows;

internal static class DesktopBoxProbe
{
    internal static int Run()
    {
        // 仅构造 WPF 格子，避免探针把窗口挂到当前 Explorer 或修改正式桌面。
        _ = new Application();
        var assembly = typeof(MainWindow).Assembly;
        const BindingFlags local = BindingFlags.Instance | BindingFlags.NonPublic;
        Type TypeOf(string name) => assembly.GetType("QBox.Desktop.Organization." + name, throwOnError: true)!;
        object Create(string name, params object[] args) => Activator.CreateInstance(TypeOf(name),
            local | BindingFlags.Public, null, args, null)!;
        var fence = new DesktopFence(Guid.NewGuid(), "测试格", DesktopFenceKind.RecentFiles,
            CategoryFilter: DesktopRecentCategoryFilter.Documents);
        var icon = new DesktopIcon("图片", @"D:\probe\image.png", false, false, new(0, 0, 80, 90, 32));
        var doc = new DesktopIcon("文档", @"D:\probe\report.txt", false, false, new(0, 0, 80, 90, 32));
        var files = Create("DesktopItemCommands", (Action<DesktopIcon>)(_ => { }), (Action<string, string>)((_, _) => { }),
            (Action)(() => { }), (Action<string>)(_ => { }), (Func<Window, string[], bool>)((_, _) => false));
        var guide = (Window)Create("SnapGuideWindow");
        Window? box = null;
        var ownType = TypeOf("DesktopBoxWindow");
        var images = new Dictionary<string, ImageSource?>();
        var icons = new[] { icon, doc };
        var deletes = 0;
        void Present(DesktopFence updated, DesktopIcon[] content)
        {
            fence = updated;
            ownType.GetMethod("Present", local)!.Invoke(box, [fence, content, images]);
        }
        var saves = 0;
        Action<DesktopFence> save = updated => { saves++; Present(updated, icons); };
        var dropArgs = new[] { TypeOf("DesktopDrop"), typeof(Guid), typeof(nint), typeof(string), typeof(bool) }
            .Select(type => Expression.Parameter(type));
        var ignoreDrop = Expression.Lambda(Expression.Constant(false), dropArgs).Compile();
        box = (Window)Create("DesktopBoxWindow", fence, save, save, ignoreDrop,
            (Action<DesktopIcon>)(_ => { }), (Action<Guid, string[]>)((_, _) => { }), (Action<Guid>)(_ => { }),
            (Action<Guid>)(_ => deletes++), files, (Func<Guid, IReadOnlyList<FenceBounds>>)(_ => []),
            (Action<DesktopAction>)(_ => { }), (Action)(() => { }), (Action)(() => { }), guide, (Action<Guid, bool>)((_, _) => { }), false);
        T Field<T>(string name) => (T)ownType.GetField(name, local)!.GetValue(box)!;
        void Check(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
        var dragData = (DataObject)TypeOf("DesktopItemCommands").GetMethod("CreateDragData", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [new[] { icon.Target, doc.Target, "::{645FF040-5081-101B-9F08-00AA002F954E}" }])!;
        Check(dragData.GetDataPresent("QBox.Desktop.IconTargets", false) &&
            ((string[])dragData.GetData("QBox.Desktop.IconTargets", false)!).Length == 3 &&
            dragData.GetDataPresent(DataFormats.FileDrop, false) &&
            dragData.GetFileDropList().Cast<string>().SequenceEqual([icon.Target, doc.Target]), "拖放必须提供内部目标及标准 FileDrop");
        var transferDir = Directory.CreateTempSubdirectory("qbox-drop-probe-");
        try
        {
            var source = Path.Combine(transferDir.FullName, "源");
            var target = Path.Combine(transferDir.FullName, "目标");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(target);
            var path = Path.Combine(source, "probe.txt");
            File.WriteAllText(path, "QBox");
            File.WriteAllText(Path.Combine(target, "probe.txt"), "保留");
            var link = Path.Combine(transferDir.FullName, "目标快捷方式.lnk");
            var shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
            try
            {
                object shortcut = ((dynamic)shell).CreateShortcut(link);
                try { ((dynamic)shortcut).TargetPath = target; ((dynamic)shortcut).Save(); }
                finally { Marshal.ReleaseComObject(shortcut); }
            }
            finally { Marshal.ReleaseComObject(shell); }

            var createDragData = TypeOf("DesktopItemCommands").GetMethod("CreateDragData", BindingFlags.Static | BindingFlags.NonPublic)!;
            var resolve = files.GetType().GetMethod("ResolveDrop", local)!;
            foreach (var paths in new[] { new[] { path }, new[] { path, link } })
            {
                var nativeDrag = (DataObject)createDragData.Invoke(null, [paths])!;
                Check(nativeDrag.GetDataPresent("Shell IDList Array", false) &&
                    nativeDrag.GetFileDropList().Cast<string>().SequenceEqual(paths) &&
                    nativeDrag.GetData("QBox.Desktop.IconTargets", false) is string[] internalTargets && internalTargets.SequenceEqual(paths),
                    "单文件及跨目录拖放必须同时提供 Shell 数据、文件路径和完整的格子标记");
                var internalDrop = resolve.Invoke(files, [nativeDrag, DragDropEffects.Move, DragDropKeyStates.None, null, true]);
                Check(internalDrop?.GetType().GetProperty("Internal")!.GetValue(internalDrop) is true &&
                    internalDrop.GetType().GetProperty("Paths")!.GetValue(internalDrop) is string[] ordered && ordered.SequenceEqual(paths),
                    "原生拖放对象落在格子内仍应进入内部排序路径");
            }
            var folderIcon = icon with { Target = target, IsDirectory = true };
            var linkIcon = icon with { Target = link };
            object? Resolve(string dragged, DesktopIcon? hit, DragDropKeyStates keys, bool dropping,
                DragDropEffects allowed = DragDropEffects.Copy | DragDropEffects.Move) =>
                resolve.Invoke(files, [createDragData.Invoke(null, [new[] { dragged }])!,
                    allowed, keys, hit, dropping]);
            string? Folder(object request) => (string?)request.GetType().GetProperty("Folder")!.GetValue(request);
            DragDropEffects Effect(object request) => (DragDropEffects)request.GetType().GetProperty("Effect")!.GetValue(request)!;
            var hover = Resolve(path, linkIcon, DragDropKeyStates.None, false)!;
            Check(string.Equals(Folder(hover), target, StringComparison.OrdinalIgnoreCase) && Effect(hover) == DragDropEffects.Move,
                $"同卷文件夹快捷方式应提示移动（目标 {target}，解析 {Folder(hover)}，操作 {Effect(hover)}）");
            Check(Folder(Resolve(path, folderIcon, DragDropKeyStates.None, false)!) == target, "真实文件夹应保留接收能力");
            Check(Resolve(link, linkIcon, DragDropKeyStates.None, false) == null, "不能把快捷方式拖到自身");
            Check(Resolve(transferDir.FullName, linkIcon, DragDropKeyStates.None, false) == null, "不能通过快捷方式将目录拖入自己的子目录");
            Check(Folder(Resolve(path, doc, DragDropKeyStates.None, false)!) == null, "普通文件行应保留归格和重排");
            var copy = Resolve(path, linkIcon, DragDropKeyStates.ControlKey, true)!;
            Check(string.Equals(Folder(copy), target, StringComparison.OrdinalIgnoreCase) && Effect(copy) == DragDropEffects.Copy,
                "Ctrl 拖入文件夹快捷方式应复制");
            var copied = DesktopShellActions.TransferToFolder(0, [path], Folder(copy)!, move: false);
            Check(copied.Length == 1 && File.ReadAllText(copied[0]) == "QBox" && File.Exists(path) &&
                File.ReadAllText(Path.Combine(target, "probe.txt")) == "保留", "冲突复制应返回实际重命名的目标");
            var move = Resolve(path, linkIcon, DragDropKeyStates.None, true)!;
            var moved = DesktopShellActions.TransferToFolder(0, [path], Folder(move)!, move: Effect(move) == DragDropEffects.Move);
            Check(moved.Length == 1 && File.ReadAllText(moved[0]) == "QBox" && !File.Exists(path), "Shell 移动必须返回最终目标");
            var crossVolumePath = Path.Combine(Directory.GetCurrentDirectory(), $".qbox-drag-{Guid.NewGuid():N}.txt");
            if (!DesktopShellActions.SameVolume([crossVolumePath], target))
            {
                try
                {
                    File.WriteAllText(crossVolumePath, "跨卷移动");
                    var crossVolume = Resolve(crossVolumePath, linkIcon, DragDropKeyStates.None, true)!;
                    Check(Effect(crossVolume) == DragDropEffects.Move, "跨卷拖进文件夹也应默认移动");
                    var copyOnly = Resolve(crossVolumePath, linkIcon, DragDropKeyStates.None, true, DragDropEffects.Copy)!;
                    Check(Effect(copyOnly) == DragDropEffects.None, "不能移动时不能静默改成复制");
                    var transfer = DesktopShellActions.TransferToFolder(0, [crossVolumePath], Folder(crossVolume)!, move: true);
                    Check(transfer.Length == 1 && File.ReadAllText(transfer[0]) == "跨卷移动" && !File.Exists(crossVolumePath),
                        "跨卷移动必须移除源文件并保留完整目标");
                    Console.WriteLine("Cross-volume folder drop moved the source");
                }
                finally { File.Delete(crossVolumePath); }
            }

            var original = fence;
            var originalIcons = icons;
            icons = [doc, linkIcon];
            var dropLocation = ownType.GetMethod("ResolveDropLocation", local)!;
            foreach (var viewMode in new[] { DesktopFenceViewMode.CompactList, DesktopFenceViewMode.MediumIcons })
            {
                Present(original with { Kind = DesktopFenceKind.Custom, ViewMode = viewMode }, icons);
                var row = new ListBoxItem
                {
                    Content = Field<ListBox>("_items").Items[1],
                    Width = 100, Height = 30
                };
                row.Measure(new Size(100, 30));
                row.Arrange(new Rect(0, 0, 100, 30));
                (DesktopIcon? Hit, string? Target, bool After) At(Point point) =>
                    ((DesktopIcon?, string?, bool))dropLocation.Invoke(box, [row, point])!;
                var list = viewMode == DesktopFenceViewMode.CompactList;
                var before = At(list ? new(50, 2) : new(2, 15));
                var after = At(list ? new(50, 28) : new(98, 15));
                var center = At(new(50, 15));
                Check(before == (null, link, false) && after == (null, link, true), "文件夹两侧应继续接收前后插入");
                Check(center.Hit == linkIcon && Folder(Resolve(path, center.Hit, DragDropKeyStates.None, false)!) != null,
                    "文件夹条目中央仍应接收拖入");
                Check(Folder(Resolve(doc.Target, after.Hit, DragDropKeyStates.None, true)!) == null, "边缘落点应执行格内归位");
                ownType.GetMethod("Reorder", local)!.Invoke(box, [new[] { doc.Target }, after.Target!, after.After]);
                Check(fence.ManualOrder?.SequenceEqual([link, doc.Target]) == true, "应能把条目移动到文件夹快捷方式后面");
                ownType.GetMethod("Reorder", local)!.Invoke(box, [new[] { doc.Target }, before.Target!, before.After]);
                Check(fence.ManualOrder?.SequenceEqual([doc.Target, link]) == true, "应能把条目移动到文件夹快捷方式前面");
            }
            icons = originalIcons;
            Present(original, icons);
        }
        finally { transferDir.Delete(recursive: true); }
        Check(DesktopOptions.Parse(["--desktop-action", "collect-loose"]).OrganizerAction == DesktopAction.Organize,
            "旧收纳命令必须转到一键整理");
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Present(fence, [icon]);
        var items = Field<ListBox>("_items");
        var delete = Field<Button>("_deleteEmptyButton");
        Check(items.Items.Count == 0 && delete.Visibility == Visibility.Collapsed, "筛选为空时不能直接删除格子");
        Check(items.Resources.MergedDictionaries.Single().Contains(typeof(ScrollBar)), "格子滚动条样式加载失败");
        var folderRow = new ListBoxItem { Style = items.ItemContainerStyle };
        folderRow.ApplyTemplate();
        var folderBorder = (Border)folderRow.Template.FindName("ItemBorder", folderRow);
        var folderDrop = ownType.GetMethod("SetDropFolder", local)!;
        folderDrop.Invoke(box, [folderRow]);
        Check(folderBorder.ReadLocalValue(Border.BackgroundProperty) is Brush, "悬停文件夹时高亮必须画在实际边框上");
        folderDrop.Invoke(box, [null]);
        Check(folderBorder.ReadLocalValue(Border.BackgroundProperty) == DependencyProperty.UnsetValue, "离开文件夹时应恢复模板样式");
        Present(fence, icons);
        items.SelectedIndex = 0;
        var pin = Field<Button>("_pinButton");
        Click(pin);
        Check(fence.PinnedTargets?.Single() == doc.Target, "置顶没有写入当前格");
        Click(pin);
        Check(fence.PinnedTargets?.Length == 0, "取消置顶没有清除当前格状态");
        var view = Field<Button>("_viewButton");
        Click(view);
        Check(fence.ViewMode == DesktopFenceViewMode.MediumIcons, "列表未切到图标模式");
        Click(view);
        Check(fence.ViewMode == DesktopFenceViewMode.CompactList, "图标未切到列表模式");
        // 独立 HWND 测实际高度，不挂靠 Explorer 或修改当前桌面的格子。
        var handle = new WindowInteropHelper(box).EnsureHandle();
        var bounds = TypeOf("DesktopDisplay").GetMethod("Bounds", BindingFlags.Static | BindingFlags.NonPublic)!;
        FenceBounds Bounds() => (FenceBounds)bounds.Invoke(null, [handle])!;
        int Height() => Bounds().Height;
        var originalHeight = Height();
        Check(originalHeight > 100, "测试格的原生窗口未正常展开");
        var rect = Bounds();
        var midX = rect.Left + rect.Width / 2;
        var midY = rect.Top + rect.Height / 2;
        var windowMessage = ownType.GetMethod("WindowMessage", local)!;
        static nint PackPoint(int x, int y) => unchecked((nint)((uint)(ushort)x | ((uint)(ushort)y << 16)));
        var previousCursor = GetCursor();
        try
        {
            foreach (var (x, y, hit, resource) in new[]
            {
                (rect.Left, midY, 10, 32644), (rect.Right - 1, midY, 11, 32644),
                (midX, rect.Top, 12, 32645), (midX, rect.Bottom - 1, 15, 32645),
                (rect.Left, rect.Top, 13, 32642), (rect.Right - 1, rect.Bottom - 1, 17, 32642),
                (rect.Right - 1, rect.Top, 14, 32643), (rect.Left, rect.Bottom - 1, 16, 32643)
            })
            {
                Check(SendMessageW(handle, 0x0084, 0, PackPoint(x, y)) == hit, "边角缩放命中方向错误");
                object[] args = [handle, 0x0020, handle, (nint)(0x02000000 | hit), false];
                var result = (nint)windowMessage.Invoke(box, args)!;
                Check((bool)args[4] && result == 1 && GetCursor() == LoadCursorW(0, resource), "应主动设置对应方向的系统缩放光标");
            }
            Check(SendMessageW(handle, 0x0084, 0, PackPoint(midX, midY)) == 1, "内容区域应保留普通鼠标交互");
            Click(Field<Button>("_lockButton"));
            Check(SendMessageW(handle, 0x0084, 0, PackPoint(rect.Left, rect.Top)) == 1, "锁定时不能命中缩放边角");
            Click(Field<Button>("_lockButton"));
        }
        finally { SetCursor(previousCursor); }
        var collapse = Field<Button>("_collapseButton");
        var savePlacement = ownType.GetMethod("SavePlacementSilent", local)!;
        for (var i = 0; i < 3; i++)
        {
            savePlacement.Invoke(box, [false]);
            Click(collapse);
            Check(fence.Collapsed && Height() < originalHeight / 2 &&
                Field<Grid>("_body").Visibility == Visibility.Collapsed &&
                (string)collapse.ToolTip == "展开格子", "拖动后收起未同步实际窗口和内容");
            var collapsedRect = Bounds();
            Check(SendMessageW(handle, 0x0084, 0, PackPoint(collapsedRect.Left, collapsedRect.Top)) == 1, "收起时不能命中缩放边角");
            savePlacement.Invoke(box, [false]);
            Click(collapse);
            Check(!fence.Collapsed && Height() == originalHeight &&
                Field<Grid>("_body").Visibility == Visibility.Visible &&
                (string)collapse.ToolTip == "收起格子", "拖动收起的格子后展开未还原");
        }
        // 验证原屏绑定在 false 时不被改写，在 true（主动换屏）时更新为当前屏幕。
        var originalMonitor = fence.Monitor;
        var originalDeviceId = fence.MonitorDeviceId;
        fence = fence with { Monitor = @"\\.\DISPLAY_PROBE_OLD", MonitorDeviceId = "probe-device-old" };
        ownType.GetField("_fence", local)!.SetValue(box, fence);
        savePlacement.Invoke(box, [false]);
        Check(fence.Monitor == @"\\.\DISPLAY_PROBE_OLD" && fence.MonitorDeviceId == "probe-device-old",
            "普通保存尺寸位置不应改写原屏绑定");
        savePlacement.Invoke(box, [true]);
        Check(!string.IsNullOrWhiteSpace(fence.Monitor) && fence.Monitor != @"\\.\DISPLAY_PROBE_OLD",
            "主动换屏保存应更新原屏绑定");
        fence = fence with { Monitor = originalMonitor, MonitorDeviceId = originalDeviceId };
        ownType.GetField("_fence", local)!.SetValue(box, fence);

        var caption = Field<Grid>("_captionGrid");
        var title = Field<TextBlock>("_title");
        var tools = ownType.GetMethod("DisplayTools", local)!;
        double Center()
        {
            caption.Measure(new Size(320, 34));
            caption.Arrange(new Rect(0, 0, 320, 34));
            return title.TranslatePoint(new Point(title.ActualWidth / 2, 0), caption).X;
        }
        tools.Invoke(box, [false]);
        var idle = Center();
        tools.Invoke(box, [true]);
        Check(Math.Abs(idle - 160) <= 1 && Math.Abs(idle - Center()) <= 1, "标题悬停时应保持居中");

        var palette = new ContextMenu();
        ownType.GetMethod("PopulateAppearanceItems", local)!.Invoke(box, [palette]);
        var appearance = (StackPanel)((MenuItem)palette.Items[0]).Header;
        var opacity = appearance.Children.OfType<Slider>().Single();
        var labels = appearance.Children.OfType<Canvas>().Single();
        appearance.Measure(new Size(240, 200));
        appearance.Arrange(new Rect(0, 0, 240, 200));
        opacity.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        var track = (Track)opacity.Template.FindName("PART_Track", opacity);
        foreach (TextBlock label in labels.Children)
        {
            opacity.Value = int.Parse(label.Text) / 100.0;
            appearance.UpdateLayout();
            var center = track.Thumb.TranslatePoint(new Point(track.Thumb.ActualWidth / 2, 0), labels).X;
            var mark = label.TranslatePoint(new Point(label.ActualWidth / 2, 0), labels).X;
            Check(Math.Abs(center - mark) <= 1, $"不透明度 {label.Text}% 的刻度未对齐滑块中心");
        }

        ownType.GetMethod("BeginRename", local)!.Invoke(box, null);
        var editor = Field<TextBox>("_captionEditor");
        Check(editor.SelectedText == fence.Name, "内联改名未选中原有名称");
        Present(fence, []);
        Click(delete);
        Check(delete.Visibility == Visibility.Visible && deletes == 1, "空格的删除按钮不可用");
        var beforeClose = saves;
        editor.Text = "关闭期间的编辑";
        box.Close();
        editor.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, editor, null)
        { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Check(saves == beforeClose, "格子关闭期间的失焦不应保存或重入窗口更新");
        guide.Close();
        Console.WriteLine("Desktop box checks passed");
        return 0;
    }

    internal static void CheckDesktopContextMenu()
    {
        const string menuPath = "QBox.DesktopOrganizer";
        const string commands = @"ExtendedSubCommandsKey\Shell";
        var temporary = @"Software\QBox.DesktopProbe-" + Guid.NewGuid().ToString("N");
        var executable = Path.Combine(Path.GetTempPath(), "QBox Test", "QBox.exe");
        try
        {
            using var shell = Registry.CurrentUser.CreateSubKey(temporary);
            DesktopOrganizerMenu.Write(shell, true, executable, arrangementActive: true);
            using var menu = shell.OpenSubKey(menuPath, writable: true)!;
            using (var restore = menu.OpenSubKey(commands + @"\3.restore\command"))
                if (restore?.GetValue("") is not string command || !command.EndsWith(" --desktop-action restore", StringComparison.Ordinal))
                    throw new InvalidDataException("整理中右键缺少恢复命令");

            DesktopOrganizerMenu.Write(shell, true, executable);
            using (var direct = menu.OpenSubKey("command"))
            using (var cascade = menu.OpenSubKey(commands))
                if (cascade != null || !Equals(direct?.GetValue(""), $"\"{executable}\" --desktop-action organize") ||
                    DesktopOptions.Parse(["--desktop-action", "organize"]).OrganizerAction != DesktopAction.Organize)
                    throw new InvalidDataException("原生桌面右键入口必须直接执行一键整理");

            DesktopOrganizerMenu.Write(shell, true, executable, arrangementActive: true);
            using var stale = menu.OpenSubKey("command");
            using var submenu = menu.OpenSubKey(commands);
            if (stale != null || submenu?.SubKeyCount != 5)
                throw new InvalidDataException("开启整理后应切回完整子菜单");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(temporary, throwOnMissingSubKey: false); }
    }

    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint LoadCursorW(nint instance, nint name);
    [DllImport("user32.dll")] private static extern nint GetCursor();
    [DllImport("user32.dll")] private static extern nint SetCursor(nint cursor);
}
