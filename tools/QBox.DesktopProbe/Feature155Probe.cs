using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QBox.Core.Input;
using QBox.Core.Organization;
using QBox.Core.Updates;
using QBox.Desktop;

internal static class Feature155Probe
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    internal static int Run(string outputDirectory)
    {
        var app = new ProbeApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var desktopAssembly = typeof(MainWindow).Assembly.GetName().Name;
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/{desktopAssembly};component/WarmTheme.xaml")
        });
        var icon = new DrawingImage(new GeometryDrawing(Brushes.Blue, null, new RectangleGeometry(new Rect(0, 0, 32, 32))));
        icon.Freeze();
        foreach (var key in new[] { "AppIcon", "FolderIcon", "FileIcon" }) app.Resources[key] = icon;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        Directory.CreateDirectory(outputDirectory);
        try
        {
            RenderAssistant(outputDirectory);
            RenderRadialSettings(outputDirectory);
            RenderUpdateNotes(outputDirectory);
            CheckUpdatePromptIntegration();
            Console.WriteLine("Feature 1.3.55 probe passed");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            app.Shutdown(0);
        }
    }

    private static void RenderAssistant(string outputDirectory)
    {
        var assembly = typeof(MainWindow).Assembly;
        var assistantType = assembly.GetType("QBox.Desktop.Organization.Widgets.DesktopAssistantWindow", true)!;
        var weatherType = assembly.GetType("QBox.Desktop.Organization.Widgets.WeatherService", true)!;
        var root = Directory.CreateTempSubdirectory("qbox-feature155-assistant-");
        try
        {
            var placement = new DesktopWidgetPlacement(null, 0, 0,
                DesktopAssistantLayoutDefaults.DefaultWidth, DesktopAssistantLayoutDefaults.DefaultHeight);
            var clicked = "";
            var commands = new (string Label, Action Invoke)[]
            {
                ("新建便签", () => clicked = "便签"), ("新建待办", () => clicked = "待办"), ("速记", () => clicked = "速记"),
                ("截图", () => clicked = "截图"), ("剪贴板", () => clicked = "剪贴板"), ("翻译", () => clicked = "翻译"),
                ("桌面整理", () => clicked = "整理"), ("计算器", () => clicked = "计算器"), ("锁屏", () => clicked = "锁屏")
            };
            var assistant = (Window)Activator.CreateInstance(assistantType, Members, null,
                [placement, Activator.CreateInstance(weatherType, [root.FullName]), (Action<DesktopWidgetPlacement>)(_ => { }),
                    (Func<IReadOnlyList<FenceBounds>>)(() => []), (Action)(() => { }), (Action)(() => { }),
                    (Action<string>)(_ => { }), commands, null, (Action<DesktopAssistantAppearance>)(_ => { })], null)!;
            var config = DesktopWidgetsConfig.Empty with
            {
                ShowAssistant = true, ShowClockWeather = true, WeatherEnabled = false, AssistantPlacement = placement
            };
            assistantType.GetMethod("Present", Members)!.Invoke(assistant, [config, false]);
            // Present 首次默认外观不会触发 SetTint，直接调用基类 PresentTint 准备离屏渲染的背景与文字颜色。
            assistantType.BaseType!.GetMethod("PresentTint", Members)!.Invoke(assistant, null);
            var content = (FrameworkElement)assistant.Content;
            content.Width = DesktopAssistantLayoutDefaults.DefaultWidth;
            content.Height = DesktopAssistantLayoutDefaults.DefaultHeight;
            content.Measure(new Size(content.Width, content.Height));
            content.Arrange(new Rect(0, 0, content.Width, content.Height));
            content.UpdateLayout();

            var labels = Find<TextBlock>(content).Select(block => block.Text).ToHashSet();
            foreach (var label in new[] { "便签", "待办", "速记", "截图", "剪贴板", "翻译", "一键整理", "计算器", "一键锁屏" })
                Check(labels.Contains(label), "桌面助手缺少入口：" + label);
            var grid = Find<UniformGrid>(content).Single();
            Check(grid.Columns == 3 && grid.Children.Count == 9, "桌面助手应为 3×3 九宫格");
            var sizes = grid.Children.OfType<Button>().Select(button => (button.ActualWidth, button.ActualHeight)).ToArray();
            Check(sizes.Length == 9 && sizes.All(size => size.ActualWidth > 0 && size.ActualHeight > 0), "桌面助手入口未完成布局");
            Check(sizes.All(size => Math.Abs(size.ActualWidth - sizes[0].ActualWidth) < 0.5 &&
                Math.Abs(size.ActualHeight - sizes[0].ActualHeight) < 0.5), "桌面助手九个入口未保持等宽等高");

            var noteButton = grid.Children.OfType<Button>().Single(button => AutomationProperties.GetName(button) == "速记");
            var noteIcon = Find<System.Windows.Shapes.Path>(noteButton).Single();
            var stickyButton = grid.Children.OfType<Button>().Single(button => AutomationProperties.GetName(button) == "新建便签");
            var stickyIcon = Find<System.Windows.Shapes.Path>(stickyButton).Single();
            Check(noteIcon.Data.ToString() != stickyIcon.Data.ToString(), "速记图标与便签图标未区分");
            Check(noteIcon.Width == 17 && noteIcon.Height == 17 && Math.Abs(noteIcon.StrokeThickness - 1.35) < 0.001,
                "速记图标尺寸或描边不符合 17 DIP / 1.35 DIP 规范");
            Check(Find<TextBlock>(noteButton).Single().FontSize == 11.5, "速记文字字号不符合 11.5 DIP 规范");
            noteButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(clicked == "速记", "点击速记入口未调用快捷速记命令");
            var scroller = Find<ScrollViewer>(content).First(view => view.Content is StackPanel);
            Check(scroller.ScrollableHeight <= 0.5, $"默认尺寸下出现多余滚动：{scroller.ScrollableHeight:0.0}");
            // 合成到中性浅色桌面背景，便于交付截图清晰展示磨砂玻璃与九宫格布局。
            assistant.Content = null;
            var backdrop = new Grid
            {
                Width = DesktopAssistantLayoutDefaults.DefaultWidth,
                Height = DesktopAssistantLayoutDefaults.DefaultHeight,
                Background = new SolidColorBrush(Color.FromRgb(0xEA, 0xE7, 0xE2))
            };
            backdrop.Children.Add(content);
            backdrop.Measure(new Size(backdrop.Width, backdrop.Height));
            backdrop.Arrange(new Rect(0, 0, backdrop.Width, backdrop.Height));
            backdrop.UpdateLayout();
            RenderToPng(backdrop, (int)Math.Round(backdrop.Width), (int)Math.Round(backdrop.Height),
                Path.Combine(outputDirectory, "screenshot-desktop-assistant-3x3.png"));
            try { assistant.Close(); }
            catch { /* 未显示的离屏窗口关闭异常忽略 */ }
        }
        finally
        {
            root.Delete();
        }
    }

    private static void RenderRadialSettings(string outputDirectory)
    {
        var root = Path.Combine(Path.GetTempPath(), "qbox-feature155-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = Activator.CreateInstance(typeof(MainWindow).Assembly.GetType("QBox.Desktop.DesktopStore", true)!,
                Members, null, [root], null)!;
            var settings = new DesktopSettings(RadialMenuControlKey: RadialMenuItems.ControlCtrlOrRightMouse, AutoUpdate: false);
            var window = (MainWindow)Activator.CreateInstance(typeof(MainWindow), Members, null,
                [new DesktopOptions(root, root, true, null), store, settings], null)!;
            var panel = new StackPanel { Width = 560 };
            typeof(MainWindow).GetMethod("AddRadialMenuSettings", Members)!.Invoke(window, [panel]);
            panel.Measure(new Size(560, double.PositiveInfinity));
            panel.Arrange(new Rect(0, 0, 560, panel.DesiredSize.Height));
            panel.UpdateLayout();
            var combo = Find<ComboBox>(panel).First(combo =>
                combo.Items.OfType<KeyValuePair<string, string>>().Any());
            Check(Equals(combo.SelectedValue, RadialMenuItems.ControlCtrlOrRightMouse), "快捷轮盘设置未选中 Ctrl 或右键");
            var texts = Find<TextBlock>(panel).Select(block => block.Text).ToArray();
            Check(texts.Any(text => text.Contains("单独长按 Ctrl 或鼠标右键均可打开快捷轮盘。组合操作不会触发轮盘。",
                StringComparison.Ordinal)), "双触发模式说明文字缺失");
            // 切换触发方式后说明文字应同步更新，再切回双触发模式用于截图。
            combo.SelectedValue = RadialMenuItems.ControlBoth;
            panel.UpdateLayout();
            texts = Find<TextBlock>(panel).Select(block => block.Text).ToArray();
            Check(texts.Any(text => text.Contains("Ctrl 两侧同时按下不触发", StringComparison.Ordinal)), "切换触发方式后说明未更新");
            combo.SelectedValue = RadialMenuItems.ControlCtrlOrRightMouse;
            panel.UpdateLayout();
            RenderToPng(panel, 560, (int)Math.Ceiling(panel.DesiredSize.Height),
                Path.Combine(outputDirectory, "screenshot-radial-dual-trigger-settings.png"));
            // 关闭前标记退出，避免主窗口 OnClosing 取消隐藏。
            typeof(MainWindow).GetField("_quitting", Members)!.SetValue(window, true);
            window.Close();
        }
        finally
        {
            try { Directory.Delete(root, true); }
            catch (IOException) { }
        }
    }

    private static void RenderUpdateNotes(string outputDirectory)
    {
        var (title, highlights) = LoadReleaseHighlights();
        var update = new ProductUpdateInfo(new Version(2, 0, 0),
            new Uri("https://github.com/lqiaoqing/QBox/releases/download/v2.0.0/QBox-Setup-2.0.0-x64.exe"),
            3627570, new string('a', 64), title, "2026-12-19",
            highlights, new Uri("https://github.com/lqiaoqing/QBox/releases/tag/v2.0.0"));
        var applyTheme = typeof(QBoxTheme).GetMethod("Apply", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var theme in new[] { "light", "dark" })
        {
            applyTheme.Invoke(QBoxTheme.Current, [theme]);
            var openedRelease = 0;
            var updateClicks = 0;
            var window = new UpdateNotesWindow(update, new Version(1, 3, 55),
                () => new UpdateDialogState(ProductUpdatePhase.Available, 0, ""),
                () => updateClicks++,
                _ => openedRelease++,
                () => { });
            var content = (FrameworkElement)window.Content;
            LayoutPopup(content);
            var texts = Find<TextBlock>(content).Select(block => block.Text).ToArray();
            Check(texts.Contains("发现新版本") && texts.Contains("当前版本 1.3.55 → 2.0.0"), "更新弹窗标题或版本行缺失");
            Check(texts.Any(text => text == title), "更新弹窗缺少清单标题");
            foreach (var highlight in highlights.Take(6))
            {
                Check(texts.Contains(highlight.Title), "更新弹窗缺少摘要标题：" + highlight.Title);
                Check(texts.Contains(highlight.Description), "更新弹窗缺少摘要正文：" + highlight.Title);
            }
            Check(texts.Contains("安装包 3.5 MB"), "更新弹窗缺少安装包大小");
            Check(Find<Button>(content).Any(button => Equals(button.Content, "稍后")) &&
                Find<Button>(content).Any(button => Equals(button.Content, "立即更新")), "更新弹窗缺少操作按钮");
            var releaseLink = Find<Button>(content).Single(button => AutomationProperties.GetName(button) == "查看完整更新说明");
            releaseLink.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(openedRelease == 1, "更新弹窗完整说明链接未触发打开");
            var primary = Find<Button>(content).Single(button => Equals(button.Content, "立即更新"));
            primary.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(updateClicks == 1, "更新弹窗立即更新按钮未触发下载");
            RenderToPng(content, 460, (int)Math.Round(content.ActualHeight),
                Path.Combine(outputDirectory, $"screenshot-update-notes-{theme}.png"));

            // 下载、失败重试与安装状态共享同一弹窗，按钮与进度随状态切换。
            window.Refresh(new UpdateDialogState(ProductUpdatePhase.Downloading, 45, ""));
            LayoutPopup(content);
            var progress = Find<ProgressBar>(content).Single();
            Check(progress.Visibility == Visibility.Visible && Math.Abs(progress.Value - 45) < 0.01, "下载进度未显示");
            var downloading = Find<Button>(content).Single(button => Equals(button.Content, "正在下载…"));
            Check(!downloading.IsEnabled, "下载期间主按钮应禁用");
            window.Refresh(new UpdateDialogState(ProductUpdatePhase.Retry, 0, "无法下载、校验或启动更新安装包，点击重试。"));
            LayoutPopup(content);
            var retry = Find<Button>(content).Single(button => Equals(button.Content, "重试"));
            Check(retry.IsEnabled, "失败后重试按钮应可用");
            window.Refresh(new UpdateDialogState(ProductUpdatePhase.Installing, 100, "正在退出 QBox 以安装更新…"));
            LayoutPopup(content);
            Check(Find<Button>(content).All(button => !Equals(button.Content, "稍后") || !button.IsEnabled), "安装期间应禁用操作");
        }

        // 超长摘要：高度限制在 580 DIP 内，正文独立滚动，底部按钮仍保留布局空间。
        var longHighlights = Enumerable.Range(0, 6)
            .Select(index => new ProductUpdateHighlight($"更新摘要 {index}", new string('文', 160))).ToArray();
        var longUpdate = update with { Highlights = longHighlights };
        var longWindow = new UpdateNotesWindow(longUpdate, new Version(1, 3, 55),
            () => new UpdateDialogState(ProductUpdatePhase.Available, 0, ""), () => { }, _ => { }, () => { });
        var longContent = (FrameworkElement)longWindow.Content;
        LayoutPopup(longContent);
        Check(longContent.ActualHeight <= 580.5, $"更新弹窗高度超出 580 DIP：{longContent.ActualHeight:0.0}");
        var longScroller = Find<ScrollViewer>(longContent).Single();
        Check(longScroller.ScrollableHeight > 0, "超长更新说明正文未启用独立滚动");
        Check(Find<Button>(longContent).Where(button => Equals(button.Content, "稍后") || Equals(button.Content, "立即更新"))
            .All(button => button.ActualHeight > 0), "超长说明下底部按钮未保留");

        // 无摘要时显示通用提示与完整 Release 链接。
        var genericWindow = new UpdateNotesWindow(update with { Highlights = [] }, new Version(1, 3, 55),
            () => new UpdateDialogState(ProductUpdatePhase.Available, 0, ""), () => { }, _ => { }, () => { });
        var genericContent = (FrameworkElement)genericWindow.Content;
        LayoutPopup(genericContent);
        Check(Find<TextBlock>(genericContent).Any(block => block.Text.Contains("建议更新", StringComparison.Ordinal)),
            "无摘要时未显示通用更新提示");
        Check(Find<Button>(genericContent).Any(button => AutomationProperties.GetName(button) == "查看完整更新说明"),
            "无摘要时缺少完整 Release 链接");
        applyTheme.Invoke(QBoxTheme.Current, ["light"]);
    }

    private static void CheckUpdatePromptIntegration()
    {
        var root = Path.Combine(Path.GetTempPath(), "qbox-feature155-prompt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = Activator.CreateInstance(typeof(MainWindow).Assembly.GetType("QBox.Desktop.DesktopStore", true)!,
                Members, null, [root], null)!;
            var settings = new DesktopSettings(AutoUpdate: false);
            var window = (MainWindow)Activator.CreateInstance(typeof(MainWindow), Members, null,
                [new DesktopOptions(root, root, true, null), store, settings], null)!;
            var apply = typeof(MainWindow).GetMethod("ApplyBackgroundProductUpdate", Members)!;
            var tryShow = typeof(MainWindow).GetMethod("TryShowPendingUpdatePrompt", Members)!;
            var showNotes = typeof(MainWindow).GetMethod("ShowUpdateNotes", Members)!;
            var notesField = typeof(MainWindow).GetField("_updateNotesWindow", Members)!;
            var pendingField = typeof(MainWindow).GetField("_pendingUpdatePrompt", Members)!;
            var settingsField = typeof(MainWindow).GetField("_settings", Members)!;
            var captureField = typeof(MainWindow).GetField("_hotkeyCaptureHandler", Members)!;
            var update = new ProductUpdateInfo(new Version(2, 0, 0),
                new Uri("https://github.com/lqiaoqing/QBox/releases/download/v2.0.0/QBox-Setup-2.0.0-x64.exe"),
                3627570, new string('a', 64), "QBox 2.0 正式发布", null,
                [new ProductUpdateHighlight("全新快捷轮盘", "长按 Ctrl，快速访问常用功能。")],
                new Uri("https://github.com/lqiaoqing/QBox/releases/tag/v2.0.0"));

            // 首次后台发现更高正式版本：自动弹窗并在实际显示后持久化提示版本。
            apply.Invoke(window, [update]);
            var notes = (UpdateNotesWindow?)notesField.GetValue(window);
            Check(notes is { IsVisible: true } && notes.UpdateVersion == new Version(2, 0, 0),
                "首次发现新版本未自动显示更新说明");
            Check(ReadPromptedVersion(root) == "2.0.0", "弹窗显示后未记录 LastPromptedUpdateVersion");
            notes!.Close();
            Check(notesField.GetValue(window) == null, "关闭弹窗后未释放单例引用");

            // 同一版本再次后台检查不重复自动弹窗。
            apply.Invoke(window, [update]);
            Check(notesField.GetValue(window) == null, "同一版本重复检查再次自动弹窗");

            // 手动检查允许重新打开更新说明。
            showNotes.Invoke(window, [update, true]);
            notes = (UpdateNotesWindow?)notesField.GetValue(window);
            Check(notes is { IsVisible: true }, "手动检查未能重新打开更新说明");
            notes!.Close();

            // 检测到更高版本时再次自动弹窗并更新记录。
            var newer = update with
            {
                Version = new Version(2, 0, 1),
                ReleasePageUri = new Uri("https://github.com/lqiaoqing/QBox/releases/tag/v2.0.1")
            };
            apply.Invoke(window, [newer]);
            notes = (UpdateNotesWindow?)notesField.GetValue(window);
            Check(notes is { IsVisible: true } && notes.UpdateVersion == new Version(2, 0, 1),
                "检测到更高版本未再次自动弹窗");
            Check(ReadPromptedVersion(root) == "2.0.1", "更高版本弹窗后未更新 LastPromptedUpdateVersion");
            notes!.Close();

            // 忙碌状态（快捷键录入）期间延迟，结束后展示。
            ResetPromptedVersion(window, settingsField);
            captureField.SetValue(window, new Action<System.Windows.Input.KeyEventArgs>(_ => { }));
            var deferred = update with
            {
                Version = new Version(2, 0, 2),
                ReleasePageUri = new Uri("https://github.com/lqiaoqing/QBox/releases/tag/v2.0.2")
            };
            apply.Invoke(window, [deferred]);
            Check(notesField.GetValue(window) == null && pendingField.GetValue(window) != null,
                "忙碌状态未延迟更新弹窗");
            captureField.SetValue(window, null);
            tryShow.Invoke(window, null);
            notes = (UpdateNotesWindow?)notesField.GetValue(window);
            Check(notes is { IsVisible: true } && notes.UpdateVersion == new Version(2, 0, 2),
                "忙碌结束后未展示延迟的更新弹窗");
            notes!.Close();

            // 退出时取消尚未展示的提醒。
            ResetPromptedVersion(window, settingsField);
            captureField.SetValue(window, new Action<System.Windows.Input.KeyEventArgs>(_ => { }));
            apply.Invoke(window, [deferred with { Version = new Version(2, 0, 3) }]);
            Check(pendingField.GetValue(window) != null && notesField.GetValue(window) == null,
                "退出前应保留待展示提醒");
            typeof(MainWindow).GetField("_quitting", Members)!.SetValue(window, true);
            typeof(MainWindow).GetMethod("ShutdownUpdatePrompt", Members)!.Invoke(window, null);
            Check(pendingField.GetValue(window) == null && notesField.GetValue(window) == null,
                "退出时未取消尚未展示的提醒");
            window.Close();
            Console.WriteLine("Update prompt integration passed");
        }
        finally
        {
            try { Directory.Delete(root, true); }
            catch (IOException) { }
        }
    }

    private static void ResetPromptedVersion(MainWindow window, FieldInfo settingsField)
    {
        var current = settingsField.GetValue(window)!;
        var clone = current.GetType().GetMethod("<Clone>$", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(current, null)!;
        current.GetType().GetProperty("LastPromptedUpdateVersion")!.SetValue(clone, null);
        settingsField.SetValue(window, clone);
    }

    private static string? ReadPromptedVersion(string stateDirectory)
    {
        var path = Path.Combine(stateDirectory, "settings.json");
        if (!File.Exists(path)) return null;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.TryGetProperty("lastPromptedUpdateVersion", out var value) &&
               value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static (string? Title, ProductUpdateHighlight[] Highlights) LoadReleaseHighlights()
    {
        var path = Path.Combine(Environment.CurrentDirectory, "docs", "releases", "2.0.0", "highlights.json");
        if (File.Exists(path))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var title = root.TryGetProperty("title", out var titleValue) ? titleValue.GetString() : null;
            var items = root.TryGetProperty("highlights", out var array)
                ? array.EnumerateArray().Select(item => new ProductUpdateHighlight(
                    item.GetProperty("title").GetString()!, item.GetProperty("description").GetString()!)).ToArray()
                : [];
            if (items.Length > 0) return (title, items);
        }
        return ("QBox 2.0 正式发布", [
            new("全新快捷轮盘", "长按 Ctrl，快速访问八个常用功能。"),
            new("卡片流速记", "随手记录灵感，支持 Markdown、图片、表格及标签管理。"),
            new("文件对话框极速跳转", "打开与保存文件时，快速定位目标目录。"),
            new("截图体验升级", "升级原生截图画布，优化标注、多屏和截图历史体验。"),
            new("桌面整理增强", "新增桌面助手速记入口，完善文件操作和布局管理。"),
            new("全新朱砂白主题", "更加清爽的界面，更加一致的操作体验。")
        ]);
    }

    private static void LayoutPopup(FrameworkElement content)
    {
        content.Width = 460;
        content.Measure(new Size(460, 580));
        var height = Math.Min(580, Math.Ceiling(content.DesiredSize.Height));
        content.Arrange(new Rect(0, 0, 460, height));
        content.UpdateLayout();
    }

    private static void RenderToPng(FrameworkElement element, int width, int height, string path)
    {
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap(Math.Max(1, width), Math.Max(1, height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        encoder.Save(output);
        Console.WriteLine($"Captured {Path.GetFileName(path)} ({width}x{height})");
    }

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        var seen = new HashSet<DependencyObject>();
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!seen.Add(node)) continue;
            if (node is T match) yield return match;
            if (node is Visual)
            {
                for (var index = VisualTreeHelper.GetChildrenCount(node) - 1; index >= 0; index--)
                    stack.Push(VisualTreeHelper.GetChild(node, index));
            }
            foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                stack.Push(child);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
