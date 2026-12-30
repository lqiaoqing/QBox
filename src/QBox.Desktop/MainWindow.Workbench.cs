using System;
using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using QBox.Core.Clipboard;
using QBox.Core.Input;
using QBox.Core.Organization;
using QBox.Desktop.Capture;
using QBox.Desktop.Organization;

namespace QBox.Desktop;

public partial class MainWindow
{
    private static Brush Accent => (Brush)Application.Current.FindResource("WarmSelectedText");
    private static Brush Muted => (Brush)Application.Current.FindResource("WarmMuted");
    private Action? _cancelActiveHotkeyCapture;
    private Action<string>? _registeredHotkeyCapture;
    private DesktopOrganizer? _desktopOrganizer;
    private DesktopOrganizer DesktopOrganization => _desktopOrganizer ??=
        new(this, _options.StateDirectory, _store.Log, setting => _hotkey?.SetDesktopBoxes(setting) == true);

    internal void DispatchDesktopAction(DesktopAction action)
    {
        if (_quitting) return;
        _ = DesktopOrganization.RunCommandAsync(action);
    }

    private string _clipboardFilter = "全部";
    private string _clipboardSearch = "", _clipboardSelected = "";
    private readonly string[] _clipboardItems = ["项目会议纪要 · 明天上午 10 点", "图片 · 产品草图.png", "文件 · 工作计划.docx", "已置顶 · 常用地址"];

    private void OnNavigate(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string page }) SetPage(page);
    }

    private void SetPage(string page)
    {
        _cancelActiveHotkeyCapture?.Invoke();
        _cancelActiveHotkeyCapture = null;
        _hotkeyCaptureHandler = null;
        _registeredHotkeyCapture = null;
        if (ToolHost.Content is ClipboardWorkbenchView previousClipboardView)
            previousClipboardView.Detach();
        if (ToolHost.Content is QBox.Desktop.Notes.NotesWorkbenchView previousNotesView)
            previousNotesView.Detach();
        _previewOpen = false;
        var previousPage = _page;
        _page = page;
        if (_chrome.Kind == QBox.Core.Search.SearchChromeKind.Full) _lastPage = page;
        UpdateNavigation();
        UpdateSourceBarVisibility();
        if (page == "Search")
        {
            ToolHost.Content = null;
            if (IsVisible && _loaded && previousPage != "Search" && _chrome.Kind == QBox.Core.Search.SearchChromeKind.Full)
            {
                StartSearchWarmup();
                _ = SearchAsync();
            }
        }
        else
        {
            _searchWarmup.Cancel();
            _inputVersion = _queries.Cancel();
            _icons.CancelPending();
            _searching = _silentRefresh = false;
            ToolHost.Content = page == "Settings" ? BuildSettings() : BuildToolPage(page);
            // 从搜索页切到速记等工具页时，释放搜索专用空闲缓存并温和裁剪工作集（保留底层 mmap 索引，切回搜索依然秒出）。
            if (previousPage == "Search")
            {
                foreach (var live in _liveIndexes) live.View.ReleaseIdleCaches();
                _icons.ReleaseIdleCache();
                IdleWorkingSetReclaim.TrimCurrentProcess();
            }
        }
        ApplyChrome();
        if (page == "Search" && IsVisible) FocusQueryBox();
        if (page != previousPage && page is "Clipboard" or "Notes" or "Capture") RecordGraphics("page-" + page);
    }

    internal void ToggleClipboard()
    {
        if (_quitting || _clipboard == null) return;
        _clipboardQuick ??= new ClipboardQuickWindow(_clipboard, ExpandClipboardToWorkbench, OpenTranslateWithText, SaveToNotes);
        if (_clipboardQuick.IsVisible)
        {
            _clipboardQuick.Hide();
            return;
        }
        _clipboardQuick.ShowAtTarget();
        RecordGraphics("quick-clipboard");
    }

    private void ExpandClipboardToWorkbench(string query, ClipboardFilterKind filter, string? selectedId)
    {
        _clipboardSearch = query;
        _clipboardFilter = filter switch
        {
            ClipboardFilterKind.Text => "文字",
            ClipboardFilterKind.Image => "图片",
            ClipboardFilterKind.Files => "文件",
            _ => "全部"
        };
        if (!string.IsNullOrEmpty(selectedId)) _clipboardSelected = selectedId;
        var wasVisible = IsVisible;
        if (!wasVisible) { _chrome.ShowFromHidden(); Show(); }
        _chrome.TryExpandToFull();
        SetPage("Clipboard");
        ApplyChromeAfterKindChange();
        if (!wasVisible) PlaceWindow(true);
        WindowState = WindowState.Normal;
        ActivateWindow();
    }

    internal void StartCapture()
    {
        if (_quitting || _capture == null) return;
        // 截图启动前先暂停轮盘识别，整个截图会话期间保留截图自己的右键取消。
        _hotkey?.SetRadialPause(RadialPauseReason.Screenshot, true);
        _capture.StartCapture();
        if (!_capture.HasActiveOverlay) _hotkey?.SetRadialPause(RadialPauseReason.Screenshot, false);
    }

    private async void StartCaptureFromWorkbench(string? historyId = null)
    {
        if (_quitting || _capture == null) return;
        _hotkey?.SetRadialPause(RadialPauseReason.Screenshot, true);
        Hide();
        await Task.Delay(180);
        if (_quitting)
        {
            _hotkey?.SetRadialPause(RadialPauseReason.Screenshot, false);
            return;
        }
        _capture.StartCapture(historyId);
        if (!_capture.HasActiveOverlay) _hotkey?.SetRadialPause(RadialPauseReason.Screenshot, false);
    }

    /// <summary>截图覆盖层（原生或 WPF）显示状态变化时同步截图暂停原因，结束、失败与取消均解除。</summary>
    private void OnCaptureOverlayStateChanged()
    {
        if (_quitting || _capture == null || _hotkey == null) return;
        _hotkey.SetRadialPause(RadialPauseReason.Screenshot, _capture.HasActiveOverlay);
        if (!_capture.HasActiveOverlay) TryShowPendingUpdatePrompt();
    }

    private void OpenTranslateWithText(string text)
    {
        if (_quitting || string.IsNullOrWhiteSpace(text)) return;
        // 联动入口把短选区留在当前窗口附近，较长原文使用工作台的完整编辑空间。
        if (text.Length <= 240 && text.ReplaceLineEndings("\n").Count(character => character == '\n') < 4)
            ShowTranslationQuick(text, QBox.Windows.Clipboard.ClipboardTargetPaster.CaptureTarget().WindowHandle);
        else
            OpenTranslationWorkbench(text);
    }

    private void PinFromClipboard()
    {
        if (_quitting || _capture == null) return;
        _capture.PinFromClipboard();
    }

    private void UpdateNavigation()
    {
        if (!IsInitialized) return;
        var compact = Width < 700;
        foreach (var button in new[] { SettingsNav }.Concat(((StackPanel)((DockPanel)Navigation.Child).Children[1]).Children.OfType<Button>()))
        {
            var page = (string)button.Tag;
            button.Content = compact ? string.Empty : button.ToolTip;
            // 选中配色和左侧竖线由当前页面状态驱动模板触发器，不直接写入颜色。
            NavItem.SetIsSelected(button, page == _page);
        }
    }

    private static TextBlock Text(string text, double size = 14, Brush? color = null) => new()
    { Text = text, FontSize = size, Foreground = color ?? (Brush)Application.Current.FindResource("WarmInk"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
    private static Button Button(string text, RoutedEventHandler click) { var b = new Button { Content = text, Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 4, 8, 8), HorizontalAlignment = HorizontalAlignment.Left, Focusable = true }; b.Click += click; return b; }
    private static StackPanel Page(string title)
    {
        var p = new StackPanel { Margin = new Thickness(28, 20, 28, 20) };
        p.Children.Add(Text(title, 24));
        p.Children.Add(Text("界面预览 · 示例数据", 12, Accent));
        return p;
    }
    private static ScrollViewer Scroll(UIElement content) => new() { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

    private UIElement BuildToolPage(string page)
    {
        if (page == "Desktop") return DesktopOrganization.Build();
        if (page == "Clipboard" && _clipboard != null)
        {
            return new ClipboardWorkbenchView(
                _clipboard,
                _clipboardSearch,
                _clipboardFilter,
                _clipboardSelected,
                HotkeyRegistration.FormatClipboardDisplay(_settings.ClipboardHotkey),
                ToggleClipboard,
                (search, filter, selected) =>
                {
                    _clipboardSearch = search;
                    _clipboardFilter = filter;
                    _clipboardSelected = selected;
                },
                OpenTranslateWithText,
                SaveToNotes);
        }
        if (page == "Notes" && _notes != null)
        {
            return new QBox.Desktop.Notes.NotesWorkbenchView(
                _notes,
                HotkeyRegistration.FormatClipboardDisplay(_settings.NotesHotkey),
                ToggleNotes,
                _settings.NotesSidebarCollapsed,
                collapsed =>
                {
                    _settings = _settings with { NotesSidebarCollapsed = collapsed };
                    SaveSettings();
                });
        }
        if (page == "Capture" && _capture != null)
            return BuildRealCapturePage();
        if (page == "Translate" && _translation != null)
            return GetTranslationWorkbench();
        var p = Page(page switch { "Clipboard" => "剪贴板", "Capture" => "截图与贴图", _ => "翻译" });
        if (page == "Clipboard")
        {
            p.Children.Add(Text("浏览最近复制的内容，选择后查看详情。", 14, Muted));
            var open = Button("查看快捷面板", (_, _) => OpenPreview("Clipboard")); _previewReturn = open; p.Children.Add(open);
            AddClipboard(p, false);
        }
        else if (page == "Capture")
        {
            p.Children.Add(Text("选择区域后可使用标注、保存、贴图和文字识别。这里仅展示示例流程。", 14, Muted));
            var open = Button("查看截图流程", (_, _) => OpenPreview("Capture")); _previewReturn = open; p.Children.Add(open);
            p.Children.Add(Text("截图  →  选择区域  →  标注或识别文字", 18, Accent));
        }
        return Scroll(p);
    }

    private void AddClipboard(Panel p, bool preview)
    {
        var filters = new ComboBox { Width = 150, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10), ItemsSource = new[] { "全部", "文字", "图片", "文件" }, SelectedItem = _clipboardFilter };
        var search = new TextBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10), ToolTip = "搜索示例内容", Text = _clipboardSearch };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (!preview) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var left = new StackPanel();
        var pinned = new ListBox { MinHeight = 40, Margin = new Thickness(0, 0, 8, 8) };
        var recent = new ListBox { MinHeight = 110, Margin = new Thickness(0, 0, 8, 8) };
        var right = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        var detail = Text("", 14, Muted);
        var thumbnail = new Border { Width = 110, Height = 70, Background = (Brush)FindResource("WarmSelected"), Child = new TextBlock { Text = "▧  图片示例", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Accent }, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        void Select(ListBox list, ListBox other)
        {
            if (list.SelectedItem is not string item) return;
            _clipboardSelected = item; other.UnselectAll(); detail.Text = "详情 · " + item;
            thumbnail.Visibility = item.StartsWith("图片") ? Visibility.Visible : Visibility.Collapsed;
        }
        pinned.SelectionChanged += (_, _) => Select(pinned, recent);
        recent.SelectionChanged += (_, _) => Select(recent, pinned);
        void Update()
        {
            var filtered = _clipboardItems.Where(x => (_clipboardFilter == "全部" || x.Contains(_clipboardFilter) || _clipboardFilter == "文字" && !x.StartsWith("图片") && !x.StartsWith("文件")) && x.Contains(_clipboardSearch, StringComparison.OrdinalIgnoreCase)).ToArray();
            pinned.ItemsSource = filtered.Where(x => x.StartsWith("已置顶")).ToArray();
            recent.ItemsSource = filtered.Where(x => !x.StartsWith("已置顶")).ToArray();
            if (filtered.Contains(_clipboardSelected)) { if (_clipboardSelected.StartsWith("已置顶")) pinned.SelectedItem = _clipboardSelected; else recent.SelectedItem = _clipboardSelected; }
            else { recent.SelectedIndex = recent.Items.Count > 0 ? 0 : -1; if (recent.SelectedIndex < 0) pinned.SelectedIndex = pinned.Items.Count > 0 ? 0 : -1; }
            if (filtered.Length == 0) detail.Text = "没有匹配的示例";
        }
        filters.SelectionChanged += (_, _) => { _clipboardFilter = (string)filters.SelectedItem; Update(); };
        search.TextChanged += (_, _) => { _clipboardSearch = search.Text; Update(); };
        p.Children.Add(search); p.Children.Add(filters);
        left.Children.Add(Text("置顶", 15)); left.Children.Add(pinned); left.Children.Add(Text("最近", 15)); left.Children.Add(recent);
        right.Children.Add(Text("内容详情", 15)); right.Children.Add(detail); right.Children.Add(thumbnail);
        right.Children.Add(Button("纯文本粘贴（演示）", (_, _) => detail.Text = "演示：此操作不会向其他窗口粘贴。"));
        grid.Children.Add(left);
        if (preview) left.Children.Add(right); else { Grid.SetColumn(right, 1); grid.Children.Add(right); }
        p.Children.Add(grid);
        if (preview) p.Children.Add(Button("展开到工作台", (_, _) => SetPage("Clipboard")));
        Update();
    }

    private void OpenPreview(string page)
    {
        _previewOpen = true;
        var p = Page(page == "Clipboard" ? "剪贴板快捷面板" : "截图流程");
        p.Children.Add(Button("取消", (_, _) => ClosePreview()));
        if (page == "Clipboard") AddClipboard(p, true);
        else AddCapture(p);
        var surface = new Border { Background = (Brush)FindResource("WarmSurface"), BorderBrush = (Brush)FindResource("WarmBorder"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Child = Scroll(p), MaxWidth = page == "Capture" ? 680 : 520, MaxHeight = 520, Margin = new Thickness(20), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        ToolHost.Content = surface;
    }

    private void AddCapture(Panel p)
    {
        p.Children.Add(Text("在示例区域拖动选择范围。", 14, Muted));
        var canvas = new Canvas { MaxWidth = 450, Height = 220, Background = (Brush)FindResource("WarmShell"), HorizontalAlignment = HorizontalAlignment.Stretch, ClipToBounds = true };
        var selection = new Rectangle { Stroke = Accent, StrokeThickness = 2, Fill = (Brush)FindResource("WarmSelected"), Visibility = Visibility.Collapsed };
        var toolbar = new Border { Background = (Brush)FindResource("WarmSurface"), BorderBrush = Accent, BorderThickness = new Thickness(1), Padding = new Thickness(6), Child = new TextBlock { Text = "标注   复制   保存   贴图   OCR", Foreground = Accent }, Visibility = Visibility.Collapsed };
        canvas.Children.Add(selection); canvas.Children.Add(toolbar);
        Point? origin = null;
        void SetBounds(Rect area)
        {
            Canvas.SetLeft(selection, area.X); Canvas.SetTop(selection, area.Y);
            selection.Width = area.Width; selection.Height = area.Height;
            selection.Visibility = Visibility.Visible;
        }
        canvas.MouseLeave += (_, _) => { if (origin == null && toolbar.Visibility != Visibility.Visible) selection.Visibility = Visibility.Collapsed; };
        canvas.MouseLeftButtonDown += (_, e) => { origin = e.GetPosition(canvas); canvas.CaptureMouse(); SetBounds(new Rect(origin.Value, origin.Value)); toolbar.Visibility = Visibility.Collapsed; };
        canvas.MouseMove += (_, e) =>
        {
            var mouse = e.GetPosition(canvas);
            if (origin is Point start)
            {
                var end = new Point(Math.Clamp(mouse.X, 0, canvas.ActualWidth), Math.Clamp(mouse.Y, 0, canvas.ActualHeight));
                SetBounds(new Rect(start, end));
            }
            else if (toolbar.Visibility != Visibility.Visible && canvas.ActualWidth >= 24)
            {
                var half = canvas.ActualWidth / 2;
                SetBounds(new Rect(mouse.X < half ? 8 : half + 4, 10, half - 12, canvas.ActualHeight - 20));
            }
        };
        canvas.MouseLeftButtonUp += (_, e) => { if (origin == null) return; var end = e.GetPosition(canvas); origin = null; canvas.ReleaseMouseCapture(); Canvas.SetLeft(toolbar, Math.Clamp(end.X, 0, Math.Max(0, canvas.ActualWidth - 250))); Canvas.SetTop(toolbar, Math.Clamp(end.Y + 4, 0, 190)); toolbar.Visibility = Visibility.Visible; };
        p.Children.Add(canvas);
    }

    private void ClosePreview()
    {
        _previewOpen = false;
        ToolHost.Content = BuildToolPage(_page);
        _previewReturn?.Focus();
    }

    private UIElement BuildRealCapturePage()
    {
        var capture = _capture!;
        var ink = (Brush)FindResource("WarmInk");
        var muted = (Brush)FindResource("WarmMuted");
        var shell = (Brush)FindResource("WarmShell");
        var paper = (Brush)FindResource("WarmSurface");
        var line = (Brush)FindResource("WarmBorder");
        var selected = (Brush)FindResource("WarmSelected");
        var selectedInk = (Brush)FindResource("WarmSelectedText");
        var danger = (Brush)FindResource("WarmDanger");
        var p = new StackPanel { Margin = new Thickness(28, 22, 28, 28) };

        const string captureGlyph = "M2,6 V2 H6 M10,2 H14 V6 M14,10 V14 H10 M6,14 H2 V10";
        const string pinGlyph = "M8,2 L14,8 M9,3 L7,7 H4 L3,8 L8,13 L9,12 V9 L13,7 M6,11 L2,15";
        const string folderGlyph = "M2,13 V4 H6 L8,6 H14 V13 Z";
        const string copyGlyph = "M6,4 V2 H14 V10 H12 M2,5 H11 V14 H2 Z";

        Button CaptureAction(string label, RoutedEventHandler action, string? glyph = null, bool primary = false, string? key = null)
        {
            var button = new Button
            {
                Content = label,
                Style = (Style)FindResource(primary ? "WarmPrimaryButton" : "WarmButton"),
                Margin = new Thickness(0, 0, 6, 5),
                Padding = new Thickness(9, 5, 9, 5)
            };
            if (glyph != null)
            {
                var content = new StackPanel { Orientation = Orientation.Horizontal };
                var icon = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse(glyph),
                    Width = 14,
                    Height = 14,
                    Stretch = Stretch.Uniform,
                    StrokeThickness = 1.4,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    Margin = new Thickness(0, 0, 5, 0)
                };
                icon.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(Control.Foreground)) { Source = button });
                content.Children.Add(icon);
                content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
                if (!string.IsNullOrEmpty(key))
                    content.Children.Add(new TextBlock { Text = key, FontSize = 11, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
                button.Content = content;
                System.Windows.Automation.AutomationProperties.SetName(button, label);
            }
            button.Click += action;
            return button;
        }

        var pageTitle = Text("截图与贴图", 24, ink);
        pageTitle.FontWeight = FontWeights.SemiBold;
        p.Children.Add(pageTitle);
        var heroActions = new WrapPanel { Margin = new Thickness(0, 2, 0, 12) };
        var captureKey = string.IsNullOrWhiteSpace(_settings.CaptureHotkey) ? null : HotkeyRegistration.FormatClipboardDisplay(_settings.CaptureHotkey);
        heroActions.Children.Add(CaptureAction("开始截图", (_, _) => StartCaptureFromWorkbench(), captureGlyph, primary: true, key: captureKey));

        var feedbackText = Text("", 12, selectedInk);
        feedbackText.Visibility = Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetLiveSetting(feedbackText, System.Windows.Automation.AutomationLiveSetting.Polite);

        var pinClipboard = CaptureAction("贴图剪贴板", (_, _) =>
        {
            if (_capture?.PinFromClipboard() == true)
            {
                feedbackText.Visibility = Visibility.Collapsed;
            }
            else
            {
                feedbackText.Foreground = danger;
                feedbackText.Text = "剪贴板或历史记录中暂无可贴图的图片。";
                feedbackText.Visibility = Visibility.Visible;
            }
        }, pinGlyph);
        pinClipboard.ToolTip = "剪贴板贴图快捷键：" + HotkeyRegistration.FormatClipboardDisplay(_settings.PinClipboardHotkey);
        heroActions.Children.Add(pinClipboard);
        heroActions.Children.Add(CaptureAction("保存目录", (_, _) =>
        {
            try
            {
                var dir = string.IsNullOrWhiteSpace(_settings.CaptureSaveDirectory)
                    ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "QBox")
                    : _settings.CaptureSaveDirectory;
                Directory.CreateDirectory(dir);
                using var proc = Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
            catch (Exception error) { _store.Log(error); }
        }, folderGlyph));

        var enhancedOcrCheck = SettingsSwitch(RapidOcrBridge.IsActive);
        enhancedOcrCheck.VerticalAlignment = VerticalAlignment.Center;
        enhancedOcrCheck.ToolTip = "启用高精度 OCR 引擎（RapidOCR v4）";
        System.Windows.Automation.AutomationProperties.SetName(enhancedOcrCheck, "高精度 OCR");
        var ocrToggle = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 6, 5) };
        ocrToggle.Children.Add(new TextBlock { Text = "高精度 OCR", Foreground = ink, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        ocrToggle.Children.Add(enhancedOcrCheck);
        var installOcr = new Button
        {
            Style = (Style)FindResource("WarmButton"),
            Foreground = selectedInk,
            Margin = new Thickness(0, 0, 6, 5)
        };

        void RefreshOcrControls()
        {
            enhancedOcrCheck.IsChecked = RapidOcrBridge.IsActive;
            installOcr.Content = RapidOcrBridge.IsAvailable ? "补齐 OCR 语言" : "安装高精度 OCR";
            installOcr.Visibility = RapidOcrBridge.HasAllLanguages ? Visibility.Collapsed : Visibility.Visible;
        }

        void SaveEnhancedOcr(bool enable)
        {
            RapidOcrBridge.IsEnabled = enable;
            if (!enable) RapidOcrBridge.ShutdownWorker();
            _settings = _settings with { UseEnhancedOcrEngine = enable };
            SaveSettings();
        }

        async Task ConfigureOcrAsync(bool startDownload)
        {
            if (await RapidOcrInstallWindow.ShowSharedAsync(this, startDownload, requireAllLanguages: RapidOcrBridge.IsAvailable))
            {
                SaveEnhancedOcr(true);
                feedbackText.Foreground = selectedInk;
                feedbackText.Text = "RapidOCR v4 已安装并启用。";
                feedbackText.Visibility = Visibility.Visible;
            }
            RefreshOcrControls();
        }

        installOcr.Click += async (_, _) => await ConfigureOcrAsync(startDownload: true);
        enhancedOcrCheck.Click += async (_, _) =>
        {
            var enable = enhancedOcrCheck.IsChecked == true;
            if (enable && !RapidOcrBridge.IsAvailable)
            {
                enhancedOcrCheck.IsChecked = false;
                await ConfigureOcrAsync(startDownload: false);
                return;
            }
            SaveEnhancedOcr(enable);
        };
        void OnOcrControlsActivated(object? sender, EventArgs e) => RefreshOcrControls();
        // 排版面板也能安装引擎，回到此页面时重新读取实际安装状态。
        heroActions.Loaded += (_, _) => { Activated += OnOcrControlsActivated; RefreshOcrControls(); };
        heroActions.Unloaded += (_, _) => Activated -= OnOcrControlsActivated;
        heroActions.Children.Add(ocrToggle);
        heroActions.Children.Add(installOcr);
        heroActions.Children.Add(CaptureAction("模型目录", (_, _) => RapidOcrBridge.OpenModelsDirectory()));
        p.Children.Add(heroActions);
        p.Children.Add(feedbackText);

        DockPanel SectionHeading(string title, TextBlock count, params Button[] actions)
        {
            var header = new DockPanel { Margin = new Thickness(0, 2, 0, 8) };
            var right = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            foreach (var action in actions) right.Children.Add(action);
            DockPanel.SetDock(right, Dock.Right);
            header.Children.Add(right);
            var left = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = ink, VerticalAlignment = VerticalAlignment.Center });
            left.Children.Add(new Border
            {
                Background = shell, CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Child = count
            });
            header.Children.Add(left);
            return header;
        }

        Border EmptyCard(string title, string hint)
        {
            var content = new WrapPanel();
            content.Children.Add(new TextBlock { Text = title, Foreground = ink, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 12, 0) });
            content.Children.Add(new TextBlock { Text = hint, Foreground = muted, TextWrapping = TextWrapping.Wrap });
            return new Border
            {
                Background = paper, BorderBrush = line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 18), Child = content
            };
        }

        var pinsCount = new TextBlock { Foreground = muted };
        var collapsePins = CaptureAction("收纳全部", (_, _) => capture.CollapseAllPins());
        var closePins = CaptureAction("关闭全部", (_, _) => capture.CloseAllPins());
        p.Children.Add(SectionHeading("当前桌面贴图", pinsCount, collapsePins, closePins));
        var pinsHost = new WrapPanel { Margin = new Thickness(0, 0, 0, 16) };
        var emptyPins = EmptyCard("暂无桌面贴图", "截图后按 Ctrl + T 即可贴图");
        p.Children.Add(emptyPins);
        p.Children.Add(pinsHost);

        var historyCount = new TextBlock { Foreground = muted };
        var clearHistBtn = CaptureAction("清空历史", (_, _) => capture.ClearHistory());
        clearHistBtn.Foreground = danger;
        p.Children.Add(SectionHeading("最近截图历史", historyCount, clearHistBtn));
        var historyHost = new System.Windows.Controls.Primitives.UniformGrid { Columns = 1, Margin = new Thickness(0, 0, 0, 16) };
        historyHost.SizeChanged += (_, e) => historyHost.Columns = e.NewSize.Width >= 580 ? 2 : 1;
        var emptyHistory = EmptyCard("暂无历史截图", "截图后复制、贴图、保存或识字，记录会出现在这里。");
        p.Children.Add(emptyHistory);
        p.Children.Add(historyHost);

        // 三、快捷键速览卡片网格
        p.Children.Add(new TextBlock { Text = "常用快捷键速览", FontSize = 15.5, FontWeight = FontWeights.SemiBold, Foreground = ink, Margin = new Thickness(0, 2, 0, 8) });
        var shortcutCard = new Border
        {
            Background = paper,
            BorderBrush = line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 14, 16, 10)
        };
        var shortcutGrid = new WrapPanel();
        (string Key, string Desc)[] shortcuts =
        [
            ("移动 / 滚轮", "智能吸附元素与切换父子层级"),
            ("Tab", "切换「智能元素 / 仅窗口」模式"),
            ("Enter / Ctrl+C", "复制当前选区（悬停态直接生效）"),
            ("Ctrl+T", "原位贴图到桌面（M 收纳为小图标）"),
            ("Shift+C", "离线 OCR 识字并秒开排版面板"),
            ("Ctrl+O", "选区内原位文字高亮框选"),
            (", / .", "回溯上一张 / 下一张历史屏幕快照"),
            ("R / Shift+R", "复用上一次截图选区坐标框"),
            ("Ctrl+S / Ctrl+A", "保存截图文件 / 全屏选区"),
            ("C / Shift / P", "复制色值 / 切换 HEX·RGB / 坐标基准"),
            ("W/A/S/D / 方向键", "1px 微调光标或选区（+Shift 10px）"),
            ("`（反引号）", "显示或隐藏截图时刻鼠标光标")
        ];
        foreach (var (key, desc) in shortcuts)
        {
            var row = new WrapPanel { MaxWidth = 340, Margin = new Thickness(0, 0, 12, 8) };
            var keyCap = new Border
            {
                Background = shell,
                BorderBrush = line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(0, 0, 8, 0),
                MinWidth = 98
            };
            keyCap.Child = new TextBlock { Text = key, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = ink, TextAlignment = TextAlignment.Center };
            row.Children.Add(keyCap);
            row.Children.Add(new TextBlock { Text = desc, FontSize = 12, Foreground = muted, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            shortcutGrid.Children.Add(row);
        }
        shortcutCard.Child = shortcutGrid;
        p.Children.Add(shortcutCard);

        Button MakeMiniAction(string text, RoutedEventHandler handler, bool primary = false, string? glyph = null)
        {
            var button = CaptureAction(text, handler, glyph);
            if (primary)
            {
                button.Background = selected;
                button.Foreground = selectedInk;
            }
            return button;
        }

        void RefreshPinsOnly()
        {
            pinsHost.Children.Clear();
            var active = capture.ActivePins;
            pinsCount.Text = active.Count.ToString();
            collapsePins.IsEnabled = closePins.IsEnabled = active.Count > 0;
            pinsHost.Visibility = active.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            emptyPins.Visibility = active.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var pin in active)
            {
                var card = new Border
                {
                    Background = paper,
                    BorderBrush = line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(12),
                    Margin = new Thickness(0, 0, 12, 12),
                    Width = 246
                };
                var box = new StackPanel();
                var previewBox = new Border
                {
                    Background = shell,
                    BorderBrush = shell,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Height = 108,
                    Padding = new Thickness(6),
                    Margin = new Thickness(0, 0, 0, 8),
                    Child = new Image { Source = pin.SourceBitmap, Stretch = Stretch.Uniform }
                };
                box.Children.Add(previewBox);
                box.Children.Add(new TextBlock { Text = pin.SummaryText, FontSize = 12, Foreground = muted, Margin = new Thickness(0, 0, 0, 8) });
                var row = new WrapPanel();
                row.Children.Add(MakeMiniAction(pin.IsCollapsed ? "原位展开" : "置前查看", (_, _) => pin.FocusAndReveal(), primary: true));
                row.Children.Add(MakeMiniAction(pin.IsCollapsed ? "展开" : "收纳", (_, _) => pin.ToggleCollapseToIcon()));
                row.Children.Add(MakeMiniAction("OCR", (_, _) => capture.OpenOcrWorkbench(pin.SourceBitmap)));
                row.Children.Add(MakeMiniAction("关闭", (_, _) => pin.Close()));
                box.Children.Add(row);
                card.Child = box;
                pinsHost.Children.Add(card);
            }
        }

        void RefreshHistoryOnly()
        {
            historyHost.Children.Clear();
            var histories = capture.HistoryStore.Entries;
            historyCount.Text = histories.Count.ToString();
            historyHost.Visibility = histories.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            emptyHistory.Visibility = histories.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            clearHistBtn.IsEnabled = histories.Count > 0;
            for (var i = 0; i < histories.Count; i++)
            {
                var entry = histories[i];
                // 历史列表按缩略图宽度解码，避免加载所有原图。
                var thumbBmp = capture.LoadHistoryCropBitmap(entry, decodePixelWidth: 320);
                var card = new Border
                {
                    Background = paper,
                    BorderBrush = line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(12),
                    Margin = new Thickness(0, 0, 10, 10)
                };
                var box = new StackPanel();
                if (thumbBmp != null)
                {
                    box.Children.Add(new Border
                    {
                        Background = shell,
                        BorderBrush = shell,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(7),
                        Height = 145,
                        Padding = new Thickness(6),
                        Margin = new Thickness(0, 0, 0, 8),
                        Child = new Image { Source = thumbBmp, Stretch = Stretch.Uniform }
                    });
                }
                box.Children.Add(new TextBlock
                {
                    Text = $"{entry.Selection.Width} × {entry.Selection.Height} px  ·  {entry.CapturedAt:MM-dd HH:mm:ss}",
                    FontSize = 12,
                    Foreground = muted,
                    Margin = new Thickness(0, 0, 0, 8)
                });
                var actionsWrap = new WrapPanel();
                actionsWrap.Children.Add(MakeMiniAction("复制", (_, _) =>
                {
                    var fullBmp = capture.LoadHistoryCropBitmap(entry);
                    if (fullBmp == null) return;
                    capture.CopyBitmap(fullBmp);
                    feedbackText.Foreground = selectedInk;
                    feedbackText.Text = "已复制该历史截图到剪贴板。";
                    feedbackText.Visibility = Visibility.Visible;
                }, glyph: copyGlyph));
                actionsWrap.Children.Add(MakeMiniAction("贴图", (_, _) =>
                {
                    var fullBmp = capture.LoadHistoryCropBitmap(entry);
                    if (fullBmp == null) return;
                    var area = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position).WorkingArea;
                    capture.CreatePin(fullBmp, area.Left + 80, area.Top + 80);
                }, glyph: pinGlyph));
                actionsWrap.Children.Add(MakeMiniAction("OCR 排版", (_, _) =>
                {
                    var fullBmp = capture.LoadHistoryCropBitmap(entry);
                    if (fullBmp == null) return;
                    capture.OpenOcrWorkbench(fullBmp, null, autoCopyWhenReady: true);
                }, primary: true, glyph: captureGlyph));
                var more = CaptureAction("⋯", (sender, _) =>
                {
                    if (sender is not Button { ContextMenu: { } context } button) return;
                    context.PlacementTarget = button;
                    context.IsOpen = true;
                });
                more.ToolTip = "更多操作";
                System.Windows.Automation.AutomationProperties.SetName(more, "更多操作");
                var menu = new ContextMenu
                {
                    Background = paper, BorderBrush = line,
                    Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
                };
                var recapture = new MenuItem { Header = "重截" };
                recapture.Click += (_, _) => StartCaptureFromWorkbench(entry.Id);
                var delete = new MenuItem { Header = "删除", Foreground = danger };
                delete.Click += (_, _) => capture.DeleteHistoryEntry(entry.Id);
                menu.Items.Add(recapture);
                menu.Items.Add(delete);
                more.ContextMenu = menu;
                actionsWrap.Children.Add(more);
                box.Children.Add(actionsWrap);
                card.Child = box;
                historyHost.Children.Add(card);
            }
        }

        var page = Scroll(p);
        // 页面离开时一起解除订阅，避免历史变化继续刷新已卸载的卡片。
        void OnPinsChanged() => Dispatcher.BeginInvoke(() => { if (page.IsLoaded) RefreshPinsOnly(); });
        void OnHistoryChanged() => Dispatcher.BeginInvoke(() => { if (page.IsLoaded) RefreshHistoryOnly(); });
        page.Loaded += (_, _) =>
        {
            capture.PinsChanged += OnPinsChanged;
            capture.HistoryChanged += OnHistoryChanged;
            RefreshPinsOnly();
            RefreshHistoryOnly();
        };
        page.Unloaded += (_, _) =>
        {
            capture.PinsChanged -= OnPinsChanged;
            capture.HistoryChanged -= OnHistoryChanged;
        };
        return page;
    }

    private bool SetCaptureHotkey(string setting)
    {
        if (_hotkey!.SetCapture(setting))
        {
            _settings = _settings with { CaptureHotkey = setting }; SaveSettings();
            _notice = null;
        }
        else _notice = "该快捷键已被占用或与其他模块冲突，当前保持为 " + _hotkey.CaptureDisplay;
        RefreshStatus();
        return _notice == null;
    }

    private bool SetPinClipboardHotkey(string setting)
    {
        if (_hotkey!.SetPinClipboard(setting))
        {
            _settings = _settings with { PinClipboardHotkey = setting }; SaveSettings();
            _notice = null;
        }
        else _notice = "该快捷键已被占用或与其他模块冲突，当前保持为 " + _hotkey.PinClipboardDisplay;
        RefreshStatus();
        return _notice == null;
    }

    private void ChooseCaptureSaveDirectory(TextBlock targetLabel)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择截图默认保存目录", Multiselect = false };
        if (!string.IsNullOrWhiteSpace(_settings.CaptureSaveDirectory) && Directory.Exists(_settings.CaptureSaveDirectory))
            picker.InitialDirectory = _settings.CaptureSaveDirectory;
        if (picker.ShowDialog(this) != true) return;
        _settings = _settings with { CaptureSaveDirectory = picker.FolderName };
        SaveSettings();
        targetLabel.Text = picker.FolderName;
    }

    private FrameworkElement BuildHotkeySelector(
        KeyValuePair<string, string>[] presets,
        string initialSetting,
        Func<string, string> formatDisplay,
        Func<string, bool> apply,
        Func<string> getCurrentSetting,
        Func<string> getCurrentDisplay)
    {
        var container = new StackPanel();
        var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 0, 4) };
        var combo = new ComboBox { DisplayMemberPath = "Value", SelectedValuePath = "Key", Width = 156, VerticalContentAlignment = VerticalAlignment.Center };
        var captureBtn = new Button { Content = "录入自定义…", Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(4, 0, 0, 0), Cursor = Cursors.Hand, Focusable = true };
        var message = Text("当前：" + getCurrentDisplay(), 12, Muted);
        message.Margin = new Thickness(0);
        message.TextAlignment = TextAlignment.Right;

        var updating = false;
        void RebuildItems(string selected)
        {
            updating = true;
            try
            {
                var list = presets.ToList();
                if (!list.Any(x => string.Equals(x.Key, selected, StringComparison.OrdinalIgnoreCase)))
                    list.Add(new KeyValuePair<string, string>(selected, "自定义：" + formatDisplay(selected)));
                combo.ItemsSource = list;
                combo.SelectedValue = list.First(x => string.Equals(x.Key, selected, StringComparison.OrdinalIgnoreCase)).Key;
            }
            finally { updating = false; }
        }

        RebuildItems(initialSetting);

        combo.SelectionChanged += (_, _) =>
        {
            if (updating || combo.SelectedValue is not string key) return;
            if (apply(key))
            {
                message.Foreground = Muted;
                message.Text = "当前：" + getCurrentDisplay();
                return;
            }
            message.Foreground = (Brush)FindResource("WarmDanger");
            message.Text = _notice ?? "注册失败";
            RebuildItems(getCurrentSetting());
        };

        var capturing = false;
        void OnWindowCapturedKey(System.Windows.Input.KeyEventArgs e)
        {
            if (!capturing) return;
            e.Handled = true;
            var actualKey = e.Key switch
            {
                Key.System => e.SystemKey,
                Key.ImeProcessed => e.ImeProcessedKey,
                _ => e.Key
            };
            if (actualKey == Key.Escape) { StopCapture(cancelled: true); return; }
            if (!HotkeyRegistration.TryFormatCapturedHotkey(Keyboard.Modifiers, actualKey, out var setting, out string _, out var partial))
            {
                message.Foreground = Accent;
                message.Text = partial != null
                    ? "正在录入：" + partial
                    : "需包含 Ctrl / Alt / Shift / Win 修饰键（或直接按 F1~F12）";
                return;
            }
            ApplyCapturedHotkey(setting);
        }

        void ApplyCapturedHotkey(string setting)
        {
            StopCapture(cancelled: false);
            if (apply(setting))
            {
                RebuildItems(setting);
                message.Foreground = Muted;
                message.Text = "已生效：" + getCurrentDisplay();
            }
            else
            {
                message.Foreground = (Brush)FindResource("WarmDanger");
                message.Text = _notice ?? "该快捷键已被占用或冲突";
                RebuildItems(getCurrentSetting());
            }
        }

        void StopCapture(bool cancelled = false)
        {
            if (!capturing) return;
            capturing = false;
            _hotkey?.SetRadialPause(RadialPauseReason.HotkeyCapture, false);
            _hotkeyCaptureHandler = null;
            _registeredHotkeyCapture = null;
            _cancelActiveHotkeyCapture = null;
            InputMethod.SetIsInputMethodEnabled(captureBtn, true);
            captureBtn.Content = "录入自定义…";
            captureBtn.ClearValue(Control.BackgroundProperty);
            captureBtn.ClearValue(Control.ForegroundProperty);
            if (cancelled)
            {
                message.Foreground = Muted;
                message.Text = "当前：" + getCurrentDisplay();
            }
        }

        captureBtn.Click += (_, _) =>
        {
            if (capturing) { StopCapture(cancelled: true); return; }
            _cancelActiveHotkeyCapture?.Invoke();
            // 录入快捷键期间以独立原因暂停轮盘识别，避免按住 Ctrl 触发轮盘。
            _hotkey?.SetRadialPause(RadialPauseReason.HotkeyCapture, true);
            _cancelActiveHotkeyCapture = () => StopCapture(cancelled: true);
            _hotkeyCaptureHandler = OnWindowCapturedKey;
            _registeredHotkeyCapture = ApplyCapturedHotkey;
            capturing = true;
            InputMethod.SetIsInputMethodEnabled(captureBtn, false);
            captureBtn.Content = "请按组合键 (Esc 取消)…";
            captureBtn.Background = (Brush)FindResource("WarmSelected");
            captureBtn.Foreground = (Brush)FindResource("WarmSelectedText");
            message.Foreground = Accent;
            message.Text = "请按下带修饰键的组合（如 Ctrl+Alt+Q 或 F9）";
            captureBtn.Focus();
            Keyboard.Focus(captureBtn);
        };

        combo.DropDownOpened += (_, _) => StopCapture(cancelled: true);

        row.Children.Add(combo);
        row.Children.Add(captureBtn);
        container.Children.Add(row);
        container.Children.Add(message);
        return container;
    }

    private bool CaptureRegisteredHotkey(string setting)
    {
        if (!IsActive || _registeredHotkeyCapture is not { } capture) return false;
        capture(setting);
        return true;
    }

    private bool SetClipboardHotkey(string setting)
    {
        if (_hotkey!.SetClipboard(setting))
        {
            _settings = _settings with { ClipboardHotkey = setting }; SaveSettings();
            _notice = null;
        }
        else _notice = "该快捷键已被占用或与搜索键冲突，当前保持为 " + _hotkey.ClipboardDisplay;
        RefreshStatus();
        return _notice == null;
    }

    private bool SetSearchHotkey(string setting)
    {
        if (_hotkey!.Set(setting))
        {
            _settings = _settings with { Hotkey = setting }; SaveSettings();
            HotkeyText.Text = "Enter 打开 · " + _hotkey.Display;
            if (_tray != null) _tray.Text = "QBox · " + _hotkey.Display;
            _notice = null;
            _startupWarning = null;
        }
        else _notice = "该快捷键已被占用，当前快捷键保持为 " + _hotkey.Display;
        RefreshStatus();
        return _notice == null;
    }
    private async void ToggleAutoUpdate()
    {
        _settings = _settings with { AutoUpdate = !_settings.AutoUpdate };
        SaveSettings();
        if (!_settings.AutoUpdate)
        {
            ++_watchGeneration;
            _workerWarning = null;
            try { _update?.Cancel(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 无法写入取消标志时，让轮询退出并释放租约，后台仍可检测到主程序已放弃任务。
                _store.Log(error);
                _updateCts?.Cancel();
            }
            RefreshStatus();
            return;
        }
        if (_update?.CancelRequested == true && _updateFinished != null) await _updateFinished.Task;
        if (_settings.AutoUpdate) await UpdateAsync();
    }
    private async void ToggleResultShortcuts() { _settings = _settings with { ResultShortcuts = !_settings.ResultShortcuts }; SaveSettings(); await SearchAsync(); }
    private void OpenDataDirectory()
    {
        try { Directory.CreateDirectory(_options.StateDirectory); using var p = Process.Start(new ProcessStartInfo(_options.StateDirectory) { UseShellExecute = true }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception) { _store.Log(error); _notice = "数据目录无法打开：" + error.Message; RefreshStatus(); }
    }
}

/// <summary>导航项选中状态：由当前工作台页面驱动模板中的选中配色与左侧竖线。</summary>
public static class NavItem
{
    public static readonly DependencyProperty IsSelectedProperty = DependencyProperty.RegisterAttached(
        "IsSelected", typeof(bool), typeof(NavItem), new PropertyMetadata(false));

    public static bool GetIsSelected(DependencyObject item) => (bool)item.GetValue(IsSelectedProperty);
    public static void SetIsSelected(DependencyObject item, bool value) => item.SetValue(IsSelectedProperty, value);
}
