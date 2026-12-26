using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using QBox.Core.Input;
using QBox.Core.Backup;
using QBox.Core.Storage;
using QBox.Core.Updates;

namespace QBox.Desktop;

public partial class MainWindow
{
    private enum SettingsCategory { General, Search, Clipboard, Capture, Desktop, Translation, Notes }

    private static readonly Version InstalledProductVersion = new(typeof(MainWindow).Assembly.GetName().Version!.ToString(3));
    private SettingsCategory _settingsCategory;
    private ProductUpdateInfo? _productUpdate;
    private Task<ProductUpdateInfo?>? _productUpdateCheck;
    private bool _productUpdateRunning;
    private string _productUpdateStatus = "";
    private ProductUpdatePhase _productUpdatePhase;
    private int _productUpdatePercent;
    private Action? _refreshProductUpdateControls;
    private Action? _refreshProductUpdateMenu;
    private Action<SettingsCategory, string>? _navigateSettingsGroup;
    private Action? _refreshHotkeyOverview;

    internal void OpenDesktopSettings()
    {
        _settingsCategory = SettingsCategory.Desktop;
        SetPage("Settings");
    }

    private UIElement BuildSettings()
    {
        _refreshProductUpdateControls = null;
        var page = new DockPanel { Margin = new Thickness(24, 16, 24, 12) };
        page.Resources[typeof(Button)] = FindResource("WarmButton");
        page.Resources[typeof(ComboBox)] = FindResource("WarmComboBox");
        page.Resources[typeof(TextBox)] = FindResource("WarmSettingsTextBox");
        page.Resources[typeof(PasswordBox)] = FindResource("WarmSettingsPasswordBox");
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        var titleRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 6) };
        var searchBoxWrap = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var settingsSearchBox = new TextBox
        {
            Width = 220,
            FontSize = 12.5,
            Padding = new Thickness(8, 4, 8, 4),
            ToolTip = "搜索设置项（仅匹配标签与别名，不读取密钥或正文）"
        };
        AutomationProperties.SetName(settingsSearchBox, "搜索设置项");
        var clearSearchBtn = Button("×", (_, _) => { settingsSearchBox.Text = ""; settingsSearchBox.Focus(); });
        clearSearchBtn.Padding = new Thickness(6, 2, 6, 2);
        clearSearchBtn.Margin = new Thickness(4, 0, 0, 0);
        clearSearchBtn.Visibility = Visibility.Collapsed;
        clearSearchBtn.ToolTip = "清空搜索 (Esc)";
        searchBoxWrap.Children.Add(settingsSearchBox);
        searchBoxWrap.Children.Add(clearSearchBtn);
        DockPanel.SetDock(searchBoxWrap, Dock.Right);
        titleRow.Children.Add(searchBoxWrap);

        var title = Text("设置", 24, (Brush)FindResource("WarmInk"));
        title.FontWeight = FontWeights.SemiBold;
        titleRow.Children.Add(title);
        header.Children.Add(titleRow);

        var searchResultsBorder = new Border
        {
            Visibility = Visibility.Collapsed,
            Background = (Brush)FindResource("WarmSurface"),
            BorderBrush = (Brush)FindResource("WarmBorder"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(6)
        };
        var searchResultsList = new StackPanel();
        searchResultsBorder.Child = searchResultsList;
        header.Children.Add(searchResultsBorder);

        var tabs = new WrapPanel();
        header.Children.Add(new Border
        {
            BorderBrush = (Brush)FindResource("WarmBorder"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = tabs
        });
        DockPanel.SetDock(header, Dock.Top);
        page.Children.Add(header);
        var content = Scroll(new StackPanel());
        page.Children.Add(content);

        var categories = new (SettingsCategory Category, string Label, Action<Panel> Build)[]
        {
            (SettingsCategory.General, "通用", AddGeneralSettings),
            (SettingsCategory.Search, "搜索", AddSearchSettings),
            (SettingsCategory.Clipboard, "剪贴板", AddClipboardSettings),
            (SettingsCategory.Capture, "截图与贴图", AddCaptureSettings),
            (SettingsCategory.Translation, "翻译", AddTranslationSettings),
            (SettingsCategory.Notes, "速记", AddNotesSettings),
            (SettingsCategory.Desktop, "桌面整理", AddDesktopSettings)
        };
        // 同一次打开设置时保留已编辑但尚未保存的内容，切换分类只更换显示区域。
        var sections = new Dictionary<SettingsCategory, Panel>();
        var tabButtons = new Dictionary<SettingsCategory, RadioButton>();

        void Select(SettingsCategory category, Action<Panel> build)
        {
            if (category != _settingsCategory)
            {
                _cancelActiveHotkeyCapture?.Invoke();
                _cancelActiveHotkeyCapture = null;
            }
            _settingsCategory = category;
            if (!sections.TryGetValue(category, out var section))
            {
                section = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
                build(section);
                sections.Add(category, section);
            }
            if (!ReferenceEquals(content.Content, section))
            {
                content.Content = section;
                content.ScrollToTop();
                if (category == SettingsCategory.General) _refreshHotkeyOverview?.Invoke();
            }
        }

        foreach (var (category, label, build) in categories)
        {
            var button = new RadioButton { Content = label, Style = (Style)FindResource("WarmSettingsTab") };
            AutomationProperties.SetName(button, label);
            button.Checked += (_, _) => Select(category, build);
            tabs.Children.Add(button);
            tabButtons[category] = button;
            button.IsChecked = category == _settingsCategory;
        }

        // 仅索引设置项标题、分类与别名，不读取任何密钥或用户正文。
        var searchIndex = new (SettingsCategory Category, string CategoryLabel, string GroupKey, string Title, string Aliases)[]
        {
            (SettingsCategory.General, "通用", "general.appearance", "主题", "外观 深色 浅色 朱砂白 跟随系统"),
            (SettingsCategory.General, "通用", "general.radial", "快捷轮盘", "轮盘 手势 长按 Ctrl 右键 菜单"),
            (SettingsCategory.General, "通用", "general.hotkeys", "快捷键总览与冲突排查", "热键 快捷键 冲突 注册 恢复默认"),
            (SettingsCategory.General, "通用", "general.storage", "存储空间统计", "存储 空间 占用 统计 日志"),
            (SettingsCategory.General, "通用", "general.backup", "统一备份与校验", "统一备份 备份 校验"),
            (SettingsCategory.General, "通用", "general.data", "登录 Windows 时启动 QBox", "开机启动 自启 数据目录 退出"),
            (SettingsCategory.General, "通用", "general.about", "检查更新", "版本 更新 升级"),
            (SettingsCategory.Search, "搜索", "search.hotkeys", "搜索唤起热键", "热键 快捷键 双击 Ctrl 搜索"),
            (SettingsCategory.Search, "搜索", "search.dialogjump", "文件对话框快速跳转", "对话框 跳转 Ctrl+G 打开 另存为"),
            (SettingsCategory.Search, "搜索", "search.index", "搜索结果快捷键与索引", "索引 排序 预览 路径"),
            (SettingsCategory.Search, "搜索", "search.editor", "编辑器定位", "编辑器 vscode 行号 路径定位"),
            (SettingsCategory.Clipboard, "剪贴板", "clipboard.hotkeys", "剪贴板热键", "热键 快捷键 剪贴板 历史"),
            (SettingsCategory.Clipboard, "剪贴板", "clipboard.retention", "最大保留条数与保留天数", "历史 容量 保留 图片期限 清理"),
            (SettingsCategory.Clipboard, "剪贴板", "clipboard.privacy", "隐私与排除应用", "隐私 暂停 排除应用 密码"),
            (SettingsCategory.Clipboard, "剪贴板", "clipboard.backup", "导入与导出剪贴板数据", "备份 恢复 导入 导出 qboxclip"),
            (SettingsCategory.Capture, "截图与贴图", "capture.hotkeys", "截图与贴图热键", "热键 快捷键 截图 贴图 Shift+C"),
            (SettingsCategory.Capture, "截图与贴图", "capture.save", "截图保存目录", "保存 目录 OCR 识字"),
            (SettingsCategory.Capture, "截图与贴图", "capture.history", "截图历史保留条数", "截图历史 历史 保留条数"),
            (SettingsCategory.Translation, "翻译", "translation.hotkeys", "划词翻译热键", "热键 快捷键 划词 翻译"),
            (SettingsCategory.Translation, "翻译", "translation.engines", "主引擎与对比引擎", "翻译 离线 在线 DeepL Bing"),
            (SettingsCategory.Notes, "速记", "notes.sync", "速记与坚果云同步", "同步 坚果云 速记 笔记 热键 备份 恢复 云端"),
            (SettingsCategory.Desktop, "桌面整理", "desktop.hotkeys", "整理快捷键", "热键 快捷键 桌面整理 格子 桌面助手")
        };

        Border? activeHighlightBorder = null;
        Brush? activeHighlightOldBrush = null;
        Thickness activeHighlightOldThickness = default;
        System.Windows.Threading.DispatcherTimer? activeHighlightTimer = null;

        void ClearActiveHighlight()
        {
            activeHighlightTimer?.Stop();
            activeHighlightTimer = null;
            if (activeHighlightBorder != null)
            {
                activeHighlightBorder.BorderBrush = activeHighlightOldBrush;
                activeHighlightBorder.BorderThickness = activeHighlightOldThickness;
                activeHighlightBorder = null;
            }
        }

        void HighlightGroup(Panel section, string groupKey)
        {
            foreach (var child in section.Children)
            {
                if (child is not Border border || border.Child is not StackPanel group || group.Children.Count == 0) continue;
                if (string.Equals(border.Tag as string, groupKey, StringComparison.Ordinal))
                {
                    ClearActiveHighlight();
                    border.BringIntoView();
                    activeHighlightBorder = border;
                    activeHighlightOldBrush = border.BorderBrush;
                    activeHighlightOldThickness = border.BorderThickness;
                    border.BorderBrush = Accent;
                    border.BorderThickness = new Thickness(2);
                    var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
                    activeHighlightTimer = timer;
                    timer.Tick += (_, _) =>
                    {
                        if (ReferenceEquals(activeHighlightTimer, timer))
                            ClearActiveHighlight();
                        else
                            timer.Stop();
                    };
                    timer.Start();
                    return;
                }
            }
        }

        void UpdateSettingsSearch()
        {
            var q = settingsSearchBox.Text.Trim();
            clearSearchBtn.Visibility = q.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            searchResultsList.Children.Clear();
            if (q.Length == 0)
            {
                searchResultsBorder.Visibility = Visibility.Collapsed;
                return;
            }
            var matcher = new QBox.Core.Matching.FuzzyMatcher().Prepare(q);
            var matches = searchIndex
                .Where(item =>
                    item.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    item.GroupKey.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    item.Aliases.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    matcher.Score(item.Title + " " + item.Aliases) > 0)
                .Take(8)
                .ToArray();
            if (matches.Length == 0)
            {
                searchResultsList.Children.Add(Text("未找到匹配的设置项", 12, Muted));
            }
            else
            {
                foreach (var match in matches)
                {
                    var captured = match;
                    var itemBtn = new Button
                    {
                        Content = $"{captured.CategoryLabel} · {captured.Title}",
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(0, 1, 0, 1),
                        Padding = new Thickness(8, 4, 8, 4)
                    };
                    itemBtn.Click += (_, _) =>
                    {
                        if (tabButtons.TryGetValue(captured.Category, out var tab))
                            tab.IsChecked = true;
                        if (sections.TryGetValue(captured.Category, out var section))
                            Dispatcher.BeginInvoke(() => HighlightGroup(section, captured.GroupKey));
                        searchResultsBorder.Visibility = Visibility.Collapsed;
                    };
                    searchResultsList.Children.Add(itemBtn);
                }
            }
            searchResultsBorder.Visibility = Visibility.Visible;
        }

        _navigateSettingsGroup = (category, groupKey) =>
        {
            if (tabButtons.TryGetValue(category, out var tab))
                tab.IsChecked = true;
            if (sections.TryGetValue(category, out var section))
                Dispatcher.BeginInvoke(() => HighlightGroup(section, groupKey));
        };
        settingsSearchBox.TextChanged += (_, _) => UpdateSettingsSearch();
        settingsSearchBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape && settingsSearchBox.Text.Length > 0)
            {
                e.Handled = true;
                settingsSearchBox.Text = "";
            }
        };
        return page;
    }

    internal StackPanel AddSettingsGroup(Panel page, string heading, FrameworkElement? summary = null, string? groupKey = null)
    {
        var group = new StackPanel();
        var title = Text(heading, 15, (Brush)FindResource("WarmInk"));
        title.FontWeight = FontWeights.SemiBold;
        title.Padding = new Thickness(14, 9, 14, 9);
        title.Margin = new Thickness(0);
        var header = new DockPanel();
        if (summary != null)
        {
            summary.Margin = new Thickness(0, 0, 14, 0);
            DockPanel.SetDock(summary, Dock.Right);
            header.Children.Add(summary);
        }
        header.Children.Add(title);
        group.Children.Add(new Border
        {
            Background = (Brush)FindResource("WarmShell"),
            CornerRadius = new CornerRadius(9, 9, 0, 0),
            Child = header
        });
        page.Children.Add(new Border
        {
            Tag = groupKey ?? heading,
            Child = group,
            Background = (Brush)FindResource("WarmSurface"),
            BorderBrush = (Brush)FindResource("WarmBorder"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 0, 12)
        });
        return group;
    }

    internal Border AddSettingsRow(Panel group, string title, FrameworkElement control, string? detail = null,
        Action<TextBlock>? detailSink = null)
    {
        var row = new Grid { MinHeight = 42, Margin = new Thickness(14, 5, 14, 5) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        label.Children.Add(new TextBlock
        {
            Text = title,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("WarmInk")
        });
        if (detail != null)
        {
            var detailText = new TextBlock
            {
                Text = detail, TextWrapping = TextWrapping.Wrap, FontSize = 11,
                Foreground = (Brush)FindResource("WarmMuted"), Margin = new Thickness(0, 3, 0, 0)
            };
            label.Children.Add(detailText);
            detailSink?.Invoke(detailText);
        }
        row.Children.Add(label);
        control.HorizontalAlignment = HorizontalAlignment.Right;
        control.VerticalAlignment = VerticalAlignment.Center;
        // 操作按钮已有可朗读的内容，只有缺少标签的输入控件才借用行标题。
        if (control is Control and not System.Windows.Controls.Button && string.IsNullOrEmpty(AutomationProperties.GetName(control)))
            AutomationProperties.SetName(control, title);
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        var container = new Border
        {
            BorderBrush = (Brush)FindResource("WarmBorder"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = row
        };
        group.Children.Add(container);
        return container;
    }

    private TextBlock SettingsValue(string value) => new()
    {
        Text = value,
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Right,
        Foreground = (Brush)FindResource("WarmMuted")
    };

    internal CheckBox SettingsSwitch(bool value) => new()
    {
        IsChecked = value,
        Style = (Style)FindResource("WarmSettingsSwitch")
    };

    private void AddGeneralSettings(Panel page)
    {
        var appearance = AddSettingsGroup(page, "外观", groupKey: "general.appearance");
        var options = new WrapPanel { Orientation = Orientation.Horizontal };
        var choices = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderBrush = (Brush)FindResource("WarmBorder"),
            BorderThickness = new Thickness(1),
            Background = (Brush)FindResource("WarmShell"),
            Padding = new Thickness(2),
            Child = options
        };
        foreach (var (mode, name) in new[]
                 {
                     (QBoxTheme.FollowSystem, "跟随系统"), (QBoxTheme.Light, "朱砂白"), (QBoxTheme.Dark, "深色")
                 })
        {
            var choice = new RadioButton
            {
                Content = name,
                IsChecked = QBoxTheme.Normalize(_settings.Appearance) == mode,
                Style = (Style)FindResource("WarmThemeChoice")
            };
            choice.Checked += (_, _) =>
            {
                if (Application.Current is App app) app.ChangeAppearance(mode);
                _settings = _settings with { Appearance = mode };
                SaveSettings();
            };
            options.Children.Add(choice);
        }
        AddSettingsRow(appearance, "主题", choices, "切换后立即生效");

        AddRadialMenuSettings(page);

        var hkGroup = AddSettingsGroup(page, "快捷键总览与冲突排查", groupKey: "general.hotkeys");
        var hkList = new StackPanel { Margin = new Thickness(14, 4, 14, 8) };
        void RenderHotkeyOverview()
        {
            hkList.Children.Clear();
            var entries = _hotkey?.GetOverview(_settings) ?? [];
            foreach (var entry in entries)
            {
                var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var actionText = Text(entry.Action, 12.5, (Brush)FindResource("WarmInk"));
                var bindingText = Text(entry.Binding, 12.5, entry.Enabled ? (Brush)FindResource("WarmInk") : Muted);
                var scopeText = Text(entry.Scope, 12, Muted);
                var statusBrush = entry.HasConflict
                    ? (Brush)FindResource("WarmDanger")
                    : entry.Registered
                        ? Accent
                        : Muted;
                var statusText = Text(entry.StatusDetail, 12, statusBrush);
                statusText.TextWrapping = TextWrapping.Wrap;

                Grid.SetColumn(actionText, 0);
                Grid.SetColumn(bindingText, 1);
                Grid.SetColumn(scopeText, 2);
                Grid.SetColumn(statusText, 3);
                row.Children.Add(actionText);
                row.Children.Add(bindingText);
                row.Children.Add(scopeText);
                row.Children.Add(statusText);
                (SettingsCategory, string)? jumpTarget = entry.Action switch
                {
                    var a when a.Contains("搜索唤起") => (SettingsCategory.Search, "search.hotkeys"),
                    var a when a.Contains("剪贴板历史") => (SettingsCategory.Clipboard, "clipboard.hotkeys"),
                    var a when a.Contains("屏幕截图") || a.Contains("剪贴板贴图") => (SettingsCategory.Capture, "capture.hotkeys"),
                    var a when a.Contains("划词翻译") => (SettingsCategory.Translation, "translation.hotkeys"),
                    var a when a.Contains("速记窗口") => (SettingsCategory.Notes, "notes.sync"),
                    var a when a.Contains("桌面整理") => (SettingsCategory.Desktop, "desktop.hotkeys"),
                    var a when a.Contains("快捷轮盘") => (SettingsCategory.General, "general.radial"),
                    var a when a.Contains("文件对话框") => (SettingsCategory.Search, "search.dialogjump"),
                    _ => null
                };
                if (jumpTarget is { } jt)
                {
                    var jumpBtn = Button("前往设置", (_, _) => _navigateSettingsGroup?.Invoke(jt.Item1, jt.Item2));
                    jumpBtn.FontSize = 11;
                    jumpBtn.Padding = new Thickness(7, 2, 7, 2);
                    jumpBtn.Margin = new Thickness(8, 0, 0, 0);
                    Grid.SetColumn(jumpBtn, 4);
                    row.Children.Add(jumpBtn);
                }
                hkList.Children.Add(row);
            }
        }
        _refreshHotkeyOverview = RenderHotkeyOverview;
        RenderHotkeyOverview();
        var hkActions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        hkActions.Children.Add(Button("刷新状态", (_, _) => RenderHotkeyOverview()));
        hkActions.Children.Add(Button("恢复默认热键", (_, _) =>
        {
            _hotkey?.Set(DesktopDefaults.Hotkey);
            _hotkey?.SetClipboard(DesktopDefaults.ClipboardHotkey);
            _hotkey?.SetCapture(DesktopDefaults.CaptureHotkey);
            _hotkey?.SetPinClipboard(DesktopDefaults.PinClipboardHotkey);
            _hotkey?.SetTranslate(DesktopDefaults.TranslateHotkey);
            _hotkey?.SetNotes(DesktopDefaults.NotesHotkey);
            if (_hotkey != null)
            {
                _settings = _settings with
                {
                    Hotkey = _hotkey.Setting,
                    ClipboardHotkey = _hotkey.ClipboardSetting,
                    CaptureHotkey = _hotkey.CaptureSetting,
                    PinClipboardHotkey = _hotkey.PinClipboardSetting,
                    TranslateHotkey = _hotkey.TranslateSetting,
                    NotesHotkey = _hotkey.NotesSetting
                };
                SaveSettings();
            }
            RenderHotkeyOverview();
        }));
        AddSettingsRow(hkGroup, "操作", hkActions, "仅重置可配置全局热键，注册失败时保留旧绑定");
        hkGroup.Children.Add(hkList);

        var p = AddSettingsGroup(page, "通用与数据", groupKey: "general.data");
        var startup = SettingsSwitch(DesktopOrganization.StartsWithWindows);
        var startupStatus = SettingsValue("");
        startupStatus.SetResourceReference(TextBlock.ForegroundProperty, "WarmDanger");
        startupStatus.Visibility = Visibility.Collapsed;
        startup.Click += (_, _) =>
        {
            var error = DesktopOrganization.SetStartup(startup.IsChecked == true);
            startup.IsChecked = DesktopOrganization.StartsWithWindows;
            startupStatus.Text = error ?? "";
            startupStatus.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        };
        var startupControl = new StackPanel();
        startup.HorizontalAlignment = HorizontalAlignment.Right;
        startupControl.Children.Add(startup);
        startupControl.Children.Add(startupStatus);
        AutomationProperties.SetName(startup, "登录 Windows 时启动 QBox");
        AddSettingsRow(p, "登录 Windows 时启动 QBox", startupControl, "登录后在托盘运行");
        AddSettingsRow(p, "应用数据", Button("打开数据目录", (_, _) => OpenDataDirectory()));
        AddSettingsRow(p, "应用", Button("退出 QBox", (_, _) => Quit()));
        var desktopMenu = new WrapPanel();
        var menuToggle = SettingsSwitch(DesktopOrganization.ContextMenuEnabled);
        var repairMenu = Button("更新程序路径", (_, _) => DesktopOrganization.SyncDesktopMenu());
        repairMenu.IsEnabled = DesktopOrganization.ContextMenuAvailable;
        menuToggle.Click += (_, _) =>
        {
            DesktopOrganization.SetContextMenu(menuToggle.IsChecked == true);
            menuToggle.IsChecked = DesktopOrganization.ContextMenuEnabled;
            repairMenu.IsEnabled = DesktopOrganization.ContextMenuAvailable;
        };
        desktopMenu.Children.Add(menuToggle);
        desktopMenu.Children.Add(repairMenu);
        AddSettingsRow(p, "关闭整理后仍显示桌面右键入口", desktopMenu, "未整理时点击「QBox 桌面整理」即可一键整理。Windows 11 可在「显示更多选项」中找到");

        // 直接读取构建版本，保留预览版后缀并隐藏 Git 构建元数据。
        var assembly = typeof(MainWindow).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        AddStorageUsageSettings(page);
        AddUnifiedBackupSettings(page);

        var about = AddSettingsGroup(page, "关于 QBox", groupKey: "general.about");
        var introduction = new TextBlock
        {
            Text = "QBox 是 Windows 桌面工具箱。双击 Ctrl 搜索文件和应用，也能找回剪贴板内容、截图识字、翻译和整理桌面。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12, 10, 12, 12)
        };
        introduction.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        about.Children.Add(introduction);
        AddSettingsRow(about, "版本", SettingsValue(version?.Split('+', 2)[0] ?? assembly.GetName().Version?.ToString() ?? "未知"));
        var help = new WrapPanel();
        help.Children.Add(Button("使用说明", (_, _) =>
            OpenProductLink("https://github.com/lqiaoqing/QBox#readme")));
        help.Children.Add(Button("反馈问题", (_, _) =>
            OpenProductLink("https://github.com/lqiaoqing/QBox/issues")));
        AddSettingsRow(about, "帮助与反馈", help);
        AddProductUpdateRow(about);
    }

    private static string RadialTriggerDetail(string? controlKey) =>
        RadialMenuItems.NormalizeControlKey(controlKey) == RadialMenuItems.ControlCtrlOrRightMouse
            ? "单独长按 Ctrl 或鼠标右键均可打开快捷轮盘。组合操作不会触发轮盘。"
            : "Ctrl 两侧同时按下不触发；长按右键不改变普通右键单击、拖动与菜单";


    private StorageScanPaths BuildStorageScanPaths()
    {
        var stateDir = _options.StateDirectory;
        var notesDir = _notes?.StorageDirectory ?? Path.Combine(stateDir, "notes");
        return new StorageScanPaths(
            Path.Combine(stateDir, "clipboard"),
            Path.Combine(stateDir, "capture-history"),
            notesDir,
            Path.Combine(stateDir, "desktop-organization.json"),
            _indexDirectory,
            Directory.Exists(Path.Combine(stateDir, "logs")) ? Path.Combine(stateDir, "logs") : (File.Exists(Path.Combine(stateDir, "errors.log")) ? Path.Combine(stateDir, "errors.log") : Path.Combine(stateDir, "logs")));
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.00} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.00} GB";
    }

    private void AddStorageUsageSettings(Panel page)
    {
        var group = AddSettingsGroup(page, "存储空间统计", groupKey: "general.storage");
        var listPanel = new StackPanel { Margin = new Thickness(14, 4, 14, 8) };
        var statusText = Text("点击「统计占用」查看各模块空间占用（仅只读统计，不删除任何用户或未知文件）。", 12, Muted);
        statusText.TextWrapping = TextWrapping.Wrap;
        statusText.Margin = new Thickness(14, 4, 14, 8);
        CancellationTokenSource? scanCts = null;

        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var scanBtn = Button("统计占用", (_, _) => { });
        var cancelBtn = Button("取消", (_, _) => { });
        cancelBtn.IsEnabled = false;

        async Task RunScanAsync()
        {
            scanCts?.Cancel();
            scanCts?.Dispose();
            var cts = new CancellationTokenSource();
            scanCts = cts;
            scanBtn.IsEnabled = false;
            cancelBtn.IsEnabled = true;
            statusText.Foreground = Muted;
            statusText.Text = "正在统计存储占用…";
            try
            {
                var paths = BuildStorageScanPaths();
                var reports = await Task.Run(() => StorageUsageAnalyzer.Analyze(paths, cts.Token), cts.Token);

                listPanel.Children.Clear();
                foreach (var r in reports)
                {
                    var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
                    var sizeStr = r.SizeUnknown
                        ? "未知"
                        : $"{FormatBytes(r.Bytes)}（{r.FileCount} 个文件）";
                    var sizeText = Text(sizeStr, 12, r.SizeUnknown ? (Brush)FindResource("WarmDanger") : (Brush)FindResource("WarmInk"));
                    DockPanel.SetDock(sizeText, Dock.Right);
                    row.Children.Add(sizeText);
                    var left = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
                    left.Children.Add(Text(r.Name, 12.5, (Brush)FindResource("WarmInk")));
                    var meta = string.IsNullOrWhiteSpace(r.Note) ? r.Path : $"{r.Path} · {r.Note}";
                    var metaText = Text(meta, 11, Muted);
                    metaText.TextTrimming = TextTrimming.CharacterEllipsis;
                    left.Children.Add(metaText);
                    row.Children.Add(left);
                    listPanel.Children.Add(row);
                }

                var measuredAt = reports.Count > 0 ? reports[0].MeasuredAtUtc.ToLocalTime().ToString("HH:mm:ss") : "";
                var totalBytes = reports.Where(r => !r.SizeUnknown).Sum(r => r.Bytes);
                statusText.Foreground = Accent;
                statusText.Text = $"统计时间 {measuredAt}：已知模块合计 {FormatBytes(totalBytes)}。";
            }
            catch (OperationCanceledException)
            {
                statusText.Foreground = Muted;
                statusText.Text = "已取消统计。";
            }
            catch (Exception error)
            {
                _store.Log(error);
                statusText.Foreground = (Brush)FindResource("WarmDanger");
                statusText.Text = "统计失败：" + error.Message;
            }
            finally
            {
                if (ReferenceEquals(scanCts, cts))
                {
                    scanBtn.IsEnabled = true;
                    cancelBtn.IsEnabled = false;
                }
            }
        }

        scanBtn.Click += async (_, _) => await RunScanAsync();
        cancelBtn.Click += (_, _) => scanCts?.Cancel();

        actions.Children.Add(scanBtn);
        actions.Children.Add(cancelBtn);
        AddSettingsRow(group, "空间占用统计", actions, "只读统计各模块目录；已移除手动旧日志清理入口以减少误删风险");
        group.Children.Add(listPanel);
        group.Children.Add(statusText);
    }

    private void AddUnifiedBackupSettings(Panel page)
    {
        var group = AddSettingsGroup(page, "统一备份与校验", groupKey: "general.backup");
        var chkSettings = new CheckBox { Content = "可移植设置", IsChecked = true, Margin = new Thickness(0, 0, 12, 0) };
        var chkClipboard = new CheckBox { Content = "剪贴板历史", IsChecked = true, Margin = new Thickness(0, 0, 12, 0) };
        var chkLayout = new CheckBox { Content = "桌面布局", IsChecked = true, Margin = new Thickness(0, 0, 12, 0) };
        var chkCapture = new CheckBox { Content = "截图历史（可选）", IsChecked = false, Margin = new Thickness(0, 0, 12, 0) };
        var chkNotes = new CheckBox
        {
            Content = "速记本地快照（当前版暂停导出，避免包含历史残留）",
            IsChecked = false,
            IsEnabled = false
        };
        var modulesPanel = new WrapPanel { Margin = new Thickness(14, 6, 14, 6) };
        modulesPanel.Children.Add(chkSettings);
        modulesPanel.Children.Add(chkClipboard);
        modulesPanel.Children.Add(chkLayout);
        modulesPanel.Children.Add(chkCapture);
        modulesPanel.Children.Add(chkNotes);

        var statusText = Text("当前版本暂停统一恢复入口，仅支持只读导出与文件校验。导出默认排除 API Key、联网授权、排除应用、保留期、设备身份、搜索索引和日志。", 12, Muted);
        statusText.TextWrapping = TextWrapping.Wrap;
        statusText.Margin = new Thickness(14, 4, 14, 8);

        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(Button("导出统一备份…", async (_, _) =>
        {
            var picker = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出 QBox 统一备份",
                Filter = "QBox 统一备份 (*.qboxbak)|*.qboxbak|ZIP 归档 (*.zip)|*.zip",
                DefaultExt = ".qboxbak",
                FileName = $"QBox-Backup-{DateTime.Now:yyyyMMdd-HHmm}.qboxbak"
            };
            if (picker.ShowDialog(this) != true) return;
            statusText.Foreground = Muted;
            statusText.Text = "正在导出只读快照并校验 SHA-256…";
            try
            {
                var paths = BuildStorageScanPaths();
                Dictionary<string, JsonElement>? rawSettings = null;
                if (chkSettings.IsChecked == true)
                {
                    var settingsFile = Path.Combine(_options.StateDirectory, "settings.json");
                    if (File.Exists(settingsFile))
                        rawSettings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllBytes(settingsFile));
                }
                var req = new UnifiedBackupExportRequest(
                    SourceVersion: InstalledProductVersion.ToString(3),
                    ClipboardDir: chkClipboard.IsChecked == true ? paths.ClipboardDir : null,
                    DesktopLayoutPath: chkLayout.IsChecked == true ? paths.DesktopLayoutPath : null,
                    PortableSettings: rawSettings,
                    IncludeCaptureHistory: chkCapture.IsChecked == true,
                    CaptureHistoryDir: paths.CaptureHistoryDir,
                    IncludeNotesLocal: false,
                    NotesLocalDir: null);
                if (chkSettings.IsChecked == true && rawSettings == null)
                {
                    statusText.Foreground = (Brush)FindResource("WarmDanger");
                    statusText.Text = "导出已中止：所选「可移植设置」文件不存在，原备份未改动。";
                    return;
                }
                if (chkClipboard.IsChecked == true && _clipboard is { } clip)
                {
                    await clip.DrainPendingCapturesAsync();
                    var saveResult = clip.FlushSave();
                    if (saveResult.Status != ClipboardSaveStatus.Committed)
                    {
                        statusText.Foreground = (Brush)FindResource("WarmDanger");
                        statusText.Text = $"导出已中止：{saveResult.ErrorMessage ?? "剪贴板待写数据未提交"}（原备份未改动）。";
                        return;
                    }
                }
                var manifest = await Task.Run(() => UnifiedBackupCenter.ExportBackup(picker.FileName, req));
                statusText.Foreground = Accent;
                var missingModules = new List<string>();
                if (chkSettings.IsChecked == true && rawSettings == null) missingModules.Add("可移植设置");
                if (chkClipboard.IsChecked == true && !Directory.Exists(paths.ClipboardDir)) missingModules.Add("剪贴板历史");
                if (chkLayout.IsChecked == true && !File.Exists(paths.DesktopLayoutPath)) missingModules.Add("桌面布局");
                if (chkCapture.IsChecked == true && !Directory.Exists(paths.CaptureHistoryDir)) missingModules.Add("截图历史");
                statusText.Text = missingModules.Count > 0
                    ? $"已导出 {manifest.Modules.Length} 个模块到 {Path.GetFileName(picker.FileName)}（跳过不存在模块：{string.Join("、", missingModules)}）。"
                    : $"已导出 {manifest.Modules.Length} 个模块到 {Path.GetFileName(picker.FileName)}（已通过 SHA-256 校验）。";
            }
            catch (Exception error)
            {
                _store.Log(error);
                statusText.Foreground = (Brush)FindResource("WarmDanger");
                statusText.Text = "导出失败：" + error.Message;
            }
        }));
        actions.Children.Add(Button("校验备份…", async (_, _) =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = "校验 QBox 统一备份包（只读，不恢复数据）",
                Filter = "QBox 统一备份 (*.qboxbak;*.zip)|*.qboxbak;*.zip"
            };
            if (picker.ShowDialog(this) != true) return;
            var verify = await Task.Run(() => UnifiedBackupCenter.VerifyBackup(picker.FileName));
            if (!verify.Valid || verify.Manifest == null)
            {
                statusText.Foreground = (Brush)FindResource("WarmDanger");
                statusText.Text = "备份校验失败：" + verify.ErrorMessage;
                return;
            }
            var modSummary = string.Join("、", verify.Manifest.Modules.Select(m => $"{m.ModuleId}({m.RecordCount})"));
            statusText.Foreground = Accent;
            statusText.Text = $"文件校验通过，未恢复任何数据。包含 {verify.Manifest.Modules.Length} 个模块：{modSummary}。如需恢复请使用剪贴板/布局/速记各自原生入口。";
        }));

        AddSettingsRow(group, "只读导出与校验", actions, "统一恢复已在当前版本暂停，避免覆盖本机策略或合并丢条");
        group.Children.Add(modulesPanel);
        group.Children.Add(statusText);
    }

    private void AddRadialMenuSettings(Panel page)
    {
        var group = AddSettingsGroup(page, "快捷轮盘", groupKey: "general.radial");
        // 右键接管因钩子异常或丢失抬起而暂停时，在此分组持续提示本次运行的降级状态。
        _radialPauseNote = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(14, 0, 14, 8)
        };
        _radialPauseNote.SetResourceReference(TextBlock.ForegroundProperty, "WarmDanger");
        group.Children.Add(_radialPauseNote);
        UpdateRadialPauseNote();
        var radialHint = new TextBlock
        {
            Text = "长按 Ctrl 可打开快捷轮盘，不影响原有双击 Ctrl 搜索。选择右键唤起时，允许一定范围内的自然移动。桌面、文件管理器和浏览器优先保留原有拖动与手势操作。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(14, 0, 14, 8)
        };
        radialHint.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        group.Children.Add(radialHint);
        var enabled = SettingsSwitch(_settings.RadialMenuEnabled);
        enabled.Click += (_, _) =>
        {
            _settings = _settings with { RadialMenuEnabled = enabled.IsChecked == true };
            SaveSettings();
            ApplyRadialMenuSettings();
        };
        AddSettingsRow(group, "启用快捷轮盘", enabled, "长按 Ctrl 或右键达到设定时长，在当前屏幕中央弹出轮盘");

        var keyChoices = new[]
        {
            new KeyValuePair<string, string>(RadialMenuItems.ControlBoth, "左右 Ctrl（默认）"),
            new KeyValuePair<string, string>(RadialMenuItems.ControlLeft, "仅左 Ctrl"),
            new KeyValuePair<string, string>(RadialMenuItems.ControlRight, "仅右 Ctrl"),
            new KeyValuePair<string, string>(RadialMenuItems.ControlRightMouse, "长按右键"),
            new KeyValuePair<string, string>(RadialMenuItems.ControlCtrlOrRightMouse, "Ctrl 或右键")
        };
        var keyCombo = new ComboBox
        {
            Width = 130,
            ItemsSource = keyChoices,
            DisplayMemberPath = "Value",
            SelectedValuePath = "Key",
            SelectedValue = RadialMenuItems.NormalizeControlKey(_settings.RadialMenuControlKey),
            Style = (Style)FindResource("WarmComboBox")
        };
        TextBlock? triggerDetail = null;
        keyCombo.SelectionChanged += (_, _) =>
        {
            if (keyCombo.SelectedValue is not string key) return;
            _settings = _settings with { RadialMenuControlKey = key };
            SaveSettings();
            ApplyRadialMenuSettings();
            if (triggerDetail != null) triggerDetail.Text = RadialTriggerDetail(key);
        };
        AddSettingsRow(group, "触发方式", keyCombo, RadialTriggerDetail(_settings.RadialMenuControlKey),
            detail => triggerDetail = detail);

        var holdChoices = new[]
        {
            new KeyValuePair<int, string>(500, "0.5 秒（默认）"),
            new KeyValuePair<int, string>(800, "0.8 秒"),
            new KeyValuePair<int, string>(1000, "1 秒"),
            new KeyValuePair<int, string>(1500, "1.5 秒"),
            new KeyValuePair<int, string>(2000, "2 秒")
        };
        var holdCombo = new ComboBox
        {
            Width = 130,
            ItemsSource = holdChoices,
            DisplayMemberPath = "Value",
            SelectedValuePath = "Key",
            SelectedValue = RadialMenuItems.NormalizeHoldMilliseconds(_settings.RadialMenuHoldMilliseconds),
            Style = (Style)FindResource("WarmComboBox")
        };
        holdCombo.SelectionChanged += (_, _) =>
        {
            if (holdCombo.SelectedValue is not int hold) return;
            _settings = _settings with { RadialMenuHoldMilliseconds = hold };
            SaveSettings();
            ApplyRadialMenuSettings();
        };
        AddSettingsRow(group, "长按时间", holdCombo, "按住触发键满设定时长后弹出，松开后保留轮盘");

        var animation = SettingsSwitch(_settings.RadialMenuAnimationEnabled);
        animation.Click += (_, _) =>
        {
            _settings = _settings with { RadialMenuAnimationEnabled = animation.IsChecked == true };
            SaveSettings();
        };
        AddSettingsRow(group, "弹出与取消动画", animation, "系统关闭动画效果时自动跳过");

        AddSettingsRow(group, "预览", Button("预览轮盘", (_, _) => ShowRadialMenuPreview()),
            "仅展示当前入口顺序与名称，不执行功能");

        var order = RadialMenuItems.NormalizeOrder(_settings.RadialMenuOrder).ToList();
        var hidden = RadialMenuItems.NormalizeHidden(_settings.RadialMenuHidden).ToList();
        var listPanel = new StackPanel();
        var listHost = new StackPanel();
        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(14, 8, 14, 6) };
        var resetBtn = Button("恢复默认", (_, _) =>
        {
            order = [.. RadialMenuItems.DefaultOrder];
            hidden.Clear();
            SaveRadialEntries();
            RebuildRadialRows();
        });
        resetBtn.FontSize = 12;
        resetBtn.Padding = new Thickness(8, 3, 8, 3);
        DockPanel.SetDock(resetBtn, Dock.Right);
        header.Children.Add(resetBtn);
        var listTitle = new TextBlock
        {
            Text = "入口与顺序（从正上方顺时针排列）",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        listTitle.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        header.Children.Add(listTitle);
        listHost.Children.Add(header);
        listHost.Children.Add(listPanel);
        var hint = new TextBlock
        {
            Text = "至少保留一个外圈入口；隐藏项保留排序位置。圆心固定打开工作台。",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(14, 4, 14, 10)
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        listHost.Children.Add(hint);
        group.Children.Add(new Border
        {
            BorderBrush = (Brush)FindResource("WarmBorder"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = listHost
        });

        void SaveRadialEntries()
        {
            _settings = _settings with { RadialMenuOrder = [.. order], RadialMenuHidden = [.. hidden] };
            SaveSettings();
            ApplyRadialMenuSettings();
        }

        void RebuildRadialRows()
        {
            listPanel.Children.Clear();
            var visibleCount = order.Count(id => !hidden.Contains(id));
            for (var i = 0; i < order.Count; i++)
            {
                var index = i;
                var id = order[i];
                var (name, icon) = RadialMenuVisuals.Describe(id);
                var row = new Grid { MinHeight = 34, Margin = new Thickness(14, 2, 14, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var glyph = new System.Windows.Shapes.Path
                {
                    Data = icon,
                    Width = 17,
                    Height = 17,
                    Stretch = Stretch.Uniform,
                    StrokeThickness = 1.45,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                glyph.SetResourceReference(System.Windows.Shapes.Path.StrokeProperty, "WarmInk");
                row.Children.Add(glyph);
                var label = new TextBlock { Text = name, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
                label.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
                Grid.SetColumn(label, 1);
                row.Children.Add(label);
                var shown = !hidden.Contains(id);
                var isLastVisible = shown && visibleCount <= 1;
                var check = new CheckBox
                {
                    IsChecked = shown,
                    IsEnabled = !isLastVisible,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0),
                    ToolTip = isLastVisible ? "至少保留一个外圈入口" : "在轮盘中显示"
                };
                AutomationProperties.SetName(check, $"显示 {name}");
                check.Click += (_, _) =>
                {
                    if (check.IsChecked == true)
                    {
                        hidden.Remove(id);
                    }
                    else if (!hidden.Contains(id))
                    {
                        hidden.Add(id);
                    }
                    SaveRadialEntries();
                    RebuildRadialRows();
                };
                Grid.SetColumn(check, 2);
                row.Children.Add(check);
                var up = SmallRadialOrderButton("↑", "向前移动", index > 0, () =>
                {
                    (order[index - 1], order[index]) = (order[index], order[index - 1]);
                    SaveRadialEntries();
                    RebuildRadialRows();
                });
                Grid.SetColumn(up, 3);
                row.Children.Add(up);
                var down = SmallRadialOrderButton("↓", "向后移动", index < order.Count - 1, () =>
                {
                    (order[index + 1], order[index]) = (order[index], order[index + 1]);
                    SaveRadialEntries();
                    RebuildRadialRows();
                });
                Grid.SetColumn(down, 4);
                row.Children.Add(down);
                listPanel.Children.Add(new Border
                {
                    BorderBrush = (Brush)FindResource("WarmBorder"),
                    BorderThickness = new Thickness(0, 1, 0, 0),
                    Child = row
                });
            }
        }
        RebuildRadialRows();
    }

    private Button SmallRadialOrderButton(string glyph, string name, bool enabled, Action click)
    {
        var button = new Button
        {
            Content = glyph,
            Width = 26,
            Height = 24,
            Padding = new Thickness(0),
            Margin = new Thickness(2, 0, 0, 0),
            FontSize = 12,
            IsEnabled = enabled,
            ToolTip = name
        };
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    private bool OpenProductLink(string url)
    {
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch (Win32Exception error)
        {
            _store.Log(error);
            return false;
        }
    }

    private void AddProductUpdateRow(Panel about)
    {
        var status = SettingsValue("");
        var action = Button("检查更新", async (_, _) => await RunProductUpdateAsync());
        var notes = Button("更新说明", (_, _) =>
        {
            if (_productUpdate != null) ShowUpdateNotes(_productUpdate, manual: true);
        });
        notes.Margin = new Thickness(0, 4, 0, 8);
        _refreshProductUpdateControls = () =>
        {
            action.IsEnabled = !_productUpdateRunning;
            action.Content = _productUpdate == null ? "检查更新" : "下载并安装";
            notes.Visibility = _productUpdate == null ? Visibility.Collapsed : Visibility.Visible;
            status.Text = _productUpdateStatus;
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        };
        _refreshProductUpdateControls();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(notes);
        buttons.Children.Add(action);
        var controls = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right };
        controls.Children.Add(buttons);
        controls.Children.Add(status);
        AddSettingsRow(about, "产品更新", controls);
    }

    private void AddProductUpdateMenuItems(ContextMenu menu)
    {
        var showCheckStatus = false;
        var check = new MenuItem { Header = "检查更新", StaysOpenOnClick = true };
        check.Click += async (_, _) =>
        {
            showCheckStatus = true;
            await RunProductUpdateAsync(checkOnly: true);
        };
        menu.Items.Add(check);

        var status = Text("", 13);
        status.Margin = new Thickness(0);
        var percent = Text("", 13, Accent);
        percent.Margin = new Thickness(8, 0, 0, 0);
        percent.FontWeight = FontWeights.SemiBold;
        var heading = new DockPanel();
        DockPanel.SetDock(percent, Dock.Right);
        heading.Children.Add(percent);
        heading.Children.Add(status);
        var progress = new ProgressBar
        {
            Height = 4, Margin = new Thickness(0, 8, 0, 0),
            Style = (Style)FindResource("UpdateProgressBar"), IsHitTestVisible = false
        };
        // 两个操作各有独立按钮；点卡片或查看说明都不应误启动下载。
        var notes = Button("更新说明", (_, _) =>
        {
            if (_productUpdate is not { } update) return;
            menu.IsOpen = false;
            ShowUpdateNotes(update, manual: true);
        });
        var action = Button("下载并安装", async (_, _) =>
        {
            if (_productUpdate != null) await RunProductUpdateAsync();
        });
        notes.Style = (Style)FindResource("WarmButton");
        action.Style = (Style)FindResource("WarmPrimaryButton");
        notes.Margin = action.Margin = new Thickness(0);
        notes.Padding = action.Padding = new Thickness(10, 4, 10, 4);
        notes.FontSize = action.FontSize = 12;
        action.HorizontalAlignment = HorizontalAlignment.Right;

        var actions = new Grid { Margin = new Thickness(0, 7, 0, 0) };
        actions.ColumnDefinitions.Add(new ColumnDefinition());
        actions.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(action, 1);
        actions.Children.Add(notes);
        actions.Children.Add(action);
        var content = new StackPanel { Width = 216, Children = { heading, progress, actions } };
        var card = new MenuItem
        {
            StaysOpenOnClick = true, Focusable = false, IsTabStop = false, Header = new Border
            {
                Background = (Brush)FindResource("WarmResult"), CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10), Margin = new Thickness(0, 2, 0, 3), Child = content
            }
        };

        menu.Items.Add(card);

        // 手动检查的反馈只在本次打开菜单时显示，有新版和下载进度仍由共享状态决定。
        menu.Closed += (_, _) =>
        {
            showCheckStatus = false;
            _refreshProductUpdateMenu?.Invoke();
        };
        _refreshProductUpdateMenu = () =>
        {
            var downloading = _productUpdatePhase == ProductUpdatePhase.Downloading;
            var retry = _productUpdatePhase == ProductUpdatePhase.Retry;
            var canDownload = !_productUpdateRunning && _productUpdate != null;
            check.IsEnabled = !_productUpdateRunning;
            notes.Visibility = _productUpdate != null ? Visibility.Visible : Visibility.Collapsed;
            action.IsEnabled = canDownload;
            var showStatus = _productUpdate != null || (showCheckStatus && _productUpdateStatus.Length != 0);
            card.Visibility = showStatus ? Visibility.Visible : Visibility.Collapsed;
            status.Text = _productUpdatePhase switch
            {
                ProductUpdatePhase.Available => $"有新版本 {_productUpdate!.Version}",
                ProductUpdatePhase.Downloading => $"正在下载 {_productUpdate!.Version}",
                ProductUpdatePhase.Idle when !showCheckStatus && _productUpdate != null => $"有新版本 {_productUpdate.Version}",
                _ => _productUpdateStatus
            };
            percent.Text = $"{_productUpdatePercent}%";
            percent.Visibility = progress.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
            progress.Value = _productUpdatePercent;
            action.Content = retry ? "重试" : "下载并安装";
            action.Visibility = canDownload ? Visibility.Visible : Visibility.Collapsed;
            actions.Visibility = notes.Visibility;
            AutomationProperties.SetName(card, downloading ? $"{status.Text} {percent.Text}" : status.Text);
        };
        _refreshProductUpdateMenu();
    }

    private async Task MonitorProductUpdatesAsync(CancellationToken cancellation)
    {
        try
        {
            // 启动后先让索引和界面完成初始化。后续检查与窗口显示状态无关。
            await Task.Delay(TimeSpan.FromSeconds(30), cancellation);
            while (true)
            {
                if (!_productUpdateRunning)
                {
                    try { ApplyBackgroundProductUpdate(await CheckForProductUpdateAsync(cancellation)); }
                    catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException) { }
                }
                await Task.Delay(TimeSpan.FromHours(6), cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private async Task<ProductUpdateInfo?> CheckForProductUpdateAsync(CancellationToken cancellation)
    {
        // 手动检查与后台检查共用进行中的请求，下载仍由用户确认后发起。
        var check = _productUpdateCheck ??= ProductUpdates.CheckAsync(cancellation);
        try { return await check; }
        finally { if (ReferenceEquals(_productUpdateCheck, check)) _productUpdateCheck = null; }
    }

    private void ApplyBackgroundProductUpdate(ProductUpdateInfo? latest)
    {
        if (_quitting || _productUpdateRunning) return;
        if (latest == null || latest.Version <= InstalledProductVersion)
        {
            if (_productUpdate == null) return;
            _productUpdate = null;
            ReportProductUpdate("");
            HandleBackgroundUpdatePrompt(null);
            return;
        }

        var changed = _productUpdate?.Version != latest.Version;
        _productUpdate = latest;
        if (changed) ReportProductUpdate(ProductUpdateAvailableStatus(latest), ProductUpdatePhase.Available);
        HandleBackgroundUpdatePrompt(latest);
    }

    private static string ProductUpdateAvailableStatus(ProductUpdateInfo update) =>
        $"发现新版 {update.Version}。安装成功后会重新打开 QBox。";

    private void ReportProductUpdate(string text, ProductUpdatePhase phase = ProductUpdatePhase.Idle, int percent = 0)
    {
        _productUpdateStatus = text;
        _productUpdatePhase = phase;
        _productUpdatePercent = percent;
        RefreshProductUpdateControls();
        _updateNotesWindow?.Refresh();
    }

    private void RefreshProductUpdateControls()
    {
        _refreshProductUpdateControls?.Invoke();
        _refreshProductUpdateMenu?.Invoke();
        var downloading = _productUpdatePhase == ProductUpdatePhase.Downloading;
        var showDot = _productUpdate != null && !downloading && _productUpdatePhase != ProductUpdatePhase.Installing;
        MenuUpdateDot.Visibility = showDot ? Visibility.Visible : Visibility.Collapsed;
        MenuUpdateProgress.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        MenuUpdateProgress.Value = _productUpdatePercent;
        var description = (showDot || downloading) && _productUpdateStatus.Length != 0 ?
            $"全局菜单 · {_productUpdateStatus}" : "全局菜单";
        MenuButton.ToolTip = description;
        AutomationProperties.SetName(MenuButton, description);
    }

    private async Task RunProductUpdateAsync(bool checkOnly = false)
    {
        if (_productUpdateRunning || _quitting) return;
        _productUpdateRunning = true;
        var update = checkOnly ? null : _productUpdate;
        var cancellation = _lifetime.Token;
        var installerStarted = false;
        try
        {
            if (update == null)
            {
                ReportProductUpdate("正在检查更新…");
                var latest = await CheckForProductUpdateAsync(cancellation);
                _productUpdate = latest != null && latest.Version > InstalledProductVersion ? latest : null;
                ReportProductUpdate(latest == null ? "暂无可校验的正式安装包。" : _productUpdate == null ? "当前已是最新版。" :
                    ProductUpdateAvailableStatus(_productUpdate),
                    _productUpdate == null ? ProductUpdatePhase.Idle : ProductUpdatePhase.Available);
                // 用户主动检查发现新版本时打开或激活更新说明弹窗，同一版本可手动重新打开。
                if (_productUpdate != null) ShowUpdateNotes(_productUpdate, manual: true);
            }
            else
            {
                ReportProductUpdate($"正在下载 {update.Version}… 0%", ProductUpdatePhase.Downloading);
                // 顶栏、菜单和设置共用进度，菜单收起后下载继续。
                var progress = new Progress<int>(percent =>
                {
                    if (_productUpdateRunning && !installerStarted && ReferenceEquals(_productUpdate, update))
                        ReportProductUpdate($"正在下载 {update.Version}… {percent}%", ProductUpdatePhase.Downloading, percent);
                });
                var path = await ProductUpdates.DownloadAsync(update, _options.StateDirectory, progress, cancellation);
                cancellation.ThrowIfCancellationRequested();
                installerStarted = await RequestQuitAsync(() =>
                {
                    ProductUpdates.StartInstaller(path);
                    ReportProductUpdate("正在退出 QBox 以安装更新…", ProductUpdatePhase.Installing);
                    return true;
                });
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException or
            IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            _store.Log(error);
            // 保留已发现的版本，让下载失败后仍可在原按钮重试。
            ReportProductUpdate(update == null ? "检查更新失败，请稍后重试。" : "无法下载、校验或启动更新安装包，点击重试。",
                update == null ? ProductUpdatePhase.Idle : ProductUpdatePhase.Retry);
        }
        finally
        {
            _productUpdateRunning = false;
            RefreshProductUpdateControls();
        }
    }

    private void AddDesktopSettings(Panel page)
    {
        page.Children.Add(DesktopOrganization.BuildSettingsMessage());
        var group = AddSettingsGroup(page, "快捷与交互", groupKey: "desktop.hotkeys");
        string Display() => _hotkey?.DesktopBoxesSetting is { Length: > 0 } active
            ? HotkeyRegistration.FormatClipboardDisplay(active)
            : DesktopOrganization.Hotkey.Length == 0 ? "已禁用" : "未生效，可重新录入";
        AddSettingsRow(group, "整理快捷键", BuildHotkeySelector(
            [new("", "禁用")], DesktopOrganization.Hotkey, HotkeyRegistration.FormatClipboardDisplay,
            value =>
            {
                _notice = DesktopOrganization.SetHotkey(value, _hotkey?.DesktopBoxesSetting ?? "");
                return _notice == null;
            }, () => DesktopOrganization.Hotkey, Display), "在一键整理与恢复 Windows 桌面之间切换");
        var hideAssistant = SettingsSwitch(DesktopOrganization.HideAssistantOnRestore);
        hideAssistant.Click += (_, _) =>
        {
            DesktopOrganization.SetHideAssistantOnRestore(hideAssistant.IsChecked == true);
            hideAssistant.IsChecked = DesktopOrganization.HideAssistantOnRestore;
        };
        AddSettingsRow(group, "恢复桌面时隐藏桌面助手", hideAssistant, "关闭后，原本开启的桌面助手会继续显示。");
    }

    private void AddSearchSettings(Panel page)
    {
        var p = AddSettingsGroup(page, "快捷与交互", groupKey: "search.hotkeys");
        var searchPresets = new[]
        {
            new KeyValuePair<string, string>("DoubleCtrl", "双击 Ctrl"),
            new KeyValuePair<string, string>("Ctrl+Alt+Space", "Ctrl + Alt + 空格"),
            new KeyValuePair<string, string>("Ctrl+Shift+Space", "Ctrl + Shift + 空格"),
            new KeyValuePair<string, string>("Ctrl+Space", "Ctrl + 空格")
        };
        AddSettingsRow(p, "搜索唤起键", BuildHotkeySelector(
            searchPresets,
            _hotkey?.Setting ?? _settings.Hotkey,
            HotkeyRegistration.FormatSearchDisplay,
            SetSearchHotkey,
            () => _hotkey?.Setting ?? _settings.Hotkey,
            () => _hotkey?.Display ?? HotkeyRegistration.FormatSearchDisplay(_settings.Hotkey)));

        var result = SettingsSwitch(_settings.ResultShortcuts);
        result.Checked += (_, _) => ToggleResultShortcuts();
        result.Unchecked += (_, _) => ToggleResultShortcuts();
        AddSettingsRow(p, "启用 Alt+1～9 结果快捷键", result);
        var realtime = SettingsSwitch(_settings.AutoUpdate);
        realtime.Checked += (_, _) => ToggleAutoUpdate();
        realtime.Unchecked += (_, _) => ToggleAutoUpdate();
        AddSettingsRow(p, "启动时实时更新索引", realtime);

        p = AddSettingsGroup(page, "文件对话框极速跳转", groupKey: "search.dialogjump");
        var jumpEnabled = SettingsSwitch(_settings.DialogJumpEnabled);
        var jumpBarSwitch = SettingsSwitch(_settings.DialogJumpShowBar);
        jumpBarSwitch.IsEnabled = _settings.DialogJumpEnabled;
        jumpEnabled.Click += (_, _) =>
        {
            var enabled = jumpEnabled.IsChecked == true;
            _settings = _settings with { DialogJumpEnabled = enabled };
            SaveSettings();
            ApplyDialogJumpSettings();
            jumpBarSwitch.IsEnabled = enabled;
        };
        AddSettingsRow(p, "启用文件对话框极速跳转", jumpEnabled,
            "在系统「打开 / 保存 / 选择文件夹」对话框中支持快速切换目录与双击 Ctrl 联动");

        jumpBarSwitch.Click += (_, _) =>
        {
            _settings = _settings with { DialogJumpShowBar = jumpBarSwitch.IsChecked == true };
            SaveSettings();
            ApplyDialogJumpSettings();
        };
        AddSettingsRow(p, "显示对话框底部吸附轻条", jumpBarSwitch,
            "弹出文件对话框时在边缘自动贴合快搜与常用目录条，不抢占输入焦点");

        var jumpPresets = new[]
        {
            new KeyValuePair<string, string>("Ctrl+G", "Ctrl + G（默认）"),
            new KeyValuePair<string, string>("Alt+G", "Alt + G"),
            new KeyValuePair<string, string>("Ctrl+Shift+G", "Ctrl + Shift + G"),
            new KeyValuePair<string, string>("", "已禁用")
        };
        AddSettingsRow(p, "一键切目录快捷键", BuildHotkeySelector(
            jumpPresets,
            _settings.DialogJumpHotkey,
            HotkeyRegistration.FormatClipboardDisplay,
            SetDialogJumpHotkey,
            () => _settings.DialogJumpHotkey,
            () => HotkeyRegistration.FormatClipboardDisplay(_settings.DialogJumpHotkey)),
            "仅在系统文件对话框处于前台时接管，不占用浏览器或编辑器内的同名快捷键");

        var actionChoices = new[]
        {
            new KeyValuePair<string, string>(QBox.Core.DialogJump.DialogJumpRules.ActionFill, "填入文件名并定位（推荐）"),
            new KeyValuePair<string, string>(QBox.Core.DialogJump.DialogJumpRules.ActionOpen, "填入文件名并直接打开")
        };
        var fileActionCombo = new ComboBox
        {
            Width = 210,
            ItemsSource = actionChoices,
            DisplayMemberPath = "Value",
            SelectedValuePath = "Key",
            SelectedValue = QBox.Core.DialogJump.DialogJumpRules.NormalizeFileActionSetting(_settings.DialogJumpFileAction)
        };
        fileActionCombo.SelectionChanged += (_, _) =>
        {
            if (fileActionCombo.SelectedValue is string actionKey)
            {
                _settings = _settings with { DialogJumpFileAction = actionKey };
                SaveSettings();
                ApplyDialogJumpSettings();
            }
        };
        AddSettingsRow(p, "搜到具体文件按 Enter 动作", fileActionCombo,
            "「另存为」场景下跳转文件夹时始终自动保留已输入的文件名");

        p = AddSettingsGroup(page, "索引", groupKey: "search.index");
        AddSettingsRow(p, "当前目录", SettingsValue(_indexDirectory));

        var indexActions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        indexActions.Children.Add(Button("选择索引目录…", async (_, _) => { await ChooseIndexDirectoryAsync(); SetPage("Settings"); }));
        indexActions.Children.Add(Button("更新索引", async (_, _) => { await UpdateAsync(); if (_page == "Settings") SetPage("Settings"); }));
        var cancelUpdateBtn = Button("取消索引更新", (_, _) => _update?.Cancel());
        cancelUpdateBtn.IsEnabled = _update != null;
        indexActions.Children.Add(cancelUpdateBtn);
        indexActions.Children.Add(Button("重新载入索引 (Ctrl+R)", async (_, _) => await ReloadAsync()));
        AddSettingsRow(p, "索引管理", indexActions);
        var editorGroup = AddSettingsGroup(page, "编辑器定位", groupKey: "search.editor");
        var editorPathText = SettingsValue(string.IsNullOrWhiteSpace(_settings.PreferredEditorPath) ? "自动检测 VS Code（未检测到时普通打开）" : _settings.PreferredEditorPath);
        editorPathText.TextTrimming = TextTrimming.CharacterEllipsis;
        var editorActions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        editorActions.Children.Add(Button("选择编辑器…", (_, _) =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择代码编辑器可执行文件",
                Filter = "可执行文件 (*.exe)|*.exe"
            };
            if (picker.ShowDialog(this) != true) return;
            _settings = _settings with { PreferredEditorPath = picker.FileName };
            SaveSettings();
            editorPathText.Text = picker.FileName;
        }));
        editorActions.Children.Add(Button("清除", (_, _) =>
        {
            _settings = _settings with { PreferredEditorPath = null };
            SaveSettings();
            editorPathText.Text = "自动检测 VS Code（未检测到时普通打开）";
        }));
        AddSettingsRow(editorGroup, "代码编辑器", editorActions, "用于路径导航中的 文件:行号 定位");
        editorPathText.Margin = new Thickness(14, 0, 14, 10);
        editorGroup.Children.Add(editorPathText);
    }

    private void AddClipboardSettings(Panel page)
    {
        var p = AddSettingsGroup(page, "快捷键", groupKey: "clipboard.hotkeys");
        var clipPresets = new[]
        {
            new KeyValuePair<string, string>("Ctrl+Oem3", "Ctrl + `（默认）"),
            new KeyValuePair<string, string>("Ctrl+Shift+V", "Ctrl + Shift + V"),
            new KeyValuePair<string, string>("Alt+Oem3", "Alt + `"),
            new KeyValuePair<string, string>("", "已禁用")
        };
        AddSettingsRow(p, "剪贴板唤起键", BuildHotkeySelector(
            clipPresets,
            _hotkey?.ClipboardSetting ?? _settings.ClipboardHotkey,
            HotkeyRegistration.FormatClipboardDisplay,
            SetClipboardHotkey,
            () => _hotkey?.ClipboardSetting ?? _settings.ClipboardHotkey,
            () => _hotkey?.ClipboardDisplay ?? HotkeyRegistration.FormatClipboardDisplay(_settings.ClipboardHotkey)));

        p = AddSettingsGroup(page, "历史保留", groupKey: "clipboard.retention");
        var maxCombo = new ComboBox { Width = 110, ItemsSource = new[] { 100, 200, 500, 1000, 2000 }, SelectedItem = _settings.ClipboardMaxEntries };
        var daysCombo = new ComboBox { Width = 110, ItemsSource = new[] { 7, 14, 30, 90, 365 }, SelectedItem = _settings.ClipboardRetentionDays };
        maxCombo.SelectionChanged += (_, _) =>
        {
            if (maxCombo.SelectedItem is int max)
            {
                _settings = _settings with { ClipboardMaxEntries = max };
                SaveSettings();
                _clipboard?.UpdatePolicy(_settings.ClipboardMaxEntries, _settings.ClipboardRetentionDays, _settings.ClipboardImageRetentionDays);
            }
        };
        daysCombo.SelectionChanged += (_, _) =>
        {
            if (daysCombo.SelectedItem is int days)
            {
                _settings = _settings with { ClipboardRetentionDays = days };
                SaveSettings();
                _clipboard?.UpdatePolicy(_settings.ClipboardMaxEntries, _settings.ClipboardRetentionDays, _settings.ClipboardImageRetentionDays);
            }
        };
        var imageDaysChoices = new[]
        {
            new KeyValuePair<int, string>(0, "跟随总期限"),
            new KeyValuePair<int, string>(7, "7 天"),
            new KeyValuePair<int, string>(14, "14 天"),
            new KeyValuePair<int, string>(30, "30 天"),
            new KeyValuePair<int, string>(90, "90 天")
        };
        var imageDaysCombo = new ComboBox
        {
            Width = 110,
            ItemsSource = imageDaysChoices,
            DisplayMemberPath = "Value",
            SelectedValuePath = "Key",
            SelectedValue = _settings.ClipboardImageRetentionDays
        };
        imageDaysCombo.SelectionChanged += (_, _) =>
        {
            if (imageDaysCombo.SelectedValue is int imgDays)
            {
                var next = _settings with { ClipboardImageRetentionDays = imgDays };
                try { _store.Save(next); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _store.Log(ex); return; }
                _settings = next;
                _clipboard?.UpdatePolicy(_settings.ClipboardMaxEntries, _settings.ClipboardRetentionDays, _settings.ClipboardImageRetentionDays);
            }
        };
        AddSettingsRow(p, "最大保留条数", maxCombo);
        AddSettingsRow(p, "保留天数", daysCombo);
        AddSettingsRow(p, "图片独立保留天数", imageDaysCombo, "到期的非置顶图片会被单独回收，不影响文字历史");

        var rangeCombo = new ComboBox
        {
            Width = 130,
            ItemsSource = new[]
            {
                new KeyValuePair<string, string>("1h", "近 1 小时"),
                new KeyValuePair<string, string>("24h", "近 24 小时"),
                new KeyValuePair<string, string>("older7d", "7 天以前"),
                new KeyValuePair<string, string>("older30d", "30 天以前")
            },
            DisplayMemberPath = "Value",
            SelectedValuePath = "Key",
            SelectedValue = "older7d"
        };
        var keepPinnedCheck = new CheckBox { Content = "保留置顶", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        var rangeStatus = Text("", 12, Muted);
        rangeStatus.Margin = new Thickness(14, 0, 14, 8);
        rangeStatus.Visibility = Visibility.Collapsed;
        (DateTimeOffset From, DateTimeOffset To) GetRange(string key)
        {
            var now = DateTimeOffset.UtcNow;
            return key switch
            {
                "1h" => (now.AddHours(-1), now),
                "24h" => (now.AddHours(-24), now),
                "older30d" => (DateTimeOffset.MinValue, now.AddDays(-30)),
                _ => (DateTimeOffset.MinValue, now.AddDays(-7))
            };
        }
        var rangeActions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        rangeActions.Children.Add(rangeCombo);
        rangeActions.Children.Add(keepPinnedCheck);
        rangeActions.Children.Add(Button("预览清理", (_, _) =>
        {
            if (_clipboard == null || rangeCombo.SelectedValue is not string key) return;
            var (from, to) = GetRange(key);
            var (count, bytes) = _clipboard.PruneByTimeRange(from, to, keepPinnedCheck.IsChecked == true, dryRun: true);
            rangeStatus.Visibility = Visibility.Visible;
            rangeStatus.Foreground = Muted;
            rangeStatus.Text = $"预览：将清理 {count} 条记录（约 {FormatBytes(bytes)}）。";
        }));
        rangeActions.Children.Add(Button("执行清理", (_, _) =>
        {
            if (_clipboard == null || rangeCombo.SelectedValue is not string key) return;
            var (from, to) = GetRange(key);
            var keepPinned = keepPinnedCheck.IsChecked == true;
            var (count, bytes) = _clipboard.PruneByTimeRange(from, to, keepPinned, dryRun: true);
            if (count == 0)
            {
                rangeStatus.Visibility = Visibility.Visible;
                rangeStatus.Foreground = Muted;
                rangeStatus.Text = "该时间范围内没有可清理的记录。";
                return;
            }
            var confirm = MessageBox.Show(this, $"确认清理 {count} 条剪贴板记录（约 {FormatBytes(bytes)}）？{(keepPinned ? "置顶条目将保留。" : "包含置顶条目。")}", "确认清理剪贴板", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.OK) return;
            var removed = _clipboard.PruneByTimeRange(from, to, keepPinned, dryRun: false);
            rangeStatus.Visibility = Visibility.Visible;
            rangeStatus.Foreground = Accent;
            rangeStatus.Text = $"已清理 {removed.Count} 条记录，释放约 {FormatBytes(removed.Bytes)}。";
        }));
        AddSettingsRow(p, "按时间范围清理", rangeActions, "支持先预览条数与占用，再确认清理");
        p.Children.Add(rangeStatus);

        var privacyGroup = AddSettingsGroup(page, "隐私与排除应用", groupKey: "clipboard.privacy");
        var pauseStatus = Text("", 12, Muted);
        void RefreshPauseStatus()
        {
            var rem = _clipboard?.GetRemainingPause() ?? TimeSpan.Zero;
            pauseStatus.Text = rem > TimeSpan.Zero ? $"已暂停采集（剩余 {Math.Ceiling(rem.TotalMinutes)} 分钟）" : "当前正常采集";
            pauseStatus.Foreground = rem > TimeSpan.Zero ? (Brush)FindResource("WarmDanger") : Muted;
        }
        RefreshPauseStatus();
        var pauseActions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        pauseActions.Children.Add(Button("暂停 15 分钟", (_, _) => { _clipboard?.PauseCapture(TimeSpan.FromMinutes(15)); RefreshPauseStatus(); }));
        pauseActions.Children.Add(Button("暂停 1 小时", (_, _) => { _clipboard?.PauseCapture(TimeSpan.FromHours(1)); RefreshPauseStatus(); }));
        pauseActions.Children.Add(Button("恢复采集", (_, _) => { _clipboard?.ResumeCapture(); RefreshPauseStatus(); }));
        AddSettingsRow(privacyGroup, "临时暂停采集", pauseActions, "暂停期间复制的内容在采集入口直接丢弃，不写入磁盘");
        pauseStatus.Margin = new Thickness(14, 0, 14, 8);
        privacyGroup.Children.Add(pauseStatus);

        var excludedBox = new TextBox
        {
            Width = 240,
            FontSize = 12,
            Text = string.Join(", ", _settings.ClipboardExcludedApps ?? []),
            ToolTip = "填写进程名（不含或含 .exe），逗号分隔，如 KeePass, 1Password"
        };
        var excludedStatus = Text("", 12, Muted);
        excludedStatus.Margin = new Thickness(14, 0, 14, 8);
        excludedStatus.Visibility = Visibility.Collapsed;
        var excludedActions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        excludedActions.Children.Add(excludedBox);
        excludedActions.Children.Add(Button("保存排除", (_, _) =>
        {
            var apps = excludedBox.Text.Split([',', ';', '，', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var next = _settings with { ClipboardExcludedApps = apps };
            try { _store.Save(next); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _store.Log(ex);
                excludedStatus.Visibility = Visibility.Visible;
                excludedStatus.Foreground = (Brush)FindResource("WarmDanger");
                excludedStatus.Text = "保存失败，未修改当前排除规则。";
                return;
            }
            _settings = next;
            _clipboard?.UpdateExcludedApps(apps);
            excludedStatus.Visibility = Visibility.Visible;
            excludedStatus.Foreground = Accent;
            excludedStatus.Text = apps.Length == 0 ? "已清空排除应用列表。" : $"已保存 {apps.Length} 个排除应用。";
        }));
        AddSettingsRow(privacyGroup, "排除来源应用", excludedActions, "逗号分隔进程名，匹配的前台应用复制内容不会入库");
        privacyGroup.Children.Add(excludedStatus);

        p = AddSettingsGroup(page, "备份与恢复", groupKey: "clipboard.backup");
        var backupMessage = Text("单文件 .qboxclip 包含文本、图片与置顶状态；导入将按哈希无损合并，不覆盖已有记录。", 12, Muted);
        var backupActions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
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
                backupMessage.Foreground = (Brush)FindResource("WarmDanger");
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
                var details = new List<string> { $"新增 {result.AddedCount} 条", $"合并 {result.MergedCount} 条" };
                if (result.CorruptedCount > 0) details.Add($"跳过损坏 {result.CorruptedCount} 条");
                if (result.PrunedCount > 0) details.Add($"按策略裁剪 {result.PrunedCount} 条");
                backupMessage.Foreground = result.CorruptedCount > 0 ? (Brush)FindResource("WarmDanger") : Accent;
                backupMessage.Text = $"导入完成：{string.Join("，", details)}（当前共 {result.TotalCount} 条）";
            }
            catch (Exception error)
            {
                _store.Log(error);
                backupMessage.Foreground = (Brush)FindResource("WarmDanger");
                backupMessage.Text = "导入失败：" + error.Message;
            }
        }
        backupActions.Children.Add(Button("导出剪贴板数据…", async (_, _) => await ExportAsync(pinnedOnly: false)));
        backupActions.Children.Add(Button("仅导出已置顶…", async (_, _) => await ExportAsync(pinnedOnly: true)));
        backupActions.Children.Add(Button("导入剪贴板数据…", async (_, _) => await ImportAsync()));
        AddSettingsRow(p, "导入与导出", backupActions);
        backupMessage.Margin = new Thickness(14, 5, 14, 10);
        p.Children.Add(backupMessage);
    }

    private void AddCaptureSettings(Panel page)
    {
        var p = AddSettingsGroup(page, "快捷键", groupKey: "capture.hotkeys");
        var capturePresets = new[]
        {
            new KeyValuePair<string, string>("Ctrl+D1", "Ctrl + 1（默认）"),
            new KeyValuePair<string, string>("F1", "F1"),
            new KeyValuePair<string, string>("Ctrl+Alt+A", "Ctrl + Alt + A"),
            new KeyValuePair<string, string>("", "已禁用")
        };
        AddSettingsRow(p, "截图唤起键", BuildHotkeySelector(
            capturePresets,
            _hotkey?.CaptureSetting ?? _settings.CaptureHotkey,
            HotkeyRegistration.FormatClipboardDisplay,
            SetCaptureHotkey,
            () => _hotkey?.CaptureSetting ?? _settings.CaptureHotkey,
            () => _hotkey?.CaptureDisplay ?? HotkeyRegistration.FormatClipboardDisplay(_settings.CaptureHotkey)));

        var pinPresets = new[]
        {
            new KeyValuePair<string, string>("Ctrl+Shift+D1", "Ctrl + Shift + 1（默认）"),
            new KeyValuePair<string, string>("F3", "F3"),
            new KeyValuePair<string, string>("", "已禁用")
        };
        AddSettingsRow(p, "贴图剪贴板图片键", BuildHotkeySelector(
            pinPresets,
            _hotkey?.PinClipboardSetting ?? _settings.PinClipboardHotkey,
            HotkeyRegistration.FormatClipboardDisplay,
            SetPinClipboardHotkey,
            () => _hotkey?.PinClipboardSetting ?? _settings.PinClipboardHotkey,
            () => _hotkey?.PinClipboardDisplay ?? HotkeyRegistration.FormatClipboardDisplay(_settings.PinClipboardHotkey)));

        var defaultSaveDir = string.IsNullOrWhiteSpace(_settings.CaptureSaveDirectory)
            ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "QBox")
            : _settings.CaptureSaveDirectory;
        p = AddSettingsGroup(page, "保存", groupKey: "capture.save");
        var saveDirText = SettingsValue(defaultSaveDir);
        AddSettingsRow(p, "保存目录", saveDirText);
        AddSettingsRow(p, "更改目录", Button("选择保存目录…", (_, _) => ChooseCaptureSaveDirectory(saveDirText)));

        p = AddSettingsGroup(page, "历史保留", groupKey: "capture.history");
        var historyLimit = new ComboBox
        {
            Width = 105, Margin = new Thickness(0, 0, 8, 0),
            ItemsSource = new[] { 10, 30, 50, 100 }, SelectedItem = _settings.CaptureHistoryMaxEntries,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(historyLimit, "截图历史保留条数");
        // 旧版可保存任意正整数，切换到预设前继续沿用原值，避免升级时误删历史。
        var historyStatus = Text(historyLimit.SelectedIndex < 0
            ? $"当前保留 {_settings.CaptureHistoryMaxEntries} 条。选择一档并保存即可切换。" : "", 12, Muted);
        historyStatus.Margin = new Thickness(14, 0, 14, 8);
        historyStatus.Visibility = historyStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetLiveSetting(historyStatus, AutomationLiveSetting.Polite);
        var historyActions = new WrapPanel();
        historyActions.Children.Add(historyLimit);
        var saveHistoryLimit = Button("保存条数", (_, _) =>
        {
            if (historyLimit.SelectedItem is not int limit) return;
            historyStatus.Visibility = Visibility.Visible;

            var next = _settings with { CaptureHistoryMaxEntries = limit };
            try { _store.Save(next); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _store.Log(error);
                historyStatus.Text = "保留条数未保存，请重试。";
                return;
            }

            // 先保存设置，再清理历史，避免设置写入失败时已经删除旧截图。
            _settings = next;
            try
            {
                _capture?.SetHistoryMaxEntries(limit);
                historyStatus.Text = $"已保存，最多保留 {limit} 条。";
            }
            catch (IOException error)
            {
                _store.Log(error);
                historyStatus.Text = "保留条数已保存，旧记录将在下次成功记录截图或启动时清理。";
            }
        });
        saveHistoryLimit.IsEnabled = historyLimit.SelectedIndex >= 0;
        historyLimit.SelectionChanged += (_, _) => saveHistoryLimit.IsEnabled = historyLimit.SelectedIndex >= 0;
        historyActions.Children.Add(saveHistoryLimit);
        AddSettingsRow(p, "截图历史保留条数", historyActions, "默认 30 条。保存后会清理超出条数的最旧记录。");
        p.Children.Add(historyStatus);
    }
}
