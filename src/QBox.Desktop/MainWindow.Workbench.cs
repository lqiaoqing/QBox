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
using QBox.Desktop.Capture;

namespace QBox.Desktop;

public partial class MainWindow
{
    private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(36, 102, 209));
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(116, 129, 152));
    private Action? _cancelActiveHotkeyCapture;
    private Action? _capturePageRefresh;
    private string _clipboardFilter = "全部";
    private string _clipboardSearch = "", _clipboardSelected = "";
    private readonly string[] _clipboardItems = ["项目会议纪要 · 明天上午 10 点", "图片 · 产品草图.png", "文件 · 工作计划.docx", "已置顶 · 常用地址"];

    private void OnNavigate(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string page }) SetPage(page);
    }

    private void SetPage(string page)
    {
        _hotkeyCaptureHandler = null;
        if (_capture != null && _capturePageRefresh != null)
        {
            _capture.PinsChanged -= _capturePageRefresh;
            _capture.HistoryChanged -= _capturePageRefresh;
            _capturePageRefresh = null;
        }
        if (ToolHost.Content is ClipboardWorkbenchView previousClipboardView)
            previousClipboardView.Detach();
        _previewOpen = false;
        var previousPage = _page;
        _page = page;
        if (_chrome.Kind == QBox.Core.Search.SearchChromeKind.Full) _lastPage = page;
        UpdateNavigation();
        if (page == "Search")
        {
            ToolHost.Content = null;
            if (IsVisible && _loaded && previousPage != "Search" && _chrome.Kind == QBox.Core.Search.SearchChromeKind.Full) _ = SearchAsync();
        }
        else
        {
            _inputVersion = _queries.Cancel();
            _icons.CancelPending();
            _searching = _silentRefresh = false;
            ToolHost.Content = page == "Settings" ? BuildSettings() : BuildToolPage(page);
        }
        ApplyChrome();
        if (page == "Search" && IsVisible) FocusQueryBox();
    }

    private void ToggleClipboard()
    {
        if (_quitting || _clipboard == null) return;
        _clipboardQuick ??= new ClipboardQuickWindow(_clipboard, ExpandClipboardToWorkbench, SaveClipboardQuickPosition);
        if (_clipboardQuick.IsVisible)
        {
            _clipboardQuick.Hide();
            return;
        }
        _clipboardQuick.ShowAtTarget(_settings.ClipboardQuickLeft, _settings.ClipboardQuickTop);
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

    private void SaveClipboardQuickPosition(double left, double top)
    {
        _settings = _settings with { ClipboardQuickLeft = left, ClipboardQuickTop = top };
        SaveSettings();
    }

    private void StartCapture()
    {
        if (_quitting || _capture == null) return;
        _capture.StartCapture();
    }

    private async void StartCaptureFromWorkbench(int historyIndex = -1)
    {
        if (_quitting || _capture == null) return;
        Hide();
        await Task.Delay(180);
        if (!_quitting) _capture.StartCapture(historyIndex);
    }

    private void OpenTranslateWithText(string text)
    {
        if (_quitting) return;
        _translationText = text;
        var wasVisible = IsVisible;
        if (!wasVisible) { _chrome.ShowFromHidden(); Show(); }
        _chrome.TryExpandToFull();
        SetPage("Translate");
        ApplyChromeAfterKindChange();
        if (!wasVisible) PlaceWindow(true);
        WindowState = WindowState.Normal;
        ActivateWindow();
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
            var label = page switch { "Search" => "⌕  搜索", "Clipboard" => "▤  剪贴板", "Capture" => "▣  截图与贴图", "Desktop" => "▦  桌面整理", "Translate" => "文  翻译", _ => "⚙  设置" };
            button.Content = compact ? label[..1] : label;
            button.ToolTip = label[3..];
            button.Background = page == _page ? new SolidColorBrush(Color.FromRgb(221, 233, 253)) : Brushes.Transparent;
            button.Foreground = page == _page ? Accent : new SolidColorBrush(Color.FromRgb(70, 85, 107));
            button.FontWeight = page == _page ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private static TextBlock Text(string text, double size = 14, Brush? color = null) => new()
    { Text = text, FontSize = size, Foreground = color ?? Brushes.Black, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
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
                });
        }
        if (page == "Capture" && _capture != null)
            return BuildRealCapturePage();
        var p = Page(page switch { "Clipboard" => "剪贴板", "Capture" => "截图与贴图", "Desktop" => "桌面整理", _ => "翻译" });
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
        else if (page == "Desktop")
        {
            p.Children.Add(Text("规则与整理结果仅作用于以下样例，不会读取或移动桌面文件。", 14, Muted));
            p.Children.Add(Text("整理规则", 17));
            p.Children.Add(Text("文档 → 文档文件夹    图片 → 图片文件夹    其他 → 待分类", 14, Muted));
            var result = Text("整理前：报告.docx    草图.png    备忘.txt", 14);
            p.Children.Add(result);
            p.Children.Add(Button("预览样例整理", (_, _) => result.Text = "整理后：文档 / 报告.docx、备忘.txt    图片 / 草图.png"));
        }
        else
        {
            p.Children.Add(Text("输入示例文字，查看翻译界面。不会连接翻译服务。", 14, Muted));
            var open = Button("查看快捷面板", (_, _) => OpenPreview("Translate")); _previewReturn = open; p.Children.Add(open);
            AddTranslation(p);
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
        var thumbnail = new Border { Width = 110, Height = 70, Background = new SolidColorBrush(Color.FromRgb(207, 224, 247)), Child = new TextBlock { Text = "▧  图片示例", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Accent }, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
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

    private void AddTranslation(Panel p)
    {
        p.Children.Add(Text("原文", 15));
        var input = new TextBox { Text = _translationText, AcceptsReturn = true, MinHeight = 70, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        input.TextChanged += (_, _) => _translationText = input.Text;
        p.Children.Add(input); p.Children.Add(Text("译文 · 示例", 15));
        p.Children.Add(Text("你好，欢迎使用 QBox。", 18, Accent));
        p.Children.Add(Button("复制译文（演示）", (_, _) => { }));
    }

    private void OpenPreview(string page)
    {
        _previewOpen = true;
        var p = Page(page switch { "Clipboard" => "剪贴板快捷面板", "Capture" => "截图流程", _ => "翻译快捷面板" });
        p.Children.Add(Button("取消", (_, _) => ClosePreview()));
        if (page == "Clipboard") AddClipboard(p, true);
        else if (page == "Translate") { AddTranslation(p); p.Children.Add(Button("展开到工作台", (_, _) => SetPage("Translate"))); }
        else AddCapture(p);
        var surface = new Border { Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(206, 215, 230)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Child = Scroll(p), MaxWidth = page == "Capture" ? 680 : 520, MaxHeight = 520, Margin = new Thickness(20), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        ToolHost.Content = surface;
    }

    private void AddCapture(Panel p)
    {
        p.Children.Add(Text("在示例区域拖动选择范围。", 14, Muted));
        var canvas = new Canvas { MaxWidth = 450, Height = 220, Background = new SolidColorBrush(Color.FromRgb(228, 235, 245)), HorizontalAlignment = HorizontalAlignment.Stretch, ClipToBounds = true };
        var selection = new Rectangle { Stroke = Accent, StrokeThickness = 2, Fill = new SolidColorBrush(Color.FromArgb(35, 36, 102, 209)), Visibility = Visibility.Collapsed };
        var toolbar = new Border { Background = Brushes.White, BorderBrush = Accent, BorderThickness = new Thickness(1), Padding = new Thickness(6), Child = new TextBlock { Text = "标注   复制   保存   贴图   OCR", Foreground = Accent }, Visibility = Visibility.Collapsed };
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
        p.Children.Add(Button("示例 OCR → 翻译", (_, _) => { _translationText = "示例识别文字"; SetPage("Translate"); }));
    }

    private void ClosePreview()
    {
        _previewOpen = false;
        ToolHost.Content = BuildToolPage(_page);
        _previewReturn?.Focus();
    }

    private UIElement BuildSettings()
    {
        var p = new StackPanel { Margin = new Thickness(28, 20, 28, 24) };
        p.Children.Add(Text("设置", 24));

        // 一、文件搜索设置
        p.Children.Add(Text("文件搜索", 17));
        p.Children.Add(Text("搜索唤起键", 14, Muted));
        var searchPresets = new[]
        {
            new KeyValuePair<string, string>("DoubleCtrl", "双击 Ctrl"),
            new KeyValuePair<string, string>("Ctrl+Alt+Space", "Ctrl + Alt + 空格"),
            new KeyValuePair<string, string>("Ctrl+Shift+Space", "Ctrl + Shift + 空格"),
            new KeyValuePair<string, string>("Ctrl+Space", "Ctrl + 空格")
        };
        p.Children.Add(BuildHotkeySelector(
            searchPresets,
            _hotkey?.Setting ?? _settings.Hotkey,
            HotkeyRegistration.FormatSearchDisplay,
            SetSearchHotkey,
            () => _hotkey?.Setting ?? _settings.Hotkey,
            () => _hotkey?.Display ?? HotkeyRegistration.FormatSearchDisplay(_settings.Hotkey)));

        var result = new CheckBox { Content = "启用 Alt+1～9 结果快捷键", IsChecked = _settings.ResultShortcuts, Margin = new Thickness(0, 4, 0, 10) };
        result.Click += (_, _) => ToggleResultShortcuts(); p.Children.Add(result);
        var realtime = new CheckBox { Content = "启动时实时更新索引", IsChecked = _settings.AutoUpdate, Margin = new Thickness(0, 0, 0, 10) };
        realtime.Click += (_, _) => ToggleAutoUpdate(); p.Children.Add(realtime);
        p.Children.Add(Text("索引目录：" + _indexDirectory, 13, Muted));

        var indexActions = new WrapPanel { Margin = new Thickness(0, 0, 0, 18) };
        indexActions.Children.Add(Button("选择索引目录…", async (_, _) => { await ChooseIndexDirectoryAsync(); SetPage("Settings"); }));
        indexActions.Children.Add(Button("更新索引", async (_, _) => { await UpdateAsync(); if (_page == "Settings") SetPage("Settings"); }));
        var cancelUpdateBtn = Button("取消索引更新", (_, _) => _update?.Cancel());
        cancelUpdateBtn.IsEnabled = _update != null;
        indexActions.Children.Add(cancelUpdateBtn);
        indexActions.Children.Add(Button("重新载入索引 (Ctrl+R)", async (_, _) => await ReloadAsync()));
        p.Children.Add(indexActions);

        // 二、剪贴板设置
        p.Children.Add(Text("剪贴板", 17));
        p.Children.Add(Text("剪贴板唤起键", 14, Muted));
        var clipPresets = new[]
        {
            new KeyValuePair<string, string>("Ctrl+Oem3", "Ctrl + `（默认）"),
            new KeyValuePair<string, string>("Ctrl+Shift+V", "Ctrl + Shift + V"),
            new KeyValuePair<string, string>("Alt+Oem3", "Alt + `"),
            new KeyValuePair<string, string>("", "已禁用")
        };
        p.Children.Add(BuildHotkeySelector(
            clipPresets,
            _hotkey?.ClipboardSetting ?? _settings.ClipboardHotkey,
            HotkeyRegistration.FormatClipboardDisplay,
            SetClipboardHotkey,
            () => _hotkey?.ClipboardSetting ?? _settings.ClipboardHotkey,
            () => _hotkey?.ClipboardDisplay ?? HotkeyRegistration.FormatClipboardDisplay(_settings.ClipboardHotkey)));

        var retentionPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 18) };
        var maxCombo = new ComboBox { Width = 110, Margin = new Thickness(0, 0, 12, 0), ItemsSource = new[] { 100, 200, 500, 1000, 2000 }, SelectedItem = _settings.ClipboardMaxEntries };
        var daysCombo = new ComboBox { Width = 110, ItemsSource = new[] { 7, 14, 30, 90, 365 }, SelectedItem = _settings.ClipboardRetentionDays };
        maxCombo.SelectionChanged += (_, _) =>
        {
            if (maxCombo.SelectedItem is int max)
            {
                _settings = _settings with { ClipboardMaxEntries = max };
                SaveSettings();
                _clipboard?.UpdatePolicy(_settings.ClipboardMaxEntries, _settings.ClipboardRetentionDays);
            }
        };
        daysCombo.SelectionChanged += (_, _) =>
        {
            if (daysCombo.SelectedItem is int days)
            {
                _settings = _settings with { ClipboardRetentionDays = days };
                SaveSettings();
                _clipboard?.UpdatePolicy(_settings.ClipboardMaxEntries, _settings.ClipboardRetentionDays);
            }
        };
        retentionPanel.Children.Add(new TextBlock { Text = "最大保留条数：", VerticalAlignment = VerticalAlignment.Center, Foreground = Muted });
        retentionPanel.Children.Add(maxCombo);
        retentionPanel.Children.Add(new TextBlock { Text = "保留天数：", VerticalAlignment = VerticalAlignment.Center, Foreground = Muted, Margin = new Thickness(8, 0, 0, 0) });
        retentionPanel.Children.Add(daysCombo);
        retentionPanel.Margin = new Thickness(0, 4, 0, 10);
        p.Children.Add(retentionPanel);

        var backupMessage = Text("单文件 .qboxclip 包含文本、图片与置顶状态；导入将按哈希无损合并，不覆盖已有记录。", 12, Muted);
        var backupActions = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        async Task ExportAsync(bool pinnedOnly)
        {
            if (_clipboard == null) return;
            var picker = new Microsoft.Win32.SaveFileDialog
            {
                Title = pinnedOnly ? "仅导出已置顶剪贴板数据" : "导出剪贴板数据",
                Filter = "QBox 剪贴板备份 (*.qboxclip)|*.qboxclip|ZIP 归档 (*.zip)|*.zip",
                DefaultExt = ".qboxclip",
                FileName = $"{(pinnedOnly ? "QBox-Clipboard-Pinned" : "QBox-Clipboard")}-{DateTime.Now:yyyyMMdd-HHmm}.qboxclip"
            };
            if (picker.ShowDialog(this) != true) return;
            try
            {
                var result = await _clipboard.ExportArchiveAsync(picker.FileName, pinnedOnly);
                backupMessage.Foreground = Accent;
                backupMessage.Text = $"已导出 {result.TotalCount} 条记录（含 {result.PinnedCount} 条置顶）到 {System.IO.Path.GetFileName(picker.FileName)}";
            }
            catch (Exception error)
            {
                _store.Log(error);
                backupMessage.Foreground = new SolidColorBrush(Color.FromRgb(184, 66, 66));
                backupMessage.Text = "导出失败：" + error.Message;
            }
        }
        async Task ImportAsync()
        {
            if (_clipboard == null) return;
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = "导入剪贴板数据（合并到当前历史）",
                Filter = "QBox 剪贴板备份 (*.qboxclip;*.zip)|*.qboxclip;*.zip"
            };
            if (picker.ShowDialog(this) != true) return;
            try
            {
                var result = await _clipboard.ImportArchiveAsync(picker.FileName);
                backupMessage.Foreground = Accent;
                backupMessage.Text = $"导入完成：新增 {result.AddedCount} 条，合并 {result.MergedCount} 条（当前共 {result.TotalCount} 条）";
            }
            catch (Exception error)
            {
                _store.Log(error);
                backupMessage.Foreground = new SolidColorBrush(Color.FromRgb(184, 66, 66));
                backupMessage.Text = "导入失败：" + error.Message;
            }
        }
        backupActions.Children.Add(Button("导出剪贴板数据…", async (_, _) => await ExportAsync(pinnedOnly: false)));
        backupActions.Children.Add(Button("仅导出已置顶…", async (_, _) => await ExportAsync(pinnedOnly: true)));
        backupActions.Children.Add(Button("导入剪贴板数据…", async (_, _) => await ImportAsync()));
        p.Children.Add(backupActions);
        backupMessage.Margin = new Thickness(0, 0, 0, 18);
        p.Children.Add(backupMessage);

        // 三、截图与贴图设置
        p.Children.Add(Text("截图与贴图", 17));
        p.Children.Add(Text("截图唤起键", 14, Muted));
        var capturePresets = new[]
        {
            new KeyValuePair<string, string>("Ctrl+D1", "Ctrl + 1（默认）"),
            new KeyValuePair<string, string>("F1", "F1"),
            new KeyValuePair<string, string>("Ctrl+Alt+A", "Ctrl + Alt + A"),
            new KeyValuePair<string, string>("", "已禁用")
        };
        p.Children.Add(BuildHotkeySelector(
            capturePresets,
            _hotkey?.CaptureSetting ?? _settings.CaptureHotkey,
            HotkeyRegistration.FormatClipboardDisplay,
            SetCaptureHotkey,
            () => _hotkey?.CaptureSetting ?? _settings.CaptureHotkey,
            () => _hotkey?.CaptureDisplay ?? HotkeyRegistration.FormatClipboardDisplay(_settings.CaptureHotkey)));

        p.Children.Add(Text("贴图剪贴板图片键", 14, Muted));
        var pinPresets = new[]
        {
            new KeyValuePair<string, string>("Ctrl+Shift+D1", "Ctrl + Shift + 1（默认）"),
            new KeyValuePair<string, string>("F3", "F3"),
            new KeyValuePair<string, string>("", "已禁用")
        };
        p.Children.Add(BuildHotkeySelector(
            pinPresets,
            _hotkey?.PinClipboardSetting ?? _settings.PinClipboardHotkey,
            HotkeyRegistration.FormatClipboardDisplay,
            SetPinClipboardHotkey,
            () => _hotkey?.PinClipboardSetting ?? _settings.PinClipboardHotkey,
            () => _hotkey?.PinClipboardDisplay ?? HotkeyRegistration.FormatClipboardDisplay(_settings.PinClipboardHotkey)));

        var defaultSaveDir = string.IsNullOrWhiteSpace(_settings.CaptureSaveDirectory)
            ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "QBox")
            : _settings.CaptureSaveDirectory;
        var saveDirText = Text("默认保存目录：" + defaultSaveDir, 13, Muted);
        p.Children.Add(saveDirText);
        var saveDirActions = new WrapPanel { Margin = new Thickness(0, 0, 0, 18) };
        saveDirActions.Children.Add(Button("选择保存目录…", (_, _) => ChooseCaptureSaveDirectory(saveDirText)));
        p.Children.Add(saveDirActions);

        // 四、通用与数据
        p.Children.Add(Text("通用与数据", 17));
        var generalActions = new WrapPanel { Margin = new Thickness(0, 0, 0, 18) };
        generalActions.Children.Add(Button("打开数据目录", (_, _) => OpenDataDirectory()));
        generalActions.Children.Add(Button("退出 QBox", (_, _) => Quit()));
        p.Children.Add(generalActions);

        // 五、其他模块（未启用）
        p.Children.Add(Text("其他模块快捷键 · 未启用", 16));
        p.Children.Add(Text("翻译   Ctrl + 2\n桌面整理   暂无默认", 14, Muted));
        return Scroll(p);
    }

    private UIElement BuildRealCapturePage()
    {
        var capture = _capture!;
        var p = new StackPanel { Margin = new Thickness(28, 22, 28, 28) };

        // 顶部概览与主操作卡片
        var heroCard = new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(20, 16, 20, 16),
            Margin = new Thickness(0, 0, 0, 18)
        };
        var heroStack = new StackPanel();
        var heroInfo = new StackPanel();
        var titleRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        titleRow.Children.Add(new TextBlock { Text = "截图与贴图", FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42)), VerticalAlignment = VerticalAlignment.Center });
        var statsBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(239, 246, 255)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(12, 2, 0, 2),
            VerticalAlignment = VerticalAlignment.Center
        };
        var statsText = new TextBlock { FontSize = 12, Foreground = Accent, FontWeight = FontWeights.Medium };
        statsBadge.Child = statsText;
        titleRow.Children.Add(statsBadge);
        heroInfo.Children.Add(titleRow);
        heroInfo.Children.Add(new TextBlock
        {
            Text = $"截图热键：{HotkeyRegistration.FormatClipboardDisplay(_settings.CaptureHotkey)}   ·   剪贴板贴图：{HotkeyRegistration.FormatClipboardDisplay(_settings.PinClipboardHotkey)}   ·   支持智能元素吸附、离线 OCR 排版与桌面贴图收纳",
            FontSize = 12.5,
            Foreground = Muted,
            TextWrapping = TextWrapping.Wrap
        });
        heroStack.Children.Add(heroInfo);

        var heroActions = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 12, 0, 0) };
        var startBtn = new Button
        {
            Content = "开始截图",
            Background = Accent,
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(16, 8, 16, 8),
            Margin = new Thickness(0, 0, 8, 0),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand
        };
        startBtn.Click += (_, _) => StartCaptureFromWorkbench();
        heroActions.Children.Add(startBtn);

        var feedbackText = Text("", 12, Accent);
        feedbackText.Visibility = Visibility.Collapsed;
        feedbackText.Margin = new Thickness(0, 0, 0, 12);

        heroActions.Children.Add(Button("贴图剪贴板", (_, _) =>
        {
            if (_capture?.PinFromClipboard() == true)
            {
                feedbackText.Visibility = Visibility.Collapsed;
            }
            else
            {
                feedbackText.Foreground = new SolidColorBrush(Color.FromRgb(184, 66, 66));
                feedbackText.Text = "剪贴板或历史记录中暂无可贴图的图片。";
                feedbackText.Visibility = Visibility.Visible;
            }
        }));
        heroActions.Children.Add(Button("收纳全部贴图", (_, _) => capture.CollapseAllPins()));
        heroActions.Children.Add(Button("关闭全部贴图", (_, _) => capture.CloseAllPins()));
        heroActions.Children.Add(Button("保存目录", (_, _) =>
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
        }));
        var enhancedOcrCheck = new CheckBox
        {
            Content = "启用高精度 OCR 引擎 (RapidOCR v4)",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 4, 8, 4),
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(51, 65, 85))
        };
        var installOcr = new Button
        {
            Content = "安装高精度 OCR",
            Foreground = Accent,
            Margin = new Thickness(0, 4, 8, 8),
            Focusable = true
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
                feedbackText.Foreground = Accent;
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
        heroActions.Children.Add(enhancedOcrCheck);
        heroActions.Children.Add(installOcr);
        heroActions.Children.Add(Button("模型目录", (_, _) => RapidOcrBridge.OpenModelsDirectory()));
        heroStack.Children.Add(heroActions);
        heroCard.Child = heroStack;
        p.Children.Add(heroCard);
        p.Children.Add(feedbackText);

        // 一、当前桌面贴图
        var pinsHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        pinsHeader.Children.Add(new TextBlock { Text = "当前桌面贴图", FontSize = 15.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)), VerticalAlignment = VerticalAlignment.Center });
        pinsHeader.Children.Add(new TextBlock { Text = "（可在贴图上按 M 或点击右上角图标收纳至桌面右侧边缘）", FontSize = 12, Foreground = Muted, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        p.Children.Add(pinsHeader);

        var pinsHost = new WrapPanel { Margin = new Thickness(0, 0, 0, 16) };
        var emptyPins = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(18, 14, 18, 14),
            Margin = new Thickness(0, 0, 0, 16),
            Child = new TextBlock
            {
                Text = "当前桌面上没有活动的贴图浮窗。截图时按 Ctrl+T（悬停或锁定选区均可）即可将图片原位贴在桌面上。",
                FontSize = 13,
                Foreground = Muted
            }
        };
        p.Children.Add(emptyPins);
        p.Children.Add(pinsHost);

        // 二、最近截图历史
        var historyHeader = new Grid { Margin = new Thickness(0, 2, 0, 8) };
        historyHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        historyHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var histTitleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        histTitleStack.Children.Add(new TextBlock { Text = "最近截图历史", FontSize = 15.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)), VerticalAlignment = VerticalAlignment.Center });
        histTitleStack.Children.Add(new TextBlock { Text = "（截图中按 , / . 回溯完整画面）", FontSize = 12, Foreground = Muted, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        historyHeader.Children.Add(histTitleStack);
        var clearHistBtn = Button("清空历史", (_, _) => capture.ClearHistory());
        Grid.SetColumn(clearHistBtn, 1);
        historyHeader.Children.Add(clearHistBtn);
        p.Children.Add(historyHeader);

        var historyHost = new WrapPanel { Margin = new Thickness(0, 0, 0, 16) };
        var emptyHistory = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(18, 14, 18, 14),
            Margin = new Thickness(0, 0, 0, 16),
            Child = new TextBlock
            {
                Text = "暂无历史截图记录。每次完成复制、贴图、保存或 Shift+C 识字后会自动保存在此。",
                FontSize = 13,
                Foreground = Muted
            }
        };
        p.Children.Add(emptyHistory);
        p.Children.Add(historyHost);

        // 三、快捷键速览卡片网格
        p.Children.Add(new TextBlock { Text = "常用快捷键速览", FontSize = 15.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Margin = new Thickness(0, 2, 0, 8) });
        var shortcutCard = new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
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
            var row = new StackPanel { Orientation = Orientation.Horizontal, Width = 340, Margin = new Thickness(0, 0, 16, 8) };
            var keyCap = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(241, 245, 249)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(0, 0, 8, 0),
                MinWidth = 98
            };
            keyCap.Child = new TextBlock { Text = key, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)), TextAlignment = TextAlignment.Center };
            row.Children.Add(keyCap);
            row.Children.Add(new TextBlock { Text = desc, FontSize = 12, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center });
            shortcutGrid.Children.Add(row);
        }
        shortcutCard.Child = shortcutGrid;
        p.Children.Add(shortcutCard);

        Button MakeMiniAction(string text, RoutedEventHandler handler, bool primary = false)
        {
            var b = new Button
            {
                Content = text,
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(0, 0, 6, 6),
                FontSize = 12,
                Cursor = Cursors.Hand,
                Background = primary ? new SolidColorBrush(Color.FromRgb(239, 246, 255)) : new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                Foreground = primary ? Accent : new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                BorderBrush = new SolidColorBrush(primary ? Color.FromRgb(191, 219, 254) : Color.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1)
            };
            b.Click += handler;
            return b;
        }

        void UpdateStatsBadge()
        {
            statsText.Text = $"{capture.ActivePins.Count} 个桌面贴图 · {capture.HistoryStore.Entries.Count} 条历史记录";
        }

        void RefreshPinsOnly()
        {
            pinsHost.Children.Clear();
            var active = capture.ActivePins;
            UpdateStatsBadge();

            emptyPins.Visibility = active.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var pin in active)
            {
                var card = new Border
                {
                    Background = Brushes.White,
                    BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(12),
                    Margin = new Thickness(0, 0, 12, 12),
                    Width = 246
                };
                var box = new StackPanel();
                var previewBox = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(241, 245, 249)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Height = 108,
                    Padding = new Thickness(6),
                    Margin = new Thickness(0, 0, 0, 8),
                    Child = new Image { Source = pin.SourceBitmap, Stretch = Stretch.Uniform }
                };
                box.Children.Add(previewBox);
                box.Children.Add(new TextBlock { Text = pin.SummaryText, FontSize = 12, Foreground = Muted, Margin = new Thickness(0, 0, 0, 8) });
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
            UpdateStatsBadge();
            emptyHistory.Visibility = histories.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            clearHistBtn.IsEnabled = histories.Count > 0;
            for (var i = 0; i < histories.Count; i++)
            {
                var idx = i;
                var entry = histories[i];
                // 列表缩略图仅按 320px 宽度解码，避免把 10 张 4K 原图全部加载进托管堆导致内存飙升
                var thumbBmp = capture.LoadHistoryCropBitmap(entry, decodePixelWidth: 320);
                var card = new Border
                {
                    Background = Brushes.White,
                    BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(12),
                    Margin = new Thickness(0, 0, 12, 12),
                    Width = 266
                };
                var box = new StackPanel();
                if (thumbBmp != null)
                {
                    box.Children.Add(new Border
                    {
                        Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                        BorderBrush = new SolidColorBrush(Color.FromRgb(241, 245, 249)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(7),
                        Height = 112,
                        Padding = new Thickness(6),
                        Margin = new Thickness(0, 0, 0, 8),
                        Child = new Image { Source = thumbBmp, Stretch = Stretch.Uniform }
                    });
                }
                box.Children.Add(new TextBlock
                {
                    Text = $"{entry.Selection.Width} × {entry.Selection.Height} px  ·  {entry.CapturedAt:MM-dd HH:mm:ss}",
                    FontSize = 12,
                    Foreground = Muted,
                    Margin = new Thickness(0, 0, 0, 8)
                });
                var actionsWrap = new WrapPanel();
                actionsWrap.Children.Add(MakeMiniAction("复制", (_, _) =>
                {
                    var fullBmp = capture.LoadHistoryCropBitmap(entry);
                    if (fullBmp == null) return;
                    capture.CopyBitmap(fullBmp);
                    feedbackText.Foreground = Accent;
                    feedbackText.Text = "已复制该历史截图到剪贴板。";
                    feedbackText.Visibility = Visibility.Visible;
                }));
                actionsWrap.Children.Add(MakeMiniAction("贴图", (_, _) =>
                {
                    var fullBmp = capture.LoadHistoryCropBitmap(entry);
                    if (fullBmp == null) return;
                    var work = SystemParameters.WorkArea;
                    capture.CreatePin(fullBmp, work.Left + 80, work.Top + 80);
                }));
                actionsWrap.Children.Add(MakeMiniAction("OCR 排版", (_, _) =>
                {
                    var fullBmp = capture.LoadHistoryCropBitmap(entry);
                    if (fullBmp == null) return;
                    capture.OpenOcrWorkbench(fullBmp, null, autoCopyWhenReady: true);
                }, primary: true));
                actionsWrap.Children.Add(MakeMiniAction("重截", (_, _) => StartCaptureFromWorkbench(idx)));
                actionsWrap.Children.Add(MakeMiniAction("删除", (_, _) => capture.DeleteHistoryEntry(entry.Id)));
                box.Children.Add(actionsWrap);
                card.Child = box;
                historyHost.Children.Add(card);
            }
        }

        _capturePageRefresh = () => Dispatcher.BeginInvoke(RefreshPinsOnly);
        Action historyRefresh = () => Dispatcher.BeginInvoke(RefreshHistoryOnly);
        capture.PinsChanged += _capturePageRefresh;
        capture.HistoryChanged += historyRefresh;
        RefreshPinsOnly();
        RefreshHistoryOnly();
        return Scroll(p);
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
        targetLabel.Text = "默认保存目录：" + picker.FolderName;
    }

    private UIElement BuildHotkeySelector(
        KeyValuePair<string, string>[] presets,
        string initialSetting,
        Func<string, string> formatDisplay,
        Func<string, bool> apply,
        Func<string> getCurrentSetting,
        Func<string> getCurrentDisplay)
    {
        var container = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        var combo = new ComboBox { DisplayMemberPath = "Value", SelectedValuePath = "Key", Width = 200, VerticalContentAlignment = VerticalAlignment.Center };
        var captureBtn = new Button { Content = "录入自定义…", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(10, 0, 0, 0), Cursor = Cursors.Hand };
        var message = Text("当前：" + getCurrentDisplay(), 12, Muted);
        message.Margin = new Thickness(0);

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
            message.Foreground = new SolidColorBrush(Color.FromRgb(184, 66, 66));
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
            StopCapture(cancelled: false);
            if (apply(setting))
            {
                RebuildItems(setting);
                message.Foreground = Muted;
                message.Text = "已生效：" + getCurrentDisplay();
            }
            else
            {
                message.Foreground = new SolidColorBrush(Color.FromRgb(184, 66, 66));
                message.Text = _notice ?? "该快捷键已被占用或冲突";
                RebuildItems(getCurrentSetting());
            }
        }

        void StopCapture(bool cancelled = false)
        {
            if (!capturing) return;
            capturing = false;
            if (ReferenceEquals(_hotkeyCaptureHandler, (Action<System.Windows.Input.KeyEventArgs>)OnWindowCapturedKey))
                _hotkeyCaptureHandler = null;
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
            _cancelActiveHotkeyCapture = () => StopCapture(cancelled: true);
            _hotkeyCaptureHandler = OnWindowCapturedKey;
            capturing = true;
            InputMethod.SetIsInputMethodEnabled(captureBtn, false);
            captureBtn.Content = "请按组合键 (Esc 取消)…";
            captureBtn.Background = new SolidColorBrush(Color.FromRgb(221, 233, 253));
            captureBtn.Foreground = Accent;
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
    private void ToggleAutoUpdate() { _settings = _settings with { AutoUpdate = !_settings.AutoUpdate }; SaveSettings(); if (!_settings.AutoUpdate) _update?.Cancel(); else _ = UpdateAsync(); }
    private async void ToggleResultShortcuts() { _settings = _settings with { ResultShortcuts = !_settings.ResultShortcuts }; SaveSettings(); await SearchAsync(); }
    private void OpenDataDirectory()
    {
        try { Directory.CreateDirectory(_options.StateDirectory); using var p = Process.Start(new ProcessStartInfo(_options.StateDirectory) { UseShellExecute = true }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception) { _store.Log(error); _notice = "数据目录无法打开：" + error.Message; RefreshStatus(); }
    }
}
