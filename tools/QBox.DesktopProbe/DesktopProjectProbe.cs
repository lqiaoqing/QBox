using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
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
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var organizerField = typeof(MainWindow).GetField("_desktopOrganizer", members)!;
        var previousOrganizer = organizerField.GetValue(owner);
        var directory = Directory.CreateTempSubdirectory("qbox-desktop-projects-");
        try
        {
            var type = typeof(MainWindow).Assembly.GetType("QBox.Desktop.Organization.DesktopOrganizer", true)!;
            using var organizer = (IDisposable)Activator.CreateInstance(type, members, null,
                [owner, directory.FullName, (Action<Exception>)(error => throw new InvalidDataException("项目管理无法保存", error)),
                    (Func<string, bool>)(_ => true)], null)!;
            // 设置页和桌面整理页共用此探针的整理器与独立配置。
            organizerField.SetValue(owner, organizer);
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

            Check(Action("一键整理桌面").Visibility == Visibility.Collapsed &&
                Action("＋ 新建 ▾").Visibility == Visibility.Visible, "开启整理后未切换主操作");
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
            CheckProductUpdate(owner, general, directory.FullName);
            bool HasLabel(DependencyObject tree, string label) => Find<TextBlock>(tree).Any(item => item.Text == label);
            Check(HasLabel(general, "登录 Windows 时启动 QBox") && !HasLabel(settings, "登录 Windows 时启动 QBox"),
                "登录启动应在通用设置");
            Check(HasLabel(settings, "整理快捷键") && HasLabel(settings, "当前：已禁用"), "整理快捷键默认应禁用");
            Check(Find<Button>(settings).Any(button => Equals(button.Content, "录入自定义…")), "整理快捷键缺少自定义录入");
            var hideOnRestore = Find<CheckBox>(settings).Single(toggle =>
                AutomationProperties.GetName(toggle) == "恢复桌面时隐藏桌面助手");
            Check(hideOnRestore.IsChecked == false, "恢复桌面默认应保留助手");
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
            var toggleArrangement = type.GetMethod("ToggleArrangement", members)!;
            toggleArrangement.Invoke(organizer, null);
            Check(!Current().Enabled && !Current().HideAssistantOnRestore && Current().AssistantVisible &&
                !closed && ReferenceEquals(widgetWindows["assistant"], assistant) && HasLabel(assistant, "一键整理"),
                "默认恢复桌面应保留助手和一键整理入口");
            stateField.SetValue(organizer, Current().WithArrangementEnabled(true));
            hideOnRestore.IsChecked = true;
            hideOnRestore.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var transferring = type.GetField("_transferring", members)!;
            transferring.SetValue(organizer, true);
            toggleArrangement.Invoke(organizer, null);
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
            type.GetMethod("LoadMissingImages", members)!.Invoke(organizer, [true, false]);
            Check(ReferenceEquals(images[target], oldImage) && !images.ContainsKey(removed), "刷新时应保留现有图标并移除失效项");
            var setImage = type.GetMethod("SetImage", members)!;
            setImage.Invoke(organizer, [target, null]);
            Check(ReferenceEquals(images[target], oldImage), "单个图标读取失败时应继续显示旧图标");
            var replacementImage = new DrawingImage();
            setImage.Invoke(organizer, [target, replacementImage]);
            Check(ReferenceEquals(images[target], replacementImage), "新图标到达后应替换旧位图");
            type.GetMethod("ResetImages", members)!.Invoke(organizer, null);

            var canvasType = type.Assembly.GetType("QBox.Desktop.Organization.DesktopCanvasWindow", true)!;
            var desktop = (Window)Activator.CreateInstance(canvasType, members, null, [screen, DesktopCommandsProbe.Commands(), null, null, null, null, null], null)!;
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
            organizerField.SetValue(owner, previousOrganizer);
            foreach (var file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    private static IEnumerable<T> Find<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T match) yield return match;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach (var matchChild in Find<T>(child)) yield return matchChild;
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }

    internal static void RunUpdateMenu(MainWindow owner, string directory)
    {
        // 只构造产品更新入口，不初始化真实桌面整理器或访问正式应用数据。
        var general = new StackPanel();
        typeof(MainWindow).GetMethod("AddProductUpdateRow", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(owner, [general]);
        CheckProductUpdate(owner, general, directory);
    }

    private static void CheckProductUpdate(MainWindow owner, Panel general, string directory)
    {
        var windowType = typeof(MainWindow);
        var desktop = windowType.Assembly;
        var updates = desktop.GetType("QBox.Desktop.ProductUpdates", true)!;
        const BindingFlags methods = BindingFlags.Static | BindingFlags.NonPublic;
        var reader = updates.GetMethod("ReadPublishedUpdate", methods)!;
        var saver = updates.GetMethod("SaveVerifiedInstallerAsync", methods)!;
        var bytes = "qbox updater probe"u8.ToArray();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var installed = desktop.GetName().Version!;
        var version = new Version(installed.Major, installed.Minor, installed.Build + 1);
        var fixture = $$"""{"tag_name":"v{{version}}","assets":[{"name":"QBox-Setup-{{version}}-x64.exe","browser_download_url":"https://github.com/lqiaoqing/QBox/releases/download/v{{version}}/QBox-Setup-{{version}}-x64.exe","size":{{bytes.Length}},"digest":"sha256:{{hash}}"}]}""";
        object? Parse(string json)
        {
            using var release = System.Text.Json.JsonDocument.Parse(json);
            return reader.Invoke(null, [release.RootElement]);
        }
        var update = Parse(fixture) ?? throw new InvalidDataException("有效正式安装包未被识别");
        if (Parse(fixture.Replace("github.com/lqiaoqing", "github.com/other", StringComparison.Ordinal)) != null ||
            Parse(fixture.Replace("sha256:", "sha1:", StringComparison.Ordinal)) != null ||
            Parse(fixture.Replace($"v{version}", $"v{version}-beta", StringComparison.Ordinal)) != null ||
            Parse("""{"tag_name":"v1.2.22","assets":[{"name":"source.zip"}]}""") != null)
            throw new InvalidDataException("无有效校验或不属于正式发布的安装包被识别为更新");

        // 模拟后台拿到正式发行版，核对更新入口能在原页面切换，并忽略已安装版本。
        var apply = windowType.GetMethod("ApplyBackgroundProductUpdate", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var action = Find<Button>(general).Single(button => Equals(button.Content, "检查更新"));
        var menuButton = (Button)owner.FindName("MenuButton");
        var dot = (FrameworkElement)owner.FindName("MenuUpdateDot");
        var menu = (ContextMenu)windowType.GetMethod("BuildGlobalMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(owner, null)!;
        var check = (MenuItem)menu.Items[0];
        var card = (MenuItem)menu.Items[1];
        var notesButton = Find<Button>((Border)card.Header).Single(button => Equals(button.Content, "更新说明"));
        var downloadButton = Find<Button>((Border)card.Header).Single(button => Equals(button.Content, "下载并安装"));
        Check(Equals(check.Header, "检查更新") && check.StaysOpenOnClick && card.StaysOpenOnClick,
            "全局菜单缺少可原位反馈的检查更新入口");
        // 标记该模拟版本已提示过，避免后台更新检查在探针中弹出更新说明窗口。
        var settingsField = windowType.GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var originalSettings = settingsField.GetValue(owner)!;
        var settingsType = originalSettings.GetType();
        var clone = settingsType.GetMethod("<Clone>$", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        var prompted = clone.Invoke(originalSettings, null)!;
        settingsType.GetProperty("LastPromptedUpdateVersion")!.SetValue(prompted, version.ToString());
        settingsField.SetValue(owner, prompted);
        var current = Parse(fixture.Replace(version.ToString(), installed.ToString(3), StringComparison.Ordinal))!;
        apply.Invoke(owner, [current]);
        Check(Equals(action.Content, "检查更新") && dot.Visibility == Visibility.Collapsed && card.Visibility == Visibility.Collapsed,
            "已安装版本被识别为新版");
        apply.Invoke(owner, [update]);
        Check(Equals(action.Content, "下载并安装") && Find<TextBlock>(general).Any(item => item.Text.Contains($"发现新版 {version}")),
            "后台发现新版时没有刷新产品更新入口");
        Check(dot.Visibility == Visibility.Visible && ((string)menuButton.ToolTip).Contains(version.ToString()) && downloadButton.IsEnabled,
            "后台发现新版时没有显示菜单圆点和下载入口");
        // 点击卡片和左侧说明均不启动下载，左侧复用原更新弹窗。
        var updateWindow = windowType.GetField("_updateNotesWindow", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var titleProgress = (ProgressBar)owner.FindName("MenuUpdateProgress");
        Check(Grid.GetColumn(notesButton) == 0 && Grid.GetColumn(downloadButton) == 1 &&
            notesButton.Visibility == Visibility.Visible && downloadButton.Visibility == Visibility.Visible,
            "有更新时应左侧显示说明、右侧显示下载");
        card.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(updateWindow.GetValue(owner) == null && titleProgress.Visibility == Visibility.Collapsed, "点击卡片背景启动了更新");
        notesButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(updateWindow.GetValue(owner) is UpdateNotesWindow { IsVisible: true } notes &&
            notes.UpdateVersion == version && titleProgress.Visibility == Visibility.Collapsed,
            "菜单更新说明没有打开对应弹窗，或误触发下载");
        ((UpdateNotesWindow)updateWindow.GetValue(owner)!).Close();
        // 已发现新版时点击「检查更新」仍应重新检查，不能误触发安装包下载。
        var pendingCheck = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(update.GetType()).Invoke(null, [current]);
        windowType.GetField("_productUpdateCheck", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(owner, pendingCheck);
        check.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(dot.Visibility == Visibility.Collapsed && notesButton.Visibility == Visibility.Collapsed && !downloadButton.IsEnabled && card.Visibility == Visibility.Visible &&
            AutomationProperties.GetName(card) == "当前已是最新版。" && Equals(action.Content, "检查更新"),
            "菜单检查没有按已安装版本刷新更新状态");
        // 关闭菜单只清除本次检查提示，设置页仍可显示检查结果。
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.ClosedEvent));
        Check(card.Visibility == Visibility.Collapsed && Find<TextBlock>(general).Any(item => item.Text == "当前已是最新版。"),
            "关菜单后仍保留检查提示，或误清除了设置页状态");
        CheckMenuProductDownload(owner, menu, menuButton, check, card, dot, apply, update.GetType(), version, bytes, hash, action, downloadButton);
        apply.Invoke(owner, [null]);
        Check(Equals(action.Content, "检查更新") && dot.Visibility == Visibility.Collapsed && card.Visibility == Visibility.Collapsed,
            "已撤回安装包仍可下载");
        settingsField.SetValue(owner, originalSettings);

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

    private static void CheckMenuProductDownload(MainWindow owner, ContextMenu menu, Button menuButton, MenuItem check, MenuItem card,
        FrameworkElement dot, MethodInfo apply, Type updateType, Version version, byte[] bytes, string hash, Button settingsAction, Button downloadButton)
    {
        // 只在回环连接提供分段的损坏数据，验证实际点击和下载进度，同时确保探针不会运行安装器。
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var url = new Uri($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/probe.exe");
        var localUpdate = Activator.CreateInstance(updateType, [version, url, (long)bytes.Length, hash]);
        apply.Invoke(owner, [localUpdate]);
        var titleProgress = (ProgressBar)owner.FindName("MenuUpdateProgress");
        var menuProgress = Find<ProgressBar>((Border)card.Header).Single();
        var page = typeof(MainWindow).GetField("_page", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var originalPage = page.GetValue(owner);
        downloadButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(menuButton.IsEnabled && !check.IsEnabled && !downloadButton.IsEnabled && !settingsAction.IsEnabled &&
            titleProgress.Visibility == Visibility.Visible && titleProgress.Value == 0 && Equals(page.GetValue(owner), originalPage),
            "菜单下载应留在原页面、显示进度并阻止重复操作");

        var incoming = server.AcceptTcpClientAsync();
        Program.Wait(() => incoming.IsCompleted);
        using var client = incoming.GetAwaiter().GetResult();
        using var stream = client.GetStream();
        stream.ReadTimeout = 5000;
        using var request = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Check(request.ReadLine() is { } firstLine && firstLine.StartsWith("GET /probe.exe ", StringComparison.Ordinal),
            "菜单下载没有直接请求安装包");
        while (request.ReadLine() is { Length: > 0 }) { }
        var response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
        stream.Write(response);
        var half = bytes.Length / 2;
        stream.Write(bytes, 0, half);
        var expected = 100 * half / bytes.Length;
        Program.Wait(() => titleProgress.Value == expected && menuProgress.Value == expected);
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.ClosedEvent));
        Check(card.Visibility == Visibility.Visible && menuProgress.Visibility == Visibility.Visible &&
            AutomationProperties.GetName(card).EndsWith($"{expected}%"),
            "菜单内外的进度未同步");
        var damaged = bytes[half..];
        damaged[^1] ^= 1;
        stream.Write(damaged);
        Program.Wait(() => downloadButton.IsEnabled);
        Check(dot.Visibility == Visibility.Visible && titleProgress.Visibility == Visibility.Collapsed &&
            Equals(downloadButton.Content, "重试") && check.IsEnabled && settingsAction.IsEnabled,
            "校验失败后应恢复圆点和重试入口");
    }
}
