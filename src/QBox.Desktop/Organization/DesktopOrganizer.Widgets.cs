using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using QBox.Core.Organization;
using QBox.Desktop.Organization.Widgets;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer
{
    private readonly Dictionary<string, DesktopWidgetWindow> _widgetWindows = new(StringComparer.Ordinal);
    private CheckBox? _assistantToggle;
    private CheckBox? _clockToggle;
    private CheckBox? _weatherToggle;
    private FrameworkElement? _assistantOptions;
    private FrameworkElement? _clockOptions;
    private DesktopWidgetsConfig Widgets => _state.Widgets ?? DesktopWidgetsConfig.Empty;
    internal bool HideAssistantOnRestore => _state.HideAssistantOnRestore;

    internal void SetHideAssistantOnRestore(bool hide)
    {
        if (_state.HideAssistantOnRestore == hide) return;
        var wasVisible = _state.AssistantVisible;
        // 切换时清除上一次恢复留下的标记，开启选项后从下一次恢复开始隐藏。
        if (Save(_state with { HideAssistantOnRestore = hide, AssistantHiddenForRestore = false })
            && wasVisible != _state.AssistantVisible) SyncWidgets();
    }

    internal bool IsWidgetEnabled(DesktopWidgetKind kind) => kind switch
    {
        DesktopWidgetKind.Assistant => _state.AssistantVisible, DesktopWidgetKind.ClockWeather => _state.AssistantVisible && Widgets.ShowClockWeather,
        DesktopWidgetKind.Notes => Widgets.Notes.Length != 0,
        DesktopWidgetKind.Todo => Widgets.Todos.Length != 0, _ => false
    };

    internal void ToggleWidget(DesktopWidgetKind kind)
    {
        // 历史命令仍可启动便签或待办，删除由具体项目的关闭按钮和管理列表负责。
        if (kind == DesktopWidgetKind.Notes) AddNote();
        else if (kind == DesktopWidgetKind.Todo) AddTodo();
        else SetWidget(kind, !IsWidgetEnabled(kind));
    }

    private void SetWidget(DesktopWidgetKind kind, bool enabled)
    {
        var current = Widgets;
        var next = kind switch
        {
            DesktopWidgetKind.Assistant => current with { ShowAssistant = enabled,
                AssistantPlacement = current.AssistantPlacement ?? DefaultPlacement(
                    DesktopAssistantLayoutDefaults.DefaultWidth, DesktopAssistantLayoutDefaults.DefaultHeight) },
            DesktopWidgetKind.ClockWeather when _state.AssistantVisible => current with { ShowClockWeather = enabled },
            _ => current
        };
        if (kind == DesktopWidgetKind.Assistant)
            Save(_state with { Widgets = next, AssistantHiddenForRestore = false });
        else if (!ReferenceEquals(current, next)) SaveWidgets(next);
        SyncWidgets();
    }

    private bool SaveWidgets(DesktopWidgetsConfig widgets) => Save(_state with { Widgets = widgets });

    private void SaveWidgetsSilent(DesktopWidgetsConfig widgets)
    {
        // 拖动或缩放小组件后仅持久化坐标，不重建其他窗口也不触碰桌面画布。
        Save(_state with { Widgets = widgets });
    }

    private static DesktopWidgetPlacement DefaultPlacement(int width, int height)
    {
        var displays = DesktopDisplay.CaptureSnapshot();
        var screen = displays.Primary?.Screen ?? Screen.PrimaryScreen!;
        var scale = displays.Primary?.Scale ?? DesktopDisplay.Dpi(screen);
        var left = screen.WorkingArea.Width / scale - width - 376;
        return new(screen.DeviceName, Math.Max(0, left), 40, width, height, MonitorDeviceId: displays.Primary?.DeviceId);
    }

    private DesktopWidgetPlacement? PlaceWidget(int width, int height)
    {
        if (FindProjectPlacement(_state, Screen.FromPoint(System.Windows.Forms.Cursor.Position), width, height) is { } placement)
            return placement;
        const string message = "当前屏幕没有可用的便签或待办位置。";
        Report(message);
        _owner.ShowDesktopOrganizerError(message);
        return null;
    }

    private DesktopWidgetPlacement? FindProjectPlacement(DesktopOrganizerState state, Screen screen, int width = 0, int height = 0)
    {
        var displays = DesktopDisplay.CaptureSnapshot();
        var dpi = DesktopDisplay.Dpi(screen);
        var area = screen.WorkingArea;
        var workWidth = (int)(area.Width / dpi);
        var workHeight = (int)(area.Height / dpi);

        // 按窗口显示时的统一屏幕匹配和工作区夹取规则投影已有位置。
        bool OnScreen(string? monitor, string? deviceId) =>
            displays.Match(monitor, deviceId, out _) is { } matched &&
            string.Equals(matched.Screen.DeviceName, screen.DeviceName, StringComparison.OrdinalIgnoreCase);
        FenceBounds Bounds(double left, double top, double w, double h)
        {
            w = Math.Min(w, workWidth);
            h = Math.Min(h, workHeight);
            left = Math.Clamp(left, 0, workWidth - w);
            top = Math.Clamp(top, 0, workHeight - h);
            return new((int)Math.Floor(left), (int)Math.Floor(top), (int)Math.Ceiling(left + w), (int)Math.Ceiling(top + h));
        }

        var config = state.Widgets ?? DesktopWidgetsConfig.Empty;
        var fences = state.Enabled ? state.Fences.Where(fence => OnScreen(fence.Monitor, fence.MonitorDeviceId)).ToArray() : [];
        var occupied = fences.Select(fence => Bounds(fence.Left, fence.Top, fence.Width,
            fence.Collapsed ? DesktopBoxWindow.CollapsedHeight : fence.Height)).ToList();
        var placements = config.Notes.Select(note => note.Placement)
            .Concat(config.Todos.Select(todo => todo.Placement));
        if (state.AssistantVisible)
            placements = placements.Append(config.AssistantPlacement ?? DefaultPlacement(
                DesktopAssistantLayoutDefaults.DefaultWidth, DesktopAssistantLayoutDefaults.DefaultHeight));
        occupied.AddRange(placements.Where(item => OnScreen(item.Monitor, item.MonitorDeviceId))
            .Select(item => Bounds(item.Left, item.Top, item.Width, item.Collapsed ? DesktopWidgetWindow.CollapsedTitleHeight : item.Height)));

        var recent = fences.FirstOrDefault(fence => fence.Kind == DesktopFenceKind.RecentFiles);
        int? recentLeft = recent is null ? null : Bounds(recent.Left, recent.Top, recent.Width, recent.Height).Left;
        var slot = width == 0 ? DesktopBoxLayout.FindSlot(workWidth, workHeight, occupied, fileBox: false, recentLeft)
            : DesktopBoxLayout.FindWidgetSlot(workWidth, workHeight, occupied, width, height, recentLeft);
        return slot is { } bounds ? new(screen.DeviceName, bounds.Left, bounds.Top, bounds.Width, bounds.Height,
            MonitorDeviceId: displays.DeviceIdFor(screen)) : null;
    }

    private void AddNote()
    {
        if (PlaceWidget(DesktopBoxLayout.DefaultProjectWidth, 235) is not { } placement) return;
        var note = new DesktopStickyNote(Guid.NewGuid(), "", "", NoteColor.Sand, placement, DateTimeOffset.UtcNow);
        if (SaveWidgets(Widgets with { Notes = [.. Widgets.Notes, note] })) SyncWidgets();
    }

    private void AddTodo()
    {
        if (PlaceWidget(DesktopBoxLayout.DefaultProjectWidth, 230) is not { } placement) return;
        var todo = new DesktopTodoList(Guid.NewGuid(), "桌面待办", [], placement);
        if (SaveWidgets(Widgets with { Todos = [.. Widgets.Todos, todo] })) SyncWidgets();
    }

    private void EditNote(Guid id, Func<DesktopStickyNote, DesktopStickyNote> edit)
    {
        if (Widgets.Notes.All(note => note.Id != id)) return;
        if (SaveWidgets(Widgets with { Notes = Widgets.Notes.Select(note => note.Id == id ? edit(note) : note).ToArray() }))
            UpdateProjectControls();
    }

    private void EditTodo(Guid id, Func<DesktopTodoList, DesktopTodoList> edit)
    {
        if (Widgets.Todos.All(todo => todo.Id != id)) return;
        SaveWidgets(Widgets with { Todos = Widgets.Todos.Select(todo => todo.Id == id ? edit(todo) : todo).ToArray() });
    }

    private void SyncWidgets()
    {
        if (_disposed) return;
        var config = Widgets;
        UpdateWidgetControls(config);
        UpdateProjectControls();
        var desired = new HashSet<string>(StringComparer.Ordinal);
        if (!_hidden)
        {
            if (_state.AssistantVisible)
            {
                const string key = "assistant";
                var placement = config.AssistantPlacement ?? DefaultPlacement(
                    DesktopAssistantLayoutDefaults.DefaultWidth, DesktopAssistantLayoutDefaults.DefaultHeight);
                var window = (DesktopAssistantWindow)FindOrCreate(key, () => new DesktopAssistantWindow(placement,
                    new WeatherService(Path.GetDirectoryName(_statePath)!),
                    position => SaveWidgetsSilent(Widgets with { AssistantPlacement = position }), () => WidgetNeighbors(key),
                    () => SetWidget(DesktopWidgetKind.Assistant, false),
                    _owner.ShowDesktopOrganization,
                    _owner.ShowSearchWithQuery,
                    [
                        ("新建便签", AddNote), ("新建待办", AddTodo), ("速记", _owner.ToggleNotes),
                        ("截图", _owner.StartCapture), ("剪贴板", _owner.ToggleClipboard), ("翻译", _owner.ToggleTranslationFromDesktop),
                        ("桌面整理", ToggleArrangement), ("计算器", OpenCalculator), ("锁屏", () => LockWorkStation())
                    ], _guides, appearance => SaveWidgetsSilent(Widgets with { AssistantAppearance = appearance })));
                window.ApplyLayoutPlacement(placement);
                window.Present(config, _state.Enabled);
            }
            foreach (var note in config.Notes)
            {
                var key = "note-" + note.Id;
                _ = FindOrCreate(key, () => new StickyNoteWindow(note,
                    next => EditNote(note.Id, current => current with { Title = next.Title, Content = next.Content,
                        Color = next.Color, UpdatedUtc = next.UpdatedUtc }),
                    placement => EditNote(note.Id, current => current with { Placement = placement }), () => WidgetNeighbors(key),
                    () => DeleteProject(DesktopProjectKind.Note, note.Id), _guides));
            }
            foreach (var todo in config.Todos)
            {
                var key = "todo-" + todo.Id;
                _ = FindOrCreate(key, () => new TodoWidgetWindow(todo,
                    next => EditTodo(todo.Id, current => current with { Items = next.Items, ShowCompleted = next.ShowCompleted }),
                    placement => EditTodo(todo.Id, current => current with { Placement = placement }), () => WidgetNeighbors(key),
                    () => DeleteProject(DesktopProjectKind.Todo, todo.Id), _guides));
            }
        }

        foreach (var key in _widgetWindows.Keys.Where(key => !desired.Contains(key)).ToArray())
        {
            _widgetWindows[key].Close();
            _widgetWindows.Remove(key);
        }
        Arrange();

        DesktopWidgetWindow FindOrCreate(string key, Func<DesktopWidgetWindow> create)
        {
            desired.Add(key);
            if (_widgetWindows.TryGetValue(key, out var existing)) return existing;
            var window = create();
            _widgetWindows.Add(key, window);
            window.Show();
            return window;
        }
    }

    private IReadOnlyList<FenceBounds> WidgetNeighbors(string key) =>
        _windows.Values.Select(window => DesktopDisplay.Bounds(window.Handle))
            .Concat(_widgetWindows.Where(item => item.Key != key).Select(item => DesktopDisplay.Bounds(item.Value.Handle))).ToArray();

    private void OpenCalculator()
    {
        try { using var process = Process.Start(new ProcessStartInfo("calc.exe") { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { Report(error.Message); }
    }

    private void AddAssistantSettings(Panel group)
    {
        var assistant = _owner.SettingsSwitch(_state.AssistantVisible);
        _assistantToggle = assistant;
        assistant.Click += (_, _) => SetWidget(DesktopWidgetKind.Assistant, assistant.IsChecked == true);
        _owner.AddSettingsRow(group, "显示桌面助手", assistant);

        var clock = _owner.SettingsSwitch(Widgets.ShowClockWeather);
        _clockToggle = clock;
        clock.Click += (_, _) => SetWidget(DesktopWidgetKind.ClockWeather, clock.IsChecked == true);
        _assistantOptions = _owner.AddSettingsRow(group, "显示时钟天气", clock);

        var weather = _owner.SettingsSwitch(Widgets.WeatherEnabled);
        _weatherToggle = weather;
        weather.Click += async (_, _) =>
        {
            var enabled = weather.IsChecked == true;
            if (enabled)
            {
                weather.IsEnabled = false;
                try { await WindowsWeatherLocation.RequestAccessAsync(_lifetime.Token); }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
                finally { weather.IsEnabled = true; }
                if (_disposed) return;
            }
            SaveWidgets(Widgets with { WeatherEnabled = enabled });
            SyncWidgets();
        };
        System.Windows.Automation.AutomationProperties.SetName(weather, "本地天气");
        var weatherControls = new WrapPanel();
        weatherControls.Children.Add(weather);
        weatherControls.Children.Add(Button("定位权限…", () =>
        {
            try { using var process = Process.Start(new ProcessStartInfo("ms-settings:privacy-location") { UseShellExecute = true }); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
            { _log(error); Report("无法打开 Windows 位置设置。"); }
        }));
        _clockOptions = _owner.AddSettingsRow(group, "本地天气", weatherControls, "用 Windows 定位，联网查询附近天气");
        UpdateWidgetControls(Widgets);
    }

    private void UpdateWidgetControls(DesktopWidgetsConfig config)
    {
        var assistantVisible = _state.AssistantVisible;
        if (_assistantToggle != null) _assistantToggle.IsChecked = assistantVisible;
        if (_clockToggle != null) _clockToggle.IsChecked = config.ShowClockWeather;
        if (_weatherToggle != null) _weatherToggle.IsChecked = config.WeatherEnabled;
        // 保留配置的位置，并用父级开关决定各行能否编辑。
        if (_assistantOptions != null) _assistantOptions.IsEnabled = assistantVisible;
        if (_clockOptions != null) _clockOptions.IsEnabled = assistantVisible && config.ShowClockWeather;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();
}
