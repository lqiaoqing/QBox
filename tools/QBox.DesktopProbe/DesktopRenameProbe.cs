using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QBox.Core.Organization;
using QBox.Desktop;
using QBox.Windows;

internal static class DesktopRenameProbe
{
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static int RunRenameOnly()
    {
        var tempRoot = Directory.CreateTempSubdirectory("qbox-rename-probe-");
        try
        {
            var shortFile = Path.Combine(tempRoot.FullName, "1.txt");
            var longFile = Path.Combine(tempRoot.FullName, "这是一个非常长的桌面文件名用于验证换行及编辑区域.txt");
            File.WriteAllText(shortFile, "a");
            File.WriteAllText(longFile, "b");

            var assembly = typeof(MainWindow).Assembly;
            var editorType = assembly.GetType("QBox.Desktop.Organization.DesktopRenameEditor", throwOnError: true)!;
            var beginMethod = editorType.GetMethod("Begin", AnyInstance)!;
            var cancelMethod = editorType.GetMethod("Cancel", AnyInstance)!;
            var isActiveProp = editorType.GetProperty("IsActive", AnyInstance)!;

            var host = new Canvas { Width = 400, Height = 300 };
            var window = new Window
            {
                Width = 400,
                Height = 300,
                Left = 100,
                Top = 100,
                Opacity = 0.01,
                AllowsTransparency = true,
                ShowActivated = true,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                Content = host
            };
            window.Show();
            window.Activate();
            PumpMs(window.Dispatcher, 40);
            window.UpdateLayout();

            var editor = Activator.CreateInstance(editorType, AnyInstance, null, [host], null)!;
            var titleHidden = false;
            var titleRestored = false;

            // 1. 验证短文件名紧凑宽度与选区
            beginMethod.Invoke(editor,
            [
                shortFile,
                "1.txt",
                1,
                new Rect(40, 80, 90, 20),
                new Rect(0, 0, 400, 300),
                true,
                new Action(() => titleHidden = true),
                new Action(() => titleRestored = true),
                CreateCommitDelegate(assembly, _ => 0 /* Committed */),
                null,
                null
            ]);
            window.UpdateLayout();
            Check((bool)isActiveProp.GetValue(editor)!, "短文件名重命名未激活");
            Check(titleHidden, "重命名期间原标题未隐藏");
            var shortBox = host.Children.OfType<TextBox>().Single();
            Check(shortBox.SelectionLength == 1, $"1.txt 默认选区应为 1，实际为 {shortBox.SelectionLength}");
            Check(shortBox.Width < 70, $"短文件名编辑框过宽: {shortBox.Width}");
            Check(shortBox.Background == Brushes.White && shortBox.Foreground == Brushes.Black, "编辑框配色未对齐原生");
            Check(shortBox.SelectionOpacity == 1.0 && Equals(shortBox.SelectionTextBrush, Brushes.White), "选区未启用深蓝底白字");
            cancelMethod.Invoke(editor, [false]);
            Check(titleRestored && !(bool)isActiveProp.GetValue(editor)!, "取消编辑后未恢复原标题或未关闭");
            Check(host.Children.OfType<TextBox>().Count() == 0, "取消编辑后 TextBox 未从画布移除");

            // 2. 验证长中文文件名自动换行高度扩展
            beginMethod.Invoke(editor,
            [
                longFile,
                Path.GetFileName(longFile),
                Path.GetFileNameWithoutExtension(longFile).Length,
                new Rect(40, 80, 90, 36),
                new Rect(0, 0, 400, 300),
                true,
                new Action(() => { }),
                new Action(() => { }),
                CreateCommitDelegate(assembly, _ => 0),
                null,
                null
            ]);
            window.UpdateLayout();
            var longBox = host.Children.OfType<TextBox>().Single();
            Check(longBox.ActualHeight > shortBox.ActualHeight + 16, $"长文件名编辑框应换行增高: short={shortBox.ActualHeight}, long={longBox.ActualHeight}");
            cancelMethod.Invoke(editor, [false]);

            // 3. 连续 100 次进入与退出资源泄漏检查
            var proc = Process.GetCurrentProcess();
            var handlesBefore = proc.HandleCount;
            var gdiBefore = GetGuiResources(proc.Handle, 0);
            var userBefore = GetGuiResources(proc.Handle, 1);

            for (var i = 0; i < 100; i++)
            {
                beginMethod.Invoke(editor,
                [
                    shortFile,
                    "1.txt",
                    1,
                    new Rect(40, 80, 90, 20),
                    new Rect(0, 0, 400, 300),
                    true,
                    new Action(() => { }),
                    new Action(() => { }),
                    CreateCommitDelegate(assembly, _ => 0),
                    null,
                    null
                ]);
                cancelMethod.Invoke(editor, [false]);
            }

            proc.Refresh();
            var handlesAfter = proc.HandleCount;
            var gdiAfter = GetGuiResources(proc.Handle, 0);
            var userAfter = GetGuiResources(proc.Handle, 1);
            Check(gdiAfter - gdiBefore <= 10, $"100 次重命名后 GDI 对象增长异常: {gdiBefore} -> {gdiAfter}");
            Check(userAfter - userBefore <= 10, $"100 次重命名后 USER 对象增长异常: {userBefore} -> {userAfter}");

            window.Close();

            // 4. 回归：新加入 Canvas 且尚未完成布局的 Tile 调用 TitleBoundsIn 时，不得退回左上角 (0,0)
            var tileType = assembly.GetType("QBox.Desktop.Organization.DesktopCanvasWindow+Tile", throwOnError: true)!;
            var newIcon = new DesktopIcon("新建 文本文档 (4).txt", shortFile, false, false, new(420, 320, 95, 122, 60));
            var tile = (FrameworkElement)Activator.CreateInstance(tileType, AnyInstance, null, [newIcon], null)!;
            tileType.GetMethod("Present", AnyInstance)!.Invoke(tile,
                [newIcon, new QBox.Windows.DesktopIconMetrics("Microsoft YaHei UI", 12, 400, false, true, 95, 122, 60, 0, 0), 1.0, 90, null]);
            var host2 = new Canvas { Width = 800, Height = 600 };
            Canvas.SetLeft(tile, 420);
            Canvas.SetTop(tile, 320);
            host2.Children.Add(tile);
            var titleRect = (Rect)tileType.GetMethod("TitleBoundsIn", AnyInstance)!.Invoke(tile, [host2])!;
            Check(titleRect.Left >= 400 && titleRect.Top >= 350, $"新建图标尚未布局时标题坐标异常退化为 {titleRect}");

            // 5. 真实 Shell 重命名与扩展名修改确认/取消检查
            var extTxt = Path.Combine(tempRoot.FullName, "ext-test.txt");
            var extLog = Path.Combine(tempRoot.FullName, "ext-test.log");
            File.WriteAllText(extTxt, "hello");
            try
            {
                var asked = false;
                DesktopShellActions.ExtensionChangeConfirmer = _ => { asked = true; return false; };
                var canceled = false;
                try { DesktopShellActions.Rename(0, extTxt, "ext-test.log"); }
                catch (OperationCanceledException) { canceled = true; }
                Check(asked && canceled && File.Exists(extTxt) && !File.Exists(extLog), "扩展名修改取消后不得改动原文件");

                DesktopShellActions.ExtensionChangeConfirmer = _ => true;
                var renamedExt = DesktopShellActions.Rename(0, extTxt, "ext-test.log");
                Check(renamedExt.Equals(extLog, StringComparison.OrdinalIgnoreCase) && File.Exists(extLog) && File.ReadAllText(extLog) == "hello",
                    "确认修改扩展名后真实文件重命名失败");

                // 5b. 重名冲突确认（拒绝回编辑保留原文件，同意递增编号不覆盖原文件）
                var existsTarget = Path.Combine(tempRoot.FullName, "exists.txt");
                var sourceTarget = Path.Combine(tempRoot.FullName, "source.txt");
                File.WriteAllText(existsTarget, "keep-exists");
                File.WriteAllText(sourceTarget, "keep-source");
                DesktopShellActions.NameConflictConfirmer = (_, _, _, _) => false;
                var conflictDeclined = false;
                try { DesktopShellActions.Rename(0, sourceTarget, "exists.txt"); }
                catch (DesktopShellActions.RenameConflictDeclinedException) { conflictDeclined = true; }
                Check(conflictDeclined && File.Exists(sourceTarget) && File.ReadAllText(existsTarget) == "keep-exists",
                    "拒绝重名建议后不得改动或覆盖磁盘文件");

                DesktopShellActions.NameConflictConfirmer = (_, _, _, suggested) => suggested == "exists (2).txt";
                var uniqueResult = DesktopShellActions.Rename(0, sourceTarget, "exists.txt");
                Check(Path.GetFileName(uniqueResult) == "exists (2).txt" && File.Exists(uniqueResult) &&
                    File.ReadAllText(existsTarget) == "keep-exists" && File.ReadAllText(uniqueResult) == "keep-source",
                    "重名自动编号后未正确保留两边文件内容");

                // 5c. 非法文件名拦截（直接报中文语法错误，不进 Shell 聚合错误框）
                var badSyntax = false;
                try { DesktopShellActions.Rename(0, uniqueResult, "bad*name.txt"); }
                catch (IOException error) when (error.Message.Contains("字符")) { badSyntax = true; }
                Check(badSyntax, "非法字符未被前置语法校验拦截");
            }
            finally
            {
                DesktopShellActions.ExtensionChangeConfirmer = null;
                DesktopShellActions.NameConflictConfirmer = null;
                DesktopShellActions.RenameErrorNotifier = null;
            }

            // 6. 真实 DesktopBoxWindow（图标模式 + 紧凑列表模式）原位重命名及改名后选择保持
            VerifyBoxInlineRenameAndSelection(assembly, tempRoot.FullName);

            Console.WriteLine($"Desktop rename probe passed (Handles: {handlesBefore}->{handlesAfter}, GDI: {gdiBefore}->{gdiAfter}, USER: {userBefore}->{userAfter})");
            return 0;
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    internal static int RunGesturesOnly()
    {
        var dblTime = System.Windows.Forms.SystemInformation.DoubleClickTime;
        var dragW = SystemParameters.MinimumHorizontalDragDistance;
        var dragH = SystemParameters.MinimumVerticalDragDistance;
        var gesture = new DesktopClickGesture();

        // 连续 50 次快速双击 -> 全部 Activate，0 次 PendingRename
        long t = 1000;
        for (var i = 0; i < 50; i++)
        {
            gesture.Press("item.txt", 30, 50, wasSelected: false, onTitle: true);
            var first = gesture.ReleaseWithOutcome("item.txt", 30, 50, t, dblTime, dragW, dragH);
            Check(first == DesktopClickOutcome.None, $"第 {i + 1} 次双击首击误触发 {first}");
            t += Math.Max(20, dblTime / 4);
            gesture.Press("item.txt", 30, 50, wasSelected: true, onTitle: true);
            var second = gesture.ReleaseWithOutcome("item.txt", 30, 50, t, dblTime, dragW, dragH);
            Check(second == DesktopClickOutcome.Activate, $"第 {i + 1} 次双击未激活: {second}");
            t += dblTime + 200;
        }

        // 连续 50 次慢速单击已选中文件名 -> 全部 PendingRename，0 次 Activate
        for (var i = 0; i < 50; i++)
        {
            gesture.Press("item.txt", 30, 50, wasSelected: true, onTitle: true);
            var outcome = gesture.ReleaseWithOutcome("item.txt", 30, 50, t, dblTime, dragW, dragH);
            Check(outcome == DesktopClickOutcome.PendingRename, $"第 {i + 1} 次慢速单击未进入待重命名: {outcome}");
            t += dblTime + 200;
        }

        // 连续 50 次选中后拖动 -> 全部 None，0 次 PendingRename
        for (var i = 0; i < 50; i++)
        {
            gesture.Press("item.txt", 30, 50, wasSelected: true, onTitle: true);
            var dragged = gesture.Move(30 + dragW + 2, 50, dragW, dragH);
            Check(dragged, $"第 {i + 1} 次拖动未达到系统拖动阈值");
            var outcome = gesture.ReleaseWithOutcome("item.txt", 30 + dragW + 2, 50, t, dblTime, dragW, dragH);
            Check(outcome == DesktopClickOutcome.None, $"第 {i + 1} 次拖动后误触发 {outcome}");
            t += dblTime + 200;
        }

        Console.WriteLine($"Desktop gestures probe passed (DoubleClickTime={dblTime}ms, Drag={dragW}x{dragH}, 50x3 loops OK)");
        return 0;
    }

    private static void VerifyBoxInlineRenameAndSelection(Assembly assembly, string rootDir)
    {
        var boxType = assembly.GetType("QBox.Desktop.Organization.DesktopBoxWindow", throwOnError: true)!;
        var commandsType = assembly.GetType("QBox.Desktop.Organization.DesktopItemCommands", throwOnError: true)!;
        var dropType = assembly.GetType("QBox.Desktop.Organization.DesktopDrop", throwOnError: true)!;
        var guidesType = assembly.GetType("QBox.Desktop.Organization.SnapGuideWindow", throwOnError: true)!;

        var fileA = Path.Combine(rootDir, "box-a.txt");
        var fileB = Path.Combine(rootDir, "box-b.txt");
        var fileARenamed = Path.Combine(rootDir, "box-a-renamed.txt");
        File.WriteAllText(fileA, "a");
        File.WriteAllText(fileB, "b");

        var iconA = new DesktopIcon("box-a.txt", fileA, false, false, new(0, 0, 60, 60, 40));
        var iconB = new DesktopIcon("box-b.txt", fileB, false, false, new(0, 0, 60, 60, 40));
        var iconARenamed = new DesktopIcon("box-a-renamed.txt", fileARenamed, false, false, new(0, 0, 60, 60, 40));

        var commands = Activator.CreateInstance(commandsType, AnyInstance, null,
            [
                new Action<DesktopIcon>(_ => { }),
                new Action<string, string>((_, _) => { }),
                new Action(() => { }),
                new Action<string>(_ => { }),
                new Func<Window, string[], bool>((_, _) => false)
            ], null)!;
        var guides = Activator.CreateInstance(guidesType, AnyInstance, null, null, null)!;
        var boxDropFunc = CreateBoxDropFunc(dropType);
        var images = new Dictionary<string, ImageSource?>(StringComparer.OrdinalIgnoreCase);

        foreach (var mode in new[] { DesktopFenceViewMode.MediumIcons, DesktopFenceViewMode.CompactList })
        {
            var fence = new DesktopFence(Guid.NewGuid(), "测试格子", DesktopFenceKind.Custom,
                System.Windows.Forms.Screen.PrimaryScreen!.DeviceName, -20000, 100, 320, 220, ViewMode: mode);
            var box = (Window)Activator.CreateInstance(boxType, AnyInstance, null,
                [
                    fence,
                    new Action<DesktopFence>(_ => { }),
                    new Action<DesktopFence>(_ => { }),
                    boxDropFunc,
                    new Action<DesktopIcon>(_ => { }),
                    new Action<Guid, string[]>((_, _) => { }),
                    new Action<Guid>(_ => { }),
                    new Action<Guid>(_ => { }),
                    commands,
                    new Func<Guid, IReadOnlyList<FenceBounds>>(_ => []),
                    new Action<DesktopAction>(_ => { }),
                    new Action(() => { }),
                    new Action(() => { }),
                    guides,
                    new Action<Guid, bool>((_, _) => { }),
                    false
                ], null)!;

            box.Left = 100;
            box.Top = 100;
            box.Opacity = 0.01;
            box.Show();
            box.Activate();
            PumpMs(box.Dispatcher, 60);
            boxType.GetMethod("Present", AnyInstance)!.Invoke(box, [fence, new[] { iconA, iconB }, images]);
            box.UpdateLayout();
            box.Activate();

            // 1. BeginItemRename 必须返回 true 并挂载原位 TextBox（禁止回退旧 Popup）
            var started = (bool)boxType.GetMethod("BeginItemRename", BindingFlags.Instance | BindingFlags.Public)!
                .Invoke(box, [fileA])!;
            Check(started, $"格子 {mode} 视图下 BeginItemRename 应返回 true");
            box.UpdateLayout();
            var selectionCanvas = (Canvas)boxType.GetField("_selectionCanvas", AnyInstance)!.GetValue(box)!;
            var inlineBox = selectionCanvas.Children.OfType<TextBox>().FirstOrDefault();
            Check(inlineBox != null && inlineBox.Text == "box-a.txt", $"格子 {mode} 视图下未出现原位编辑框");

            // 取消当前编辑后测试改名刷新选择保持
            var editor = boxType.GetField("_renameEditor", AnyInstance)!.GetValue(box)!;
            var cancelEditor = editor.GetType().GetMethod("Cancel", AnyInstance)!;
            cancelEditor.Invoke(editor, [false]);

            var list = (ListBox)boxType.GetField("_items", AnyInstance)!.GetValue(box)!;
            Check(list.SelectedIndex == 0, $"格子 {mode} 视图下重命名前应选中第 0 项");
            boxType.GetMethod("NotifyRenamed", AnyInstance)!.Invoke(box, [fileA, fileARenamed]);
            boxType.GetMethod("Present", AnyInstance)!.Invoke(box, [fence, new[] { iconARenamed, iconB }, images]);
            Check(list.SelectedIndex == 0, $"格子 {mode} 视图下 NotifyRenamed + Present 后丢失选中: SelectedIndex={list.SelectedIndex}");

            // 2. 编辑期间交换位置：编辑框坐标随目标移动，不丢失输入文本，且只有目标标题隐藏
            var presentMethod = boxType.GetMethod("Present", AnyInstance)!;
            var beginRename = boxType.GetMethod("BeginItemRename", BindingFlags.Instance | BindingFlags.Public)!;
            var findName = boxType.GetMethod("FindEntryName", BindingFlags.Static | BindingFlags.NonPublic)!;
            var fileC = Path.Combine(rootDir, "box-c.txt");
            File.WriteAllText(fileC, "c");
            var iconC = new DesktopIcon("box-c.txt", fileC, false, false, new(0, 0, 60, 60, 40));

            presentMethod.Invoke(box, [fence, new[] { iconA, iconB }, images]);
            box.Activate();
            box.UpdateLayout();
            Check((bool)beginRename.Invoke(box, [fileB])!, $"格子 {mode} 编辑第 2 项失败");
            box.UpdateLayout();
            var editBox = selectionCanvas.Children.OfType<TextBox>().Single();
            editBox.Text = "typing-keep";
            editBox.CaretIndex = 6;
            var beforeX = Canvas.GetLeft(editBox);
            var beforeY = Canvas.GetTop(editBox);

            // 交换顺序（B 移到第 1 位）+ 连续刷新多次 + 前面插入 C
            presentMethod.Invoke(box, [fence, new[] { iconB, iconA }, images]);
            box.UpdateLayout();
            var afterSwapX = Canvas.GetLeft(editBox);
            var afterSwapY = Canvas.GetTop(editBox);
            Check(editBox.Text == "typing-keep" && editBox.CaretIndex == 6, $"格子 {mode} 重排后输入内容或光标丢失");
            Check(mode == DesktopFenceViewMode.CompactList ? afterSwapY < beforeY : afterSwapX < beforeX,
                $"格子 {mode} 交换位置后编辑框未跟随移动: ({beforeX},{beforeY}) -> ({afterSwapX},{afterSwapY})");

            // 前面插入 C 并连续刷新 10 次，验证目标标题隐藏、其他标题全部 Visible
            for (var r = 0; r < 10; r++)
                presentMethod.Invoke(box, [fence, new[] { iconC, iconB, iconA }, images]);
            box.UpdateLayout();
            foreach (var item in list.Items)
            {
                if (list.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem container)
                {
                    var tb = (TextBlock?)findName.Invoke(null, [container]);
                    Check(tb != null, "未能获取容器标题");
                    var expectedVis = tb!.Text == "box-b.txt" ? Visibility.Hidden : Visibility.Visible;
                    Check(tb.Visibility == expectedVis, $"格子 {mode} 刷新后标题 {tb.Text} 可见性异常: {tb.Visibility}");
                }
            }

            // 按 Esc 取消后，所有标题全部 Visible，且焦点/选中保持在编辑目标 (index=1 即 B)
            var hwnd = new System.Windows.Interop.WindowInteropHelper(box).Handle;
            PostMessageW(hwnd, 0x0100, (IntPtr)0x1B, (IntPtr)1);
            PostMessageW(hwnd, 0x0101, (IntPtr)0x1B, IntPtr.Zero);
            PumpMs(box.Dispatcher, 150);
            box.UpdateLayout();
            Check(list.SelectedIndex == 1, $"格子 {mode} 刷新后 Esc 选中未留在目标项(期望 1): 实际 {list.SelectedIndex}");

            // 2b. 精确复现：F2 编辑第 0 项 -> 改名 Tab 到第 1 项 -> 刷新 -> Esc 取消第 1 项，验证选中仍为第 1 项
            var tabSrc = Path.Combine(rootDir, $"tab-{mode}-A.txt");
            var tabDst = Path.Combine(rootDir, $"tab-{mode}-Z.txt");
            File.WriteAllText(tabSrc, "tab");
            var iconTabSrc = new DesktopIcon(Path.GetFileName(tabSrc), tabSrc, false, false, new(0, 0, 60, 60, 40));
            var iconTabDst = new DesktopIcon(Path.GetFileName(tabDst), tabDst, false, false, new(0, 0, 60, 60, 40));
            presentMethod.Invoke(box, [fence, new[] { iconTabSrc, iconB }, images]);
            box.UpdateLayout();
            var row0 = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            box.Activate();
            row0.IsSelected = true;
            row0.Focus();
            PostMessageW(hwnd, 0x0100, (IntPtr)0x71, (IntPtr)1); // F2
            PostMessageW(hwnd, 0x0101, (IntPtr)0x71, IntPtr.Zero);
            // F2 经消息队列派发，按编辑器实际就绪条件等待，超时保留焦点信息便于定位。
            var deadline = Environment.TickCount64 + 2000;
            while (!selectionCanvas.Children.OfType<TextBox>().Any() && Environment.TickCount64 < deadline)
                PumpMs(box.Dispatcher, 20);
            var tabBox = selectionCanvas.Children.OfType<TextBox>().SingleOrDefault()
                ?? throw new InvalidOperationException($"格子 {mode} F2 未进入编辑，激活={box.IsActive}，焦点={Keyboard.FocusedElement}");
            tabBox.Text = Path.GetFileName(tabDst);
            PostMessageW(hwnd, 0x0100, (IntPtr)0x09, (IntPtr)1); // Tab
            PostMessageW(hwnd, 0x0101, (IntPtr)0x09, IntPtr.Zero);
            PumpMs(box.Dispatcher, 150);
            presentMethod.Invoke(box, [fence, new[] { iconTabDst, iconB }, images]);
            PumpMs(box.Dispatcher, 120);
            box.Activate();
            PostMessageW(hwnd, 0x0100, (IntPtr)0x1B, (IntPtr)1); // Esc
            PostMessageW(hwnd, 0x0101, (IntPtr)0x1B, IntPtr.Zero);
            PumpMs(box.Dispatcher, 150);
            Check(list.SelectedIndex == 1, $"Tab->刷新->Esc 后选中跳回: {list.SelectedIndex}");
            foreach (var item in list.Items)
            {
                if (list.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem container)
                {
                    var tb = (TextBlock?)findName.Invoke(null, [container]);
                    Check(tb != null && tb.Visibility == Visibility.Visible, $"格子 {mode} 退出编辑后仍有隐藏标题: {tb?.Text}");
                }
            }

            // 3. 编辑期间删除目标文件，编辑器自动退出
            Check((bool)beginRename.Invoke(box, [fileB])!, "再次开启重命名失败");
            presentMethod.Invoke(box, [fence, new[] { iconC, iconA }, images]);
            box.UpdateLayout();
            var isActiveProp = editor.GetType().GetProperty("IsActive", AnyInstance)!;
            Check(!(bool)isActiveProp.GetValue(editor)!, $"格子 {mode} 目标被删除后编辑器未退出");

            // 4. 编辑期间切换视图模式，清理旧编辑器且新视图标题全部可见
            Check((bool)beginRename.Invoke(box, [fileA])!, "切换视图前开启重命名失败");
            var otherMode = mode == DesktopFenceViewMode.CompactList ? DesktopFenceViewMode.MediumIcons : DesktopFenceViewMode.CompactList;
            presentMethod.Invoke(box, [fence with { ViewMode = otherMode }, new[] { iconC, iconA }, images]);
            box.UpdateLayout();
            Check(!(bool)isActiveProp.GetValue(editor)!, $"格子从 {mode} 切换视图后残留旧编辑框");
            Check(selectionCanvas.Children.OfType<TextBox>().Count() == 0, "切换视图后仍有 TextBox 残留");

            box.Close();
        }
        (guides as Window)?.Close();
    }

    private static void PumpMs(System.Windows.Threading.Dispatcher dispatcher, int ms)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var dt = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(ms),
            System.Windows.Threading.DispatcherPriority.Background, (_, _) => frame.Continue = false, dispatcher);
        dt.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        dt.Stop();
    }

    private static Delegate CreateBoxDropFunc(Type dropType)
    {
        var funcType = typeof(Func<,,,,,>).MakeGenericType(dropType, typeof(Guid), typeof(nint), typeof(string), typeof(bool), typeof(bool));
        var p1 = System.Linq.Expressions.Expression.Parameter(dropType);
        var p2 = System.Linq.Expressions.Expression.Parameter(typeof(Guid));
        var p3 = System.Linq.Expressions.Expression.Parameter(typeof(nint));
        var p4 = System.Linq.Expressions.Expression.Parameter(typeof(string));
        var p5 = System.Linq.Expressions.Expression.Parameter(typeof(bool));
        return System.Linq.Expressions.Expression.Lambda(funcType, System.Linq.Expressions.Expression.Constant(false), p1, p2, p3, p4, p5).Compile();
    }

    private static Delegate CreateCommitDelegate(Assembly assembly, Func<string, int> handler)
    {
        var resultEnum = assembly.GetType("QBox.Desktop.Organization.RenameCommitResult", throwOnError: true)!;
        var funcType = typeof(Func<,>).MakeGenericType(typeof(string), resultEnum);
        var param = System.Linq.Expressions.Expression.Parameter(typeof(string), "text");
        var call = System.Linq.Expressions.Expression.Call(
            System.Linq.Expressions.Expression.Constant(handler.Target),
            handler.Method,
            param);
        var cast = System.Linq.Expressions.Expression.Convert(call, resultEnum);
        return System.Linq.Expressions.Expression.Lambda(funcType, cast, param).Compile();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
}
