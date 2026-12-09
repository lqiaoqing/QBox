using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using QBox.Core.Organization;
using QBox.Desktop;
using QBox.Windows;

internal static class DesktopProjectProbe
{
    internal static void Run(MainWindow owner)
    {
        var directory = Directory.CreateTempSubdirectory("qbox-desktop-projects-");
        try
        {
            const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var type = typeof(MainWindow).Assembly.GetType("QBox.Desktop.Organization.DesktopOrganizer", true)!;
            using var organizer = (IDisposable)Activator.CreateInstance(type, members, null,
                [owner, directory.FullName, (Action<Exception>)(error => throw new InvalidDataException("项目管理无法保存", error)),
                    (Func<string, bool>)(_ => true)], null)!;
            var stateField = type.GetField("_state", members)!;
            DesktopOrganizerState Current() => (DesktopOrganizerState)stateField.GetValue(organizer)!;
            var fence = new DesktopFence(Guid.NewGuid(), "第一个格子");
            var position = new DesktopWidgetPlacement(null, 0, 0, 240, 220);
            var note = new DesktopStickyNote(Guid.NewGuid(), "", "", NoteColor.Sand, position, DateTimeOffset.UnixEpoch);
            var todo = new DesktopTodoList(Guid.NewGuid(), "空待办", [], position);
            stateField.SetValue(organizer, DesktopOrganizerState.Empty with { Enabled = true, Fences = [fence], HasLayout = true,
                Widgets = DesktopWidgetsConfig.Empty with { Notes = [note], Todos = [todo] } });
            // 使用同一套面板和持久化入口，避免把探针窗口或便签挂到当前 Explorer。
            type.GetField("_hidden", members)!.SetValue(organizer, true);
            var panel = (ScrollViewer)type.GetMethod("Build", members)!.Invoke(organizer, null)!;
            IEnumerable<T> Find<T>(DependencyObject node) where T : DependencyObject
            {
                if (node is T match) yield return match;
                foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                    foreach (var matchChild in Find<T>(child)) yield return matchChild;
            }
            Button Row(string title) => Find<Button>(panel).Single(button => AutomationProperties.GetName(button) == $"管理{title}");
            Button Action(string label) => Find<Button>(panel).Single(button => Equals(button.Content, label));
            ContextMenu OpenMenu(Button button)
            {
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                var menu = button.ContextMenu!;
                menu.IsOpen = false;
                return menu;
            }
            void ClickMenu(Button button, string label)
            {
                var item = OpenMenu(button).Items.OfType<MenuItem>().Single(entry => Equals(entry.Header, label));
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
            void Check(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }

            Check(Action("一键整理桌面").Visibility == Visibility.Collapsed &&
                Action("＋ 新建 ▾").Visibility == Visibility.Visible, "开启整理后未切换主操作");
            Check(Action("按 Windows 位置摆放").Visibility == Visibility.Visible &&
                DesktopActions.CanUseArrangement(DesktopAction.UseWindowsIconPositions, false), "缺少恢复散放图标位置的入口");
            Check(OpenMenu(Action("＋ 新建 ▾")).Items.Count == 3, "新建菜单缺少项目类型");
            var noteRow = Row("未命名便签");
            Check(OpenMenu(noteRow).Items.OfType<MenuItem>().Any(item => Equals(item.Header, "改名…")), "项目菜单缺少改名入口");
            type.GetMethod("RenameProject", members)!.Invoke(organizer, [DesktopProjectKind.Note, note.Id, "便签改名"]);
            Check(Current().Widgets!.Notes.Single().Title == "便签改名" && ReferenceEquals(noteRow, Row("便签改名")),
                "便签改名没有同步到原行和配置");
            ClickMenu(Row("空待办"), "删除");
            Check(Current().Widgets!.Todos.Length == 0 && ReferenceEquals(noteRow, Row("便签改名")), "删除待办时重建了其他项目行");

            stateField.SetValue(organizer, Current() with
            {
                Widgets = Current().Widgets! with { Todos = [todo with { Title = "新待办" }] }
            });
            type.GetMethod("UpdateProjectControls", members)!.Invoke(organizer, null);
            var todoRow = Row("新待办");
            ClickMenu(Row("第一个格子"), "解散格子");
            Check(Current().Fences.Length == 0 && ReferenceEquals(todoRow, Row("新待办")), "解散格子影响了别的项目");
            var backups = OpenMenu(Find<Button>(panel).Single(button => AutomationProperties.GetName(button) == "布局与备份的更多操作"));
            Check(backups.Items.OfType<MenuItem>().Count(item => Equals(item.Header, "导出布局…") || Equals(item.Header, "导入布局…")) == 2,
                "布局菜单缺少导入或导出入口");
            var settings = new StackPanel();
            var general = new StackPanel();
            typeof(MainWindow).GetMethod("AddDesktopSettings", members)!.Invoke(owner, [settings]);
            typeof(MainWindow).GetMethod("AddGeneralSettings", members)!.Invoke(owner, [general]);
            Check(Find<Button>(general).Any(button => Equals(button.Content, "检查更新")), "关于 QBox 缺少产品更新入口");
            CheckProductUpdate(type.Assembly, directory.FullName);
            CheckMissingDisplayGrid(type);
            bool HasLabel(DependencyObject tree, string label) => Find<TextBlock>(tree).Any(item => item.Text == label);
            Check(HasLabel(general, "登录 Windows 时启动 QBox") && !HasLabel(settings, "登录 Windows 时启动 QBox"),
                "登录启动应在通用设置");
            Check(HasLabel(settings, "整理快捷键") && HasLabel(settings, "当前：已禁用"), "整理快捷键默认应禁用");
            Check(Find<Button>(settings).Any(button => Equals(button.Content, "录入自定义…")), "整理快捷键缺少自定义录入");
            Check(HasLabel(panel, "显示桌面助手") && HasLabel(panel, "本地天气") && !HasLabel(settings, "显示桌面助手"),
                "桌面助手和天气应在桌面整理页");
            Check(!HasLabel(panel, "天气城市") && !HasLabel(settings, "双击桌面空白处隐藏或显示项目"),
                "整理页或设置仍包含已移除的选项");
            panel.Measure(new Size(410, 520));
            panel.Arrange(new Rect(0, 0, 410, 520));
            panel.UpdateLayout();
            foreach (var label in new[] { "保存当前布局", "切换布局 ▾" })
            {
                var button = Find<Button>(panel).Single(item => Equals(item.Content, label));
                Check(button.ActualWidth > 0 && button.TranslatePoint(new Point(button.ActualWidth, 0), panel).X <= 410,
                    "窄窗口裁切布局操作：" + label);
            }

            var preferences = DesktopWidgetsConfig.Empty with { ShowAssistant = true, ShowClockWeather = true,
                WeatherEnabled = true, AssistantPlacement = position };
            stateField.SetValue(organizer, Current() with { Fences = [fence], Widgets = preferences });
            var assistantType = type.Assembly.GetType("QBox.Desktop.Organization.Widgets.DesktopAssistantWindow", true)!;
            var weatherType = type.Assembly.GetType("QBox.Desktop.Organization.Widgets.WeatherService", true)!;
            var assistant = (Window)Activator.CreateInstance(assistantType, members, null,
                [position, Activator.CreateInstance(weatherType, [directory.FullName]), (Action<DesktopWidgetPlacement>)(_ => { }),
                    (Func<IReadOnlyList<FenceBounds>>)(() => []), (Action)(() => { }), (Action)(() => { }),
                    (Action<string>)(_ => { }), new (string Label, Action Invoke)[] { ("桌面整理", () => { }) }, null,
                    (Action<DesktopAssistantAppearance>)(_ => { })], null)!;
            var widgetWindows = (System.Collections.IDictionary)type.GetField("_widgetWindows", members)!.GetValue(organizer)!;
            widgetWindows.Add("assistant", assistant);
            var presentAssistant = assistantType.GetMethod("Present", members)!;
            presentAssistant.Invoke(assistant, [preferences with { WeatherEnabled = false }, false]);
            Check(HasLabel(assistant, "一键整理"), "未整理时助手入口应显示一键整理");
            presentAssistant.Invoke(assistant, [preferences with { WeatherEnabled = false }, true]);
            Check(HasLabel(assistant, "恢复桌面"), "已整理时助手入口应显示恢复桌面");

            var closed = false;
            assistant.Closed += (_, _) => closed = true;
            type.GetMethod("UpdateWidgetControls", members)!.Invoke(organizer, [preferences]);
            var assistantToggle = Find<CheckBox>(panel).Single(toggle => AutomationProperties.GetName(toggle) == "显示桌面助手");
            Check(assistantToggle.IsChecked == true, "恢复前助手应开启");
            var changedPlacement = position with { Left = 64, Locked = true };
            var layout = (Current() with { Widgets = preferences with { WeatherEnabled = false, AssistantPlacement = changedPlacement } })
                .CaptureLayout("另一个位置");
            stateField.SetValue(organizer, (Current() with { Widgets = preferences with { WeatherEnabled = false } }).WithLayout(layout));
            type.GetField("_hidden", members)!.SetValue(organizer, false);
            type.GetMethod("SyncWidgets", members)!.Invoke(organizer, null);
            var widgetPlacement = assistantType.BaseType!.GetProperty("Placement", members)!.GetValue(assistant);
            Check(Equals(widgetPlacement, changedPlacement), "应用快照应把已打开的助手移到保存的位置");
            stateField.SetValue(organizer, Current() with { Widgets = preferences });

            // 走快捷键的实际整理切换入口，助手探针始终保持未挂到 Explorer 的状态。
            var transferring = type.GetField("_transferring", members)!;
            transferring.SetValue(organizer, true);
            type.GetMethod("ToggleArrangement", members)!.Invoke(organizer, null);
            Check(Current().Enabled && !closed, "文件传输结束前不能恢复桌面或关闭助手");
            transferring.SetValue(organizer, false);
            type.GetMethod("RunQueuedAction", members)!.Invoke(organizer, null);
            var stored = DesktopOrganizerStateFile.Read(Path.Combine(directory.FullName, "desktop-organization.json"), (_, _) => { });
            Check(closed && !widgetWindows.Contains("assistant") && assistantToggle.IsChecked == false && !stored.Enabled,
                "恢复桌面应关闭助手窗口并同步界面开关");
            Check(!stored.AssistantVisible && stored.Widgets is { ShowAssistant: true, ShowClockWeather: true, WeatherEnabled: true } saved &&
                saved.AssistantPlacement == position && stored.WithArrangementEnabled(true).AssistantVisible,
                "恢复桌面应暂时隐藏助手，继续整理时保留原来的显示偏好");
            Check(stored.Fences.Single() == fence, "恢复桌面应保留已保存布局");

            var place = type.GetMethod("PlaceNewFence", members)!;
            var screen = place.GetParameters()[1].ParameterType.GetProperty("PrimaryScreen")!.GetValue(null)!;
            var newFence = (DesktopFence)place.Invoke(organizer, [DesktopOrganizerState.Empty, screen, "新建格子", false])!;
            Check(newFence.Width == 260 && newFence.Opacity == .5, "新建空白格子的默认宽度或不透明度错误");
            type.GetField("_hidden", members)!.SetValue(organizer, true);
            type.GetMethod("AddNote", members)!.Invoke(organizer, null);
            type.GetMethod("AddTodo", members)!.Invoke(organizer, null);
            Check(Current().Widgets!.Notes.Single().Placement.Width == 260 && Current().Widgets!.Todos.Single().Placement.Width == 260,
                "新建便签、待办与空白格子的默认宽度应相同");

            // 在后台读取本地测试图标时保留已有位图，同时清理已不在画面中的项目。
            var target = Path.Combine(directory.FullName, "待刷新的图标.txt");
            var removed = Path.Combine(directory.FullName, "已移除的图标.txt");
            var item = new DesktopIcon("待刷新的图标", target, false, false, new(0, 0, 72, 96, 32));
            var metrics = new DesktopIconMetrics("Segoe UI", 12, 400, false, true, 72, 96, 32, 0, 0);
            var computer = new DesktopIcon("此电脑", "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}", false, true, item.Position);
            var bin = new DesktopIcon("回收站", "::{645FF040-5081-101B-9F08-00AA002F954E}", false, true, item.Position);
            var full = new DesktopIconSnapshot(1, metrics, [item, computer, bin], 3);
            var incomplete = full with { Icons = [item], NativeItemCount = 0 };
            var catalog = type.GetMethod("ReadSettledIconCatalogAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            DesktopIconSnapshot Refresh(Func<DesktopIconSnapshot> read) =>
                ((Task<DesktopIconSnapshot>)catalog.Invoke(null, [full, read, CancellationToken.None])!).GetAwaiter().GetResult();
            var reads = 0;
            Check(ReferenceEquals(Refresh(() => ++reads == 1 ? incomplete : full), full) && reads == 2,
                "刷新期间不能发布缺少此电脑和回收站的快照");
            var hiddenBin = full with { Icons = [item, computer], NativeItemCount = 2 };
            reads = 0;
            Check(ReferenceEquals(Refresh(() => { reads++; return hiddenBin; }), hiddenBin) && reads == 3,
                "Windows 持续隐藏的系统图标应消失");
            reads = 0;
            Check(ReferenceEquals(Refresh(() => { reads++; return full; }), full) && reads == 1,
                "正常目录读取不应产生额外扫描");
            stateField.SetValue(organizer, Current() with { Assignments = [new(target, fence.Id)] });
            type.GetField("_snapshot", members)!.SetValue(organizer, new DesktopIconSnapshot(0, metrics, [item]));
            type.GetField("_hidden", members)!.SetValue(organizer, false);
            var images = (Dictionary<string, ImageSource?>)type.GetField("_images", members)!.GetValue(organizer)!;
            var sizes = (Dictionary<string, int>)type.GetField("_imageSizes", members)!.GetValue(organizer)!;
            var oldImage = new DrawingImage();
            images[target] = images[removed] = oldImage;
            sizes[target] = sizes[removed] = 32;
            type.GetMethod("LoadMissingImages", members)!.Invoke(organizer, [true]);
            Check(ReferenceEquals(images[target], oldImage) && !images.ContainsKey(removed), "刷新时应保留现有图标并移除失效项");
            var setImage = type.GetMethod("SetImage", members)!;
            setImage.Invoke(organizer, [target, null]);
            Check(ReferenceEquals(images[target], oldImage), "单个图标读取失败时应继续显示旧图标");
            var replacementImage = new DrawingImage();
            setImage.Invoke(organizer, [target, replacementImage]);
            Check(ReferenceEquals(images[target], replacementImage), "新图标到达后应替换旧位图");
            type.GetMethod("ResetImages", members)!.Invoke(organizer, null);

            var canvasType = type.Assembly.GetType("QBox.Desktop.Organization.DesktopCanvasWindow", true)!;
            var desktop = (Window)Activator.CreateInstance(canvasType, members, null, [screen, null, null, null, null, null, null], null)!;
            try
            {
                var layer = (Canvas)canvasType.GetField("_canvas", members)!.GetValue(desktop)!;
                var wallpaper = (Canvas)canvasType.GetField("_wallpaperLayer", members)!.GetValue(desktop)!;
                var flashTimer = (DispatcherTimer)canvasType.GetField("_flashTimer", members)!.GetValue(desktop)!;
                canvasType.GetMethod("FlashRefresh", members)!.Invoke(desktop, null);
                Check(layer.Visibility == Visibility.Hidden && wallpaper.Visibility == Visibility.Visible && !flashTimer.IsEnabled,
                    "刷新只应隐藏图标层，第一帧前不开始恢复计时");
                // 模拟 Explorer 同步调用越过原先的计时窗口，再等待 WPF 实际派发 Rendering。
                Thread.Sleep(35);
                var sawHiddenFrame = false;
                void OnRendering(object? sender, EventArgs args) =>
                    sawHiddenFrame |= layer.Visibility == Visibility.Hidden && flashTimer.IsEnabled;
                var frame = new DispatcherFrame();
                var stop = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                stop.Tick += (_, _) => { stop.Stop(); frame.Continue = false; };
                CompositionTarget.Rendering += OnRendering;
                try
                {
                    stop.Start();
                    Dispatcher.PushFrame(frame);
                }
                finally { CompositionTarget.Rendering -= OnRendering; }
                Check(sawHiddenFrame && layer.Visibility == Visibility.Visible && !flashTimer.IsEnabled,
                    "至少提交一帧隐藏的图标层后才恢复显示");
            }
            finally { desktop.Close(); }
        }
        finally
        {
            foreach (var file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    private static void CheckMissingDisplayGrid(Type organizer)
    {
        var screen = System.Windows.Forms.Screen.PrimaryScreen!;
        var display = organizer.Assembly.GetType("QBox.Desktop.Organization.DesktopDisplay", true)!;
        var monitor = (DesktopMonitorGeometry)display.GetMethod("Geometry", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [screen])!;
        var originX = monitor.WorkArea.Left + 14;
        var originY = monitor.WorkArea.Top + 2;
        const int cellWidth = 76, cellHeight = 100;
        var metrics = new DesktopIconMetrics("Segoe UI", 12, 400, false, true, cellWidth, cellHeight, 48,
            originX, originY, Scale: monitor.Scale);
        const string missing = "old-display-grid-probe";
        // 上一套网格保留第 2 列和第 2 行空位，同时包含至少三行三列可恢复的步长。
        (int Column, int Row)[] cells = [(0, 0), (1, 0), (3, 0), (0, 1), (1, 1), (0, 3)];
        var icons = cells.Select((_, i) => new DesktopIcon($"测试{i}", $"item{i}.lnk", false, false,
            new DesktopIconPosition(originX, originY + i * cellHeight, cellWidth, cellHeight, 48))).ToArray();
        var saved = cells.Select((cell, i) => new DesktopLoosePosition(icons[i].Target, monitor.Name,
            cell.Column * 2, cell.Row * 2, originX + cell.Column * 2 * cellWidth, originY + cell.Row * 2 * cellHeight,
            new DesktopAnchor(missing, (14 + cell.Column * 150) / monitor.Scale, (2 + cell.Row * 202) / monitor.Scale))).ToArray();
        var state = DesktopOrganizerState.Empty with { LooseLayout = saved };
        var complete = organizer.GetMethod("CompleteLooseLayout", BindingFlags.Static | BindingFlags.NonPublic)!;
        var snapshot = new DesktopIconSnapshot(0, metrics, icons);
        DesktopLoosePosition[] Complete(DesktopOrganizerState layout, DesktopIconSnapshot icons, bool native = false) =>
            (DesktopLoosePosition[])complete.Invoke(null, [layout, icons, native])!;
        var restored = Complete(state, snapshot);
        for (var i = 0; i < cells.Length; i++)
        {
            var target = restored.Single(item => item.Target == saved[i].Target);
            var (column, row) = cells[i];
            if (target.Monitor != monitor.Name || target.X != originX + column * cellWidth ||
                target.Y != originY + row * cellHeight || target.Anchor != saved[i].Anchor! with { GridCol = column, GridRow = row })
                throw new InvalidDataException("旧屏幕布局未按当前网格恢复原行列和锚点");
        }
        var repeated = Complete(state with { LooseLayout = restored }, snapshot);
        if (!repeated.SequenceEqual(restored)) throw new InvalidDataException("重复恢复改变了已换算好的散放位置");

        // 原屏重新可用后网格尺寸变了，旧 DPI 坐标仍可能很大，但不能让图标再次隔格。
        const int returnedWidth = 150, returnedHeight = 204;
        var returnedSnapshot = snapshot with { Metrics = metrics with { CellWidth = returnedWidth, CellHeight = returnedHeight } };
        var oldMonitorReturned = restored.Select(item => item with { Monitor = missing, Anchor = item.Anchor! with
        {
            Monitor = monitor.Name,
            OffsetX = (14 + item.GridCol * returnedWidth * 2) / monitor.Scale,
            OffsetY = (2 + item.GridRow * returnedHeight * 2) / monitor.Scale
        } }).ToArray();
        var returned = Complete(state with { LooseLayout = oldMonitorReturned }, returnedSnapshot);
        var legacyReturned = oldMonitorReturned.Select(item => item with { Anchor = item.Anchor! with { GridCol = null, GridRow = null } }).ToArray();
        var migrated = Complete(state with { LooseLayout = legacyReturned }, returnedSnapshot);
        for (var i = 0; i < cells.Length; i++)
        {
            var (column, row) = cells[i];
            var position = returned.Single(item => item.Target == saved[i].Target);
            if (position.X != originX + column * returnedWidth || position.Y != originY + row * returnedHeight ||
                position != migrated.Single(item => item.Target == saved[i].Target))
                throw new InvalidDataException("原屏重新出现时恢复了旧像素间距，或未能迁移 1.2.22 的回退布局");
        }

        // 已经保存为当前屏幕格号的稀疏布局会被普通整理沿用，显式恢复才从 Windows 重新读取坐标。
        var sparse = saved.Select(item => DesktopPlacement.Capture(item.Target, monitor, item.GridCol, item.GridRow, item.X, item.Y)).ToArray();
        var assigned = new DesktopIconAssignment(sparse[0].Target, Guid.NewGuid());
        var repair = state with { Assignments = [assigned], LooseLayout = sparse };
        var ordinary = Complete(repair, snapshot);
        var corrected = Complete(repair, snapshot, native: true);
        if (ordinary.Single(item => item.Target == sparse[1].Target).X != sparse[1].X ||
            corrected.Single(item => item.Target == assigned.Target) != sparse[0])
            throw new InvalidDataException("普通整理或修复改变了应保留的图标位置");
        for (var i = 1; i < icons.Length; i++)
        {
            var position = corrected.Single(item => item.Target == icons[i].Target);
            if (position.X != originX || position.Y != originY + i * cellHeight || position.Anchor?.GridRow != i)
                throw new InvalidDataException("已保存的稀疏位置未被 Windows 网格坐标替换");
        }
        if (!Complete(repair with { LooseLayout = corrected }, snapshot).SequenceEqual(corrected))
            throw new InvalidDataException("再次整理后恢复了已替换的散放位置");
    }

    private static void CheckProductUpdate(Assembly desktop, string directory)
    {
        var updates = desktop.GetType("QBox.Desktop.ProductUpdates", true)!;
        const BindingFlags methods = BindingFlags.Static | BindingFlags.NonPublic;
        var reader = updates.GetMethod("ReadPublishedUpdate", methods)!;
        var saver = updates.GetMethod("SaveVerifiedInstallerAsync", methods)!;
        var bytes = "qbox updater probe"u8.ToArray();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var fixture = $$"""{"tag_name":"v1.2.22","assets":[{"name":"QBox-Setup-1.2.22-x64.exe","browser_download_url":"https://github.com/lqiaoqing/QBox/releases/download/v1.2.22/QBox-Setup-1.2.22-x64.exe","size":{{bytes.Length}},"digest":"sha256:{{hash}}"}]}""";
        object? Parse(string json)
        {
            using var release = System.Text.Json.JsonDocument.Parse(json);
            return reader.Invoke(null, [release.RootElement]);
        }
        var update = Parse(fixture) ?? throw new InvalidDataException("有效正式安装包未被识别");
        if (Parse(fixture.Replace("github.com/lqiaoqing", "github.com/other", StringComparison.Ordinal)) != null ||
            Parse(fixture.Replace("sha256:", "sha1:", StringComparison.Ordinal)) != null ||
            Parse(fixture.Replace("v1.2.22", "v1.2.22-beta", StringComparison.Ordinal)) != null ||
            Parse("""{"tag_name":"v1.2.22","assets":[{"name":"source.zip"}]}""") != null)
            throw new InvalidDataException("无有效校验或不属于正式发布的安装包被识别为更新");

        string Save(byte[] content)
        {
            using var source = new MemoryStream(content);
            var download = (Task<string>)saver.Invoke(null, [update, directory, source, new Progress<int>(), CancellationToken.None])!;
            return download.GetAwaiter().GetResult();
        }
        var path = Save(bytes);
        var cache = Path.GetDirectoryName(path)!;
        try
        {
            // 同样长度的损坏包必须拒绝，已校验的缓存不能被覆盖。
            var damaged = bytes.ToArray();
            damaged[0] ^= 1;
            try { Save(damaged); throw new InvalidOperationException("损坏的更新包通过了校验"); }
            catch (InvalidDataException) { }
            if (!File.ReadAllBytes(path).SequenceEqual(bytes) || Directory.GetFiles(cache).Length != 1)
                throw new InvalidDataException("失败的更新污染了已校验的缓存");
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(cache);
        }
    }
}
