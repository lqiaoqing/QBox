using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using QBox.Core.Search;
using QBox.Desktop;
using QBox.Windows.Applications;
using QBox.Windows.Indexing;
using QBox.Windows.Ntfs;

internal static class Program
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    [STAThread]
    public static int Main(string[] args)
    {
        AppContext.SetSwitch("Switch.System.Windows.Controls.Text.UseAdornerForTextboxSelectionRendering", false);
        if (args is ["--notes-editor-only"]) return NotesEditorProbe.Run();
        if (args is ["--clipboard-paste-only"]) return ClipboardPasteProbe.Run();
        if (args is ["--r4-r6-only"]) return UnifiedInteractionsProbe.Run();
        if (args.Length == 3 && args[0] == "--clipboard-exit-child") return ClipboardPasteProbe.RunExitChild(args[1], args[2]);
        if (args.Length >= 1 && args[0] == "--jianguoyun-p0-probe") return QBox.DesktopProbe.JianguoyunP0Probe.RunAsync(args[1..]).GetAwaiter().GetResult();
        if (args is ["--stage1-crash-probe"]) return QBox.DesktopProbe.Stage1CrashProbe.RunParent();
        if (args.Length == 4 && args[0] == "--stage1-child") return QBox.DesktopProbe.Stage1CrashProbe.RunChild(args[1], args[2], args[3]);
        if (args.Length == 2 && args[0] == "--feature-155-only") return Feature155Probe.Run(args[1]);
        if (args is ["--capture-pipeline-only"]) { CapturePipelineProbe.Run(); return 0; }
        if (args is ["--desktop-visuals-only"]) { DesktopVisualProbe.Run(); return 0; }
        if (args is ["--desktop-visuals-125"]) { DesktopVisualProbe.Run(require125: true); return 0; }
        if (args is ["--desktop-boxes-only"]) return DesktopBoxProbe.Run();
        if (args is ["--desktop-rename-only"]) return DesktopRenameProbe.RunRenameOnly();
        if (args is ["--desktop-commands-only"]) return DesktopCommandsProbe.Run();
        if (args is ["--desktop-gestures-only"]) return DesktopRenameProbe.RunGesturesOnly();
        if (args is ["--desktop-menu-only"])
        {
            DesktopBoxProbe.CheckDesktopContextMenu();
            Console.WriteLine("Desktop context menu registration passed");
            return 0;
        }
        if (args.Length == 1 && args[0] == "--resources-only")
        {
            // 只加载真实 App.xaml 后退出，不运行 Dispatcher，排队的正式 Startup 不会执行。
            var resources = new App(); resources.InitializeComponent();
            foreach (var key in new[] { "AppIcon", "FolderIcon", "FileIcon" })
                if (!resources.Resources.Contains(key)) throw new InvalidDataException("应用资源缺失：" + key);
            Console.WriteLine("Application resources passed");
            return 0;
        }
        if (args is ["--probe-wait"]) { Thread.Sleep(1800); return 7; }
        var updateMenuOnly = args is ["--update-menu-only"];
        if (updateMenuOnly) args = [Path.Combine("work", "update-menu-probe", Guid.NewGuid().ToString("N"))];
        var recoveryOnly = args is ["--index-recovery-only"];
        if (recoveryOnly) args = [Path.Combine("work", "watch-probe", Guid.NewGuid().ToString("N"))];
        var organizationOnly = args is ["--desktop-organization-only"];
        var previewOnly = args is ["--search-preview-only"];
        if (previewOnly) args = ["work/search-preview/state"];
        var searchHotkeyOnly = args is ["--search-hotkey-only"];
        if (organizationOnly) args = ["work/desktop-ui-125/state"];
        if (searchHotkeyOnly) args = ["work/desktop-search-hotkey/state"];
        var defaults = DesktopOptions.Parse([]);
#if QBOX_GLOBAL_NAME_SHARING
        if (!defaults.StateDirectory.EndsWith("QBox.GlobalTrial", StringComparison.OrdinalIgnoreCase) ||
            new DesktopSettings().AutoUpdate || new DesktopSettings().Hotkey != "Ctrl+Alt+Space" ||
            typeof(MainWindow).Assembly.GetName().Name != "QBox.GlobalTrial")
            throw new InvalidDataException("全局试用的进程或默认状态未隔离");
#else
        if (!defaults.StateDirectory.EndsWith("QBox", StringComparison.OrdinalIgnoreCase) ||
            !new DesktopSettings().AutoUpdate || new DesktopSettings().Hotkey != "DoubleCtrl")
            throw new InvalidDataException("标准版默认设置发生变化");
#endif
        var app = new ProbeApp();
        // 只加载窗口依赖的主题资源，不进入正式 App 的启动流程。
        var desktopAssembly = typeof(MainWindow).Assembly.GetName().Name;
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/{desktopAssembly};component/WarmTheme.xaml")
        });
        var icon = new System.Windows.Media.DrawingImage(new System.Windows.Media.GeometryDrawing(
            System.Windows.Media.Brushes.Blue, null, new System.Windows.Media.RectangleGeometry(new Rect(0, 0, 32, 32))));
        icon.Freeze();
        foreach (var key in new[] { "AppIcon", "FolderIcon", "FileIcon" }) app.Resources[key] = icon;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        if (args is ["--note-image-only", var imageOutput])
        {
            NoteImageProbe.Run(imageOutput);
            return 0;
        }
        if (args is ["--notes-sync-only"])
        {
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            app.Dispatcher.InvokeAsync(async () =>
            {
                try { await NotesSyncProbe.Run(); app.Shutdown(0); }
                catch (Exception error) { Console.Error.WriteLine(error); app.Shutdown(1); }
            });
            return app.Run();
        }
        if (args.Length > 1) throw new ArgumentException("用法：QBox.DesktopProbe [独立状态目录]");
        var root = Path.GetFullPath(args.Length == 1 ? args[0] : "work/desktop-lifecycle/state");
        Directory.CreateDirectory(root);
        var store = Activator.CreateInstance(typeof(MainWindow).Assembly.GetType("QBox.Desktop.DesktopStore")!,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [root], null)!;
        var window = (MainWindow)Activator.CreateInstance(typeof(MainWindow), Private, null,
            [new DesktopOptions(root, root, true, null), store, new DesktopSettings(AutoUpdate: recoveryOnly)], null)!;
        if (updateMenuOnly)
        {
            DesktopProjectProbe.RunUpdateMenu(window, root);
            Console.WriteLine("Update menu probe passed");
            return 0;
        }

        if (recoveryOnly)
        {
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            app.Dispatcher.InvokeAsync(async () =>
            {
                try { await IndexRecoveryProbe.Run(window, root); app.Shutdown(0); }
                catch (Exception error) { Console.Error.WriteLine(error); app.Shutdown(1); }
            });
            return app.Run();
        }
        if (previewOnly)
        {
            // 使用同名文件验证快速切换、截断和关闭后的资源释放，不打开目标文件。
            Set("_loaded", true);
            window.ShowActivated = false;
            window.Left = window.Top = -20000;
            window.Show();
            var previewSwitch = (CheckBox)window.FindName("FilePreviewSwitch");
            Check(previewSwitch.IsVisible && previewSwitch.IsChecked == false, "quick preview switch");
            // 从快捷窗口预先开启，尚无选中项时开关应保持开启。
            typeof(CheckBox).GetMethod("OnClick", Private)!.Invoke(previewSwitch, null);
            Check(previewSwitch.IsChecked == true, "preview switch without selection");
            var chrome = (SearchChromeState)Get("_chrome");
            Check(chrome.Kind == SearchChromeKind.Compact, "preview expanded the quick search bar");
            chrome.OnQueryText("test");
            typeof(MainWindow).GetMethod("ApplyChrome", Private)!.Invoke(window, null);
            var list = (ListBox)window.FindName("Results");
            var panel = (Border)window.FindName("FilePreview");
            var excerpt = (TextBlock)window.FindName("PreviewExcerpt");
            var candidates = new[] { "a", "b" }.Select(id =>
            {
                var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, id)).FullName, "test.txt");
                System.IO.File.WriteAllText(path, new string(id[0], 5000));
                return new SearchCandidate(id, "test.txt", path, SearchItemKind.File);
            });
            var hits = new SearchEngine(new()).Search("test", candidates).Items;
            var rowType = typeof(MainWindow).Assembly.GetType("QBox.Desktop.ResultRow")!;
            list.ItemsSource = hits.Select((hit, i) => Activator.CreateInstance(rowType, hit, i, icon, false)).ToArray();
            list.IsEnabled = true;
            list.SelectedIndex = 0;
            var toggle = typeof(MainWindow).GetMethod("ToggleFilePreview", Private)!;
            // 通过列表的鼠标事件选中另一行，避免直接赋值掩盖不可聚焦行的点击问题。
            void ClickRow(int index)
            {
                window.UpdateLayout();
                var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(index);
                item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseDownEvent });
                item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseUpEvent });
                Check(item.IsSelected && list.SelectedIndex == index, "click did not select row");
            }
            ClickRow(1);
            Wait(() => excerpt.Text.Length > 0);
            Check(chrome.Kind == SearchChromeKind.Results && panel.IsVisible && excerpt.Text == new string(hits[1].Candidate.Id[0], 2048), "quick preview");
            toggle.Invoke(window, null);
            Check(previewSwitch.IsChecked == false && !panel.IsVisible && excerpt.Text.Length == 0, "preview not released");
            toggle.Invoke(window, null);
            Check(chrome.Kind == SearchChromeKind.Results && panel.IsVisible, "toggle left quick search");
            typeof(MainWindow).GetMethod("ExpandToFull", Private)!.Invoke(window, null);
            ClickRow(0);
            Wait(() => excerpt.Text == new string(hits[0].Candidate.Id[0], 2048));
            Check(previewSwitch.IsChecked == true && panel.IsVisible, "preview switch out of sync");
            // 用全新的行对象模拟后台换表，检查中间帧而非只检查最后显示的文本。
            var scroll = (ScrollViewer)window.FindName("PreviewScroll");
            window.UpdateLayout();
            scroll.ScrollToVerticalOffset(80);
            Wait(() => scroll.VerticalOffset > 0);
            var offset = scroll.VerticalOffset;
            var hidden = false;
            panel.IsVisibleChanged += (_, _) => hidden |= !panel.IsVisible;
            void Republish()
            {
                var rows = Array.CreateInstance(rowType, hits.Count);
                for (var i = 0; i < hits.Count; i++)
                    rows.SetValue(Activator.CreateInstance(rowType, hits[i], i, icon, false), i);
                Set("_rows", rows);
                typeof(MainWindow).GetMethod("PublishSearchRows", Private)!.Invoke(window, null);
                window.UpdateLayout();
                Check(!hidden && excerpt.Text.Length == 2048 && scroll.VerticalOffset == offset, "preview reset during refresh");
            }
            Set("_selectionId", hits[0].Candidate.Id);
            Republish();
            System.IO.File.WriteAllText(hits[0].Candidate.Target, new string('z', 5100));
            Republish();
            Wait(() => excerpt.Text == new string('z', 2048));
            window.UpdateLayout();
            Check(scroll.VerticalOffset == offset && !hidden, "changed preview lost position");
            typeof(CheckBox).GetMethod("OnClick", Private)!.Invoke(previewSwitch, null);
            Check(!panel.IsVisible && previewSwitch.IsChecked == false, "switch did not close preview");
            typeof(MainWindow).GetMethod("Quit", Private)!.Invoke(window, null);
            Console.WriteLine("Search preview passed");
            return 0;
        }
        if (!organizationOnly && !searchHotkeyOnly) DesktopVisualProbe.Run();
        if (!searchHotkeyOnly) DesktopProjectProbe.Run(window);
        if (organizationOnly || searchHotkeyOnly)
        {
            // 使用屏幕外的实际工作台导航，不加载托盘及监听桌面的正式会话。
            typeof(MainWindow).GetField("_loaded", Private)!.SetValue(window, true);
            window.ShowActivated = false;
            window.Left = -20000;
            window.Top = -20000;
            window.Show();
            typeof(MainWindow).GetMethod("ExpandToFull", Private)!.Invoke(window, null);
            if (searchHotkeyOnly) CheckMinimizedSearchHotkey();
            else
            {
                CheckSearchSurface();
                CheckDesktopNavigation();
            }
            typeof(MainWindow).GetMethod("Quit", Private)!.Invoke(window, null);
            Console.WriteLine(searchHotkeyOnly ? "Minimized workbench search hotkey passed" : "Desktop organization UI passed");
            return 0;
        }

        void CheckMinimizedSearchHotkey()
        {
            // 从最小化的设置页调用真实快捷键回调，覆盖窗口恢复和页面切换。
            var type = typeof(MainWindow);
            type.GetMethod("SetPage", Private)!.Invoke(window, ["Settings"]);
            window.WindowState = WindowState.Minimized;
            Check(window.IsVisible && window.WindowState == WindowState.Minimized, "workbench did not enter the minimized state");
            type.GetMethod("ToggleSearch", Private)!.Invoke(window, null);
            Check(window.WindowState == WindowState.Normal && (string)Get("_page") == "Search" &&
                ((SearchChromeState)Get("_chrome")).Kind == SearchChromeKind.Full,
                "search hotkey did not restore the minimized workbench");
        }

        void CheckSearchSurface()
        {
            var pane = (FrameworkElement)window.FindName("ResultsPane");
            var list = (ListBox)window.FindName("Results");
            var title = (TextBlock)window.FindName("EmptyTitle");
            var detail = (TextBlock)window.FindName("EmptyDetail");
            var theme = QBoxTheme.Current;
            var apply = typeof(QBoxTheme).GetMethod("Apply", Private)!;
            var wasEnabled = list.IsEnabled;
            try
            {
                foreach (var appearance in new[] { "dark", "light" })
                {
                    apply.Invoke(theme, [appearance]);
                    foreach (var enabled in new[] { false, true })
                    {
                        // 空查询和查询中会暂时禁用列表，检查模板绘制出的像素而不是只读 Background 属性。
                        list.IsEnabled = enabled;
                        window.UpdateLayout();
                        var content = (FrameworkElement)window.Content;
                        var point = pane.TranslatePoint(new Point(24, 24), content);
                        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth),
                            (int)Math.Ceiling(content.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                        bitmap.Render(content);
                        var pixel = new byte[4];
                        bitmap.CopyPixels(new Int32Rect((int)point.X, (int)point.Y, 1, 1), pixel, 4, 0);
                        var background = System.Windows.Media.Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
                        if (background != theme["Surface"] ||
                            ((System.Windows.Media.SolidColorBrush)title.Foreground).Color != theme["Ink"] ||
                            ((System.Windows.Media.SolidColorBrush)detail.Foreground).Color != theme["Muted"])
                            throw new InvalidDataException($"搜索区主题缺失：{appearance}，列表启用={enabled}，背景={background}");
                    }
                }
            }
            finally
            {
                list.IsEnabled = wasEnabled;
                apply.Invoke(theme, ["light"]);
            }
        }

        void CheckDesktopNavigation()
        {
            typeof(MainWindow).GetMethod("SetPage", Private)!.Invoke(window, ["Desktop"]);
            Capture("desktop-organization");
            var host = (ContentControl)window.FindName("ToolHost");
            IEnumerable<T> FindInTool<T>(DependencyObject node) where T : DependencyObject
            {
                if (node is T item) yield return item;
                foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                    foreach (var descendant in FindInTool<T>(child)) yield return descendant;
            }
            // 从主页面点击齿轮，验证设置直接打开桌面整理分类。
            var gear = FindInTool<Button>(host).Single(button =>
                System.Windows.Automation.AutomationProperties.GetName(button) == "桌面整理设置");
            gear.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            if (!FindInTool<RadioButton>(host).Any(tab => Equals(tab.Content, "桌面整理") && tab.IsChecked == true))
                throw new InvalidDataException("桌面整理设置没有打开对应分类");
            Capture("desktop-organization-settings");
        }
#if QBOX_GLOBAL_NAME_SHARING
        if (!window.Title.Contains("全局共享试用", StringComparison.Ordinal)) throw new InvalidDataException("试用窗口未标识构建类型");
        var resolved = (string)store.GetType().GetMethod("ResolveIndexDirectory")!.Invoke(store,
            [new DesktopOptions(root, null, false, null), new DesktopSettings()])!;
        if (resolved != Path.Combine(root, "indexes")) throw new InvalidDataException("试用缓存未默认隔离");
#endif
        void Set(string key, object value) => typeof(MainWindow).GetField(key, Private)!.SetValue(window, value);
        object Get(string key) => typeof(MainWindow).GetField(key, Private)!.GetValue(window)!;
        Task Invoke(string name) => (Task)typeof(MainWindow).GetMethod(name, Private)!.Invoke(window, name == "ReloadAsync" ? [false] : null)!;
        long Version() => (long)Get("_inputVersion");
        int Rows() => ((Array)Get("_rows")).Length;
        bool Has(string name) => ((System.Collections.IEnumerable)Get("_rows")).Cast<object>().Any(row =>
            ((QBox.Core.Search.SearchHit)row.GetType().GetProperty("Hit")!.GetValue(row)!).Candidate.Name == name);
        void Check(bool condition, string label) { if (!condition) throw new InvalidDataException(label); }
        FileReference Id(ulong number) => new(number | (7UL << 48));
        var geometry = new NtfsGeometry(@"X:\", 9, 512, 4096, 1024, 65536, 0, 3, 1);
        IndexedFile File(ulong number, string name, bool directory = false) => new(Id(number), directory, 100, 1, [new(Id(5), name, 1, 0)]);
        var index = VolumeIndex.Create(geometry, new(7, 100), [File(5, ".", true), File(20, "qboxfreshprobe42.txt")]);
        Set("_indexes", new[] { index }); Set("_liveIndexes", new[] { new LiveIndexFile("probe", new(index), 0, 0, default) });
        Set("_applications", PackagedApplicationCatalog.Load());
        Set("_loaded", true); // 跳过托盘、全局热键及后台启动；只驱动真实窗口的前台行为。
        var query = (TextBox)window.FindName("QueryBox");
        query.Text = "qboxfreshprobe42";
        Check(Version() == 0, "hidden input started query");
        window.ShowActivated = false; window.Left = -20000; window.Top = -20000;
        var timer = Stopwatch.StartNew(); window.Show();
        Wait(() => !(bool)Get("_searching") && Has("qboxfreshprobe42.txt"));
        var firstShow = timer.Elapsed.TotalMilliseconds;
        var rows = Get("_rows"); var version = Version();
        var refresh = Invoke("RefreshCatalogsAsync"); Wait(() => refresh.IsCompleted); refresh.GetAwaiter().GetResult();
        Check(Version() == version && ReferenceEquals(rows, Get("_rows")), "unchanged catalog rebuilt rows");
        window.Hide(); Check(Rows() == 0 && Version() > version, "hide did not invalidate rows");
        Check(query.Text.Length == 0 && (string)Get("_resultQuery") == "", "hide did not clear query");
        Check(((SearchChromeState)Get("_chrome")).Kind == SearchChromeKind.Compact, "hide did not return to compact chrome");
        var hiddenVersion = Version(); Invoke("SearchAsync").GetAwaiter().GetResult();
        Check(Version() == hiddenVersion, "hidden refresh started search");
        window.Show(); Wait(() => !(bool)Get("_searching") && query.Text.Length == 0 && Rows() == 0);
        Check(((SearchChromeState)Get("_chrome")).Kind == SearchChromeKind.Compact, "reshow did not stay compact");
        window.Hide();
        hiddenVersion = Version();
        var changed = new LiveVolumeIndex(index).Apply([new(new(7, 110), [new(Id(20), File(20, "qboxupdatedprobe74.txt"))])]);
        Set("_liveIndexes", new[] { new LiveIndexFile("probe", changed, 1, 0, default) });
        query.Text = "qboxupdatedprobe74"; Check(Version() == hiddenVersion, "hidden changed input started search");
        timer.Restart(); window.Show(); Wait(() => !(bool)Get("_searching") && Has("qboxupdatedprobe74.txt"));
        var changedShow = timer.Elapsed.TotalMilliseconds;
        Check(!Has("qboxfreshprobe42.txt"), "stale result survived re-show");
        var times = new List<double>();
        for (var i = 0; i < 10; i++)
        {
            window.Hide();
            Check(query.Text.Length == 0, "hide did not clear query");
            // 再次显示前写入查询，只测量带查询唤起；用户隐藏后再唤起时输入框应为空。
            query.Text = "qboxupdatedprobe74";
            timer.Restart(); window.Show(); Wait(() => !(bool)Get("_searching") && Rows() == 1);
            times.Add(timer.Elapsed.TotalMilliseconds);
        }
        var wide = VolumeIndex.Create(geometry, new(7, 100), new[] { File(5, ".", true) }
            .Concat(Enumerable.Range(20, 235).Select(n => File((ulong)n, $"qboxworkbench{n:D4}" + (n < 250 ? ".txt" : ".png")))));
        void Capture(string name)
        {
            window.UpdateLayout();
            var content = (FrameworkElement)window.Content;
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth),
                (int)Math.Ceiling(content.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(content);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var output = System.IO.File.Create(Path.Combine(root, "..", name + ".png"));
            encoder.Save(output);
        }
        Set("_indexes", new[] { wide });
        Set("_liveIndexes", new[] { new LiveIndexFile("workbench-probe", new(wide), 0, 0, default) });
        query.Text = "qboxworkbench";
        Wait(() => !(bool)Get("_searching") && Rows() == SearchChromeLayout.QuickResultCap);
        var results = (ListBox)window.FindName("Results");
        results.SelectedIndex = 5;
        string SelectedId() => ((SearchHit)results.SelectedItem.GetType().GetProperty("Hit")!.GetValue(results.SelectedItem)!).Candidate.Id;
        var selectedId = SelectedId();
        Capture("quick-search");
        var tabs = (StackPanel)window.FindName("CategoryTabs");
        var more = (Button)window.FindName("MoreCategories");
        RadioButton Tab(SearchCategory type) => tabs.Children.OfType<RadioButton>().Single(t => (SearchCategory)t.Tag == type);
        void SelectTab(SearchCategory type, int expected)
        {
            typeof(RadioButton).GetMethod("OnClick", Private)!.Invoke(Tab(type), null);
            Wait(() => !(bool)Get("_searching") && Rows() == expected);
            Check(Tab(type).IsVisible && Tab(type).IsChecked == true && query.Text == "qboxworkbench", "category state");
        }
        // 快捷窗口只展示 40 行，检查首屏以外的图片和菜单中零命中的分类。
        var counts = (SearchCategories)Get("_categoryCounts");
        Check(counts[SearchCategory.All] == 235 && counts[SearchCategory.Image] == 5 && more.IsVisible, "category totals");
        SelectTab(SearchCategory.Document, 40);
        Check(SelectedId() == selectedId, "filter lost matching selection");
        typeof(MainWindow).GetMethod("ExpandToFull", Private)!.Invoke(window, null);
        Wait(() => !(bool)Get("_searching") && Rows() == 230);
        Check(Tab(SearchCategory.Document).IsChecked == true, "expansion cleared category");
        SelectTab(SearchCategory.All, 235);
        Check(query.Text == "qboxworkbench" && SelectedId() == selectedId, "workbench expansion or auto-fill lost selection");
        Capture("workbench-search");
        SelectTab(SearchCategory.Image, 5);
        results.SelectedIndex = 4;
        var lateId = SelectedId();
        SelectTab(SearchCategory.All, 235);
        Check(SelectedId() == lateId, "filter reset selection beyond first page");
        results.SelectedIndex = 5;
        var setPage = typeof(MainWindow).GetMethod("SetPage", Private)!;
        setPage.Invoke(window, ["Clipboard"]);
        version = Version();
        Invoke("SearchAsync").GetAwaiter().GetResult();
        Check(Version() == version, "non-search page started a foreground query");
        typeof(MainWindow).GetMethod("OpenPreview", Private)!.Invoke(window, ["Clipboard"]);
        Capture("clipboard-preview");
        setPage.Invoke(window, ["Settings"]);
        Capture("workbench-settings");
        setPage.Invoke(window, ["Search"]);
        Wait(() => !(bool)Get("_searching") && Rows() == 235);
        Check(SelectedId() == selectedId, "return to search lost selection");
        window.ShowSearch();
        Wait(() => !(bool)Get("_searching") && Rows() == SearchChromeLayout.QuickResultCap);
        Check(SelectedId() == selectedId, "return to quick search lost visible selection");
        SelectTab(SearchCategory.Image, 5);
        Check(Has("qboxworkbench0254.png"), "missing image beyond first page");
        typeof(Button).GetMethod("OnClick", Private)!.Invoke(more, null);
        var codeItem = more.ContextMenu.Items.OfType<MenuItem>().Single(i => i.Header.ToString()!.StartsWith("代码", StringComparison.Ordinal));
        codeItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        if (more.ContextMenu != null) more.ContextMenu.IsOpen = false;
        Wait(() => !(bool)Get("_searching") && Rows() == 0);
        Check(Tab(SearchCategory.Code).IsVisible && Tab(SearchCategory.Code).IsChecked == true, "overflow category invisible");
        SelectTab(SearchCategory.All, 40);
        SelectTab(SearchCategory.Document, 40);
        var icons = Get("_icons"); var iconType = icons.GetType(); var completed = 0;
        Action<System.Windows.Media.ImageSource?> callback = _ => Interlocked.Increment(ref completed);
        for (var i = 0; i < 1000; i++) iconType.GetMethod("Load")!.Invoke(icons, ["X:\\qbox-icon-probe-" + i + ".txt", callback, 0, false]);
        iconType.GetMethod("CancelPending")!.Invoke(icons, null);
        var pending = iconType.GetField("_pending", Private)!.GetValue(icons)!;
        Check((int)pending.GetType().GetProperty("Count")!.GetValue(pending)! == 0, "old icons remained queued");
        var latestIcon = 0;
        Action<System.Windows.Media.ImageSource?> latestCallback = _ => Interlocked.Exchange(ref latestIcon, 1);
        iconType.GetMethod("Load")!.Invoke(icons, ["X:\\qbox-current-icon.txt", latestCallback, 0, false]);
        Wait(() => Volatile.Read(ref latestIcon) == 1);
        window.Hide();
        Check((SearchCategory)Get("_category") == SearchCategory.All, "hidden search retained filter");
        System.IO.File.WriteAllText(Path.Combine(root, "../report.json"), JsonSerializer.Serialize(new
        {
            unchangedCatalogPreservedRows = true, hiddenInputAndRefreshSkipped = true,
            hideInvalidatedResults = true, hideClearedQuery = true, reshowStartedEmpty = true,
            reshowUsedLatestIndex = true, staleIconQueueClearedAndReusable = true,
            workbenchExpansionAndFillPreservedSelection = true, nonSearchPageSkippedForegroundQuery = true,
            quickSearchRestoredResultCap = true,
            firstShowMs = firstShow, changedShowMs = changedShow, repeatedShowQueryMs = times,
            scope = "Offscreen STA window with placeholder icons, isolated state, no global hotkeys/worker; not physical input or end-to-end activation timing"
        }, new JsonSerializerOptions { WriteIndented = true }));
        // 实机探针验证零依赖 WinRT 离线 OCR 引擎能识别渲染出的中英文位图
        var ocrVisual = new System.Windows.Media.DrawingVisual();
        using (var dc = ocrVisual.RenderOpen())
        {
            dc.DrawRectangle(System.Windows.Media.Brushes.White, null, new Rect(0, 0, 320, 72));
            var ft = new System.Windows.Media.FormattedText(
                "QBox 截图 2026",
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new System.Windows.Media.Typeface("Microsoft YaHei UI"),
                26,
                System.Windows.Media.Brushes.Black,
                1.0);
            dc.DrawText(ft, new Point(16, 18));
        }
        var ocrBitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(320, 72, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        ocrBitmap.Render(ocrVisual);
        ocrBitmap.Freeze();
        var ocrType = typeof(MainWindow).Assembly.GetType("QBox.Desktop.Capture.NativeWinRtOcr")!;
        var ocrTask = (Task)ocrType.GetMethod("RecognizeAsync")!.Invoke(null, [ocrBitmap, null])!;
        ocrTask.GetAwaiter().GetResult();
        var ocrRes = ocrTask.GetType().GetProperty("Result")!.GetValue(ocrTask)!;
        var ocrFullText = (string)ocrRes.GetType().GetProperty("FullText")!.GetValue(ocrRes)!;
        Check(ocrFullText.Contains("2026", StringComparison.OrdinalIgnoreCase), "WinRT offline OCR probe failed: " + ocrFullText);

        // 实机探针验证：Canvas 零 Margin 标注渲染 1:1 零偏移（(40,30) 处红框不得偏移到 (0,0)）
        var annHost = new Canvas { Width = 400, Height = 300 };
        var annFrame = new Border { Width = 200, Height = 120, ClipToBounds = true, Background = System.Windows.Media.Brushes.Transparent };
        var annCanvas = new Canvas { Width = 200, Height = 120, Background = System.Windows.Media.Brushes.Transparent };
        var redRect = new System.Windows.Shapes.Rectangle
        {
            Width = 60,
            Height = 40,
            Stroke = System.Windows.Media.Brushes.Red,
            StrokeThickness = 4
        };
        Canvas.SetLeft(redRect, 40);
        Canvas.SetTop(redRect, 30);
        annCanvas.Children.Add(redRect);
        annFrame.Child = annCanvas;
        Canvas.SetLeft(annFrame, 80);
        Canvas.SetTop(annFrame, 60);
        annHost.Children.Add(annFrame);
        annHost.Measure(new Size(400, 300));
        annHost.Arrange(new Rect(0, 0, 400, 300));
        annHost.UpdateLayout();

        var annRtb = new System.Windows.Media.Imaging.RenderTargetBitmap(200, 120, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        annRtb.Render(annCanvas);
        var annPixels = new byte[200 * 120 * 4];
        annRtb.CopyPixels(annPixels, 200 * 4, 0);
        int PixelOffset(int px, int py) => (py * 200 + px) * 4;
        var pOrigin = PixelOffset(0, 0);
        var pRectEdge = PixelOffset(41, 31);
        Check(annPixels[pOrigin + 3] == 0, "Annotation export leaked pixel at (0,0)");
        Check(annPixels[pRectEdge + 2] > 200 && annPixels[pRectEdge + 3] > 200, "Annotation export missing red stroke at (41,31)");

        typeof(MainWindow).GetMethod("Quit", Private)!.Invoke(window, null);
        Console.WriteLine("Desktop lifecycle probe passed");
        return 0;
    }
    internal static void Wait(Func<bool> done)
    {
        var timer = Stopwatch.StartNew();
        while (!done())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("Desktop probe did not finish");
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame); Thread.Sleep(1);
        }
    }
}

// 应用构造会排队 Startup；探针只加载资源，禁止进入正式状态、托盘或后台入口。
internal sealed class ProbeApp : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e) { }
}
