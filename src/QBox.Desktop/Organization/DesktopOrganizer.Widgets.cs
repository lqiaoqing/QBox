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
    private readonly Dictionary<DesktopWidgetKind, CheckBox> _widgetToggles = [];
    private DesktopWidgetsConfig Widgets => _state.Widgets ?? DesktopWidgetsConfig.Empty;

    internal bool IsWidgetEnabled(DesktopWidgetKind kind) => kind switch
    {
        DesktopWidgetKind.Assistant => Widgets.ShowAssistant, DesktopWidgetKind.ClockWeather => Widgets.ShowClockWeather,
        DesktopWidgetKind.Notes => Widgets.ShowNotes, DesktopWidgetKind.Todo => Widgets.ShowTodo, _ => false
    };

    internal void ToggleWidget(DesktopWidgetKind kind) => SetWidget(kind, !IsWidgetEnabled(kind));

    private void SetWidget(DesktopWidgetKind kind, bool enabled)
    {
        var current = Widgets;
        if (enabled && kind == DesktopWidgetKind.Notes && current.Notes.Length == 0) { AddNote(); return; }
        if (enabled && kind == DesktopWidgetKind.Todo && current.Todos.Length == 0) { AddTodo(); return; }
        var next = kind switch
        {
            DesktopWidgetKind.Assistant => current with { ShowAssistant = enabled,
                AssistantPlacement = current.AssistantPlacement ?? DefaultPlacement(320, 298) },
            DesktopWidgetKind.ClockWeather => current with { ShowClockWeather = enabled,
                AssistantPlacement = current.AssistantPlacement ?? DefaultPlacement(320, 298) },
            DesktopWidgetKind.Notes => current with { ShowNotes = enabled, Notes = !enabled ? current.Notes :
                current.Notes.Select(note => note with { Visible = true }).ToArray() },
            DesktopWidgetKind.Todo => current with { ShowTodo = enabled, Todos = !enabled ? current.Todos :
                current.Todos.Select(todo => todo with { Visible = true }).ToArray() },
            _ => current
        };
        if (SaveWidgets(next)) SyncWidgets();
    }

    private bool SaveWidgets(DesktopWidgetsConfig widgets) => Save(_state with { Widgets = widgets });

    private void SaveWidgetsSilent(DesktopWidgetsConfig widgets)
    {
        // 拖动或缩放小组件后仅持久化坐标，不重建其他窗口也不触碰桌面画布。
        Save(_state with { Widgets = widgets });
    }

    private static DesktopWidgetPlacement DefaultPlacement(int width, int height)
    {
        var screen = Screen.PrimaryScreen!;
        var left = screen.WorkingArea.Width / DesktopDisplay.Dpi(screen) - width - 376;
        return new(screen.DeviceName, Math.Max(0, left), 40, width, height);
    }

    private DesktopWidgetPlacement? PlaceWidget(int width, int height, DesktopWidgetKind kind)
    {
        var screen = Screen.FromPoint(System.Windows.Forms.Cursor.Position);
        var dpi = DesktopDisplay.Dpi(screen);
        var area = screen.WorkingArea;
        var workWidth = (int)(area.Width / dpi);
        var workHeight = (int)(area.Height / dpi);
        var displays = Screen.AllScreens.Select(item => item.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var primary = Screen.PrimaryScreen!.DeviceName;

        // 按窗口显示时的屏幕回退和工作区夹取规则投影已有位置。
        bool OnScreen(string? monitor) => string.Equals(
            monitor is not null && displays.Contains(monitor) ? monitor : primary,
            screen.DeviceName, StringComparison.OrdinalIgnoreCase);
        FenceBounds Bounds(double left, double top, double w, double h)
        {
            w = Math.Min(w, workWidth);
            h = Math.Min(h, workHeight);
            left = Math.Clamp(left, 0, workWidth - w);
            top = Math.Clamp(top, 0, workHeight - h);
            return new((int)Math.Floor(left), (int)Math.Floor(top), (int)Math.Ceiling(left + w), (int)Math.Ceiling(top + h));
        }

        var config = Widgets;
        var fences = _state.Enabled ? _state.Fences.Where(fence => OnScreen(fence.Monitor)).ToArray() : [];
        var occupied = fences.Select(fence => Bounds(fence.Left, fence.Top, fence.Width, fence.Height)).ToList();
        IEnumerable<DesktopWidgetPlacement> placements = [];
        if (config.ShowNotes || kind == DesktopWidgetKind.Notes)
            placements = placements.Concat(config.Notes.Where(note => note.Visible).Select(note => note.Placement));
        if (config.ShowTodo || kind == DesktopWidgetKind.Todo)
            placements = placements.Concat(config.Todos.Where(todo => todo.Visible).Select(todo => todo.Placement));
        if (config.ShowAssistant || config.ShowClockWeather)
            placements = placements.Append(config.AssistantPlacement ?? DefaultPlacement(320, 298));
        occupied.AddRange(placements.Where(item => OnScreen(item.Monitor))
            .Select(item => Bounds(item.Left, item.Top, item.Width, item.Height)));

        var recent = fences.FirstOrDefault(fence => fence.Kind == DesktopFenceKind.RecentFiles);
        int? recentLeft = recent is null ? null : Bounds(recent.Left, recent.Top, recent.Width, recent.Height).Left;
        if (DesktopBoxLayout.FindWidgetSlot(workWidth, workHeight, occupied, width, height, recentLeft) is { } slot)
            return new(screen.DeviceName, slot.Left, slot.Top, slot.Width, slot.Height);

        const string message = "当前屏幕没有可用的便签或待办位置。";
        Report(message);
        _owner.ShowDesktopOrganizerError(message);
        return null;
    }

    private void AddNote()
    {
        if (PlaceWidget(242, 235, DesktopWidgetKind.Notes) is not { } placement) return;
        var note = new DesktopStickyNote(Guid.NewGuid(), "", "", NoteColor.Sand, placement, DateTimeOffset.UtcNow);
        if (SaveWidgets(Widgets with { ShowNotes = true, Notes = [.. Widgets.Notes, note] })) SyncWidgets();
    }

    private void AddTodo()
    {
        if (PlaceWidget(260, 230, DesktopWidgetKind.Todo) is not { } placement) return;
        var todo = new DesktopTodoList(Guid.NewGuid(), "桌面待办", [], placement);
        if (SaveWidgets(Widgets with { ShowTodo = true, Todos = [.. Widgets.Todos, todo] })) SyncWidgets();
    }

    private void EditNote(Guid id, Func<DesktopStickyNote, DesktopStickyNote> edit) =>
        SaveWidgets(Widgets with { Notes = Widgets.Notes.Select(note => note.Id == id ? edit(note) : note).ToArray() });

    private void EditTodo(Guid id, Func<DesktopTodoList, DesktopTodoList> edit) =>
        SaveWidgets(Widgets with { Todos = Widgets.Todos.Select(todo => todo.Id == id ? edit(todo) : todo).ToArray() });

    private void SyncWidgets()
    {
        if (_disposed) return;
        var config = Widgets;
        foreach (var (kind, toggle) in _widgetToggles) toggle.IsChecked = IsWidgetEnabled(kind);
        var desired = new HashSet<string>(StringComparer.Ordinal);
        if (!_hidden)
        {
            if (config.ShowAssistant || config.ShowClockWeather)
            {
                const string key = "assistant";
                var window = FindOrCreate(key, () => new DesktopAssistantWindow(config, config.AssistantPlacement ?? DefaultPlacement(320, 298),
                    new WeatherService(Path.GetDirectoryName(_statePath)!),
                    position => SaveWidgetsSilent(Widgets with { AssistantPlacement = position }), () => WidgetNeighbors(key),
                    () => { if (SaveWidgets(Widgets with { ShowAssistant = false, ShowClockWeather = false })) SyncWidgets(); },
                    _owner.ShowSearchWithQuery,
                    [
                        ("新建便签", AddNote), ("新建待办", AddTodo), ("整理 / 还原", () => _ = RunCommandAsync(_state.Enabled ? DesktopAction.Restore : DesktopAction.Organize)),
                        ("截图", _owner.StartCapture), ("剪贴板", _owner.ToggleClipboard), ("翻译", _owner.ToggleTranslation),
                        ("锁屏", () => LockWorkStation()), ("计算器", OpenCalculator)
                    ], _guides));
                ((DesktopAssistantWindow)window).Present(config);
            }
            if (config.ShowNotes)
            {
                foreach (var note in config.Notes.Where(note => note.Visible))
                {
                    var key = "note-" + note.Id;
                    _ = FindOrCreate(key, () => new StickyNoteWindow(note,
                        next => EditNote(note.Id, current => current with { Title = next.Title, Content = next.Content,
                            Color = next.Color, UpdatedUtc = next.UpdatedUtc }),
                        placement => EditNote(note.Id, current => current with { Placement = placement }), () => WidgetNeighbors(key),
                        () => { EditNote(note.Id, current => current with { Visible = false }); SyncWidgets(); },
                        () =>
                        {
                            if (SaveWidgets(Widgets with { Notes = Widgets.Notes.Where(item => item.Id != note.Id).ToArray() })) SyncWidgets();
                        }, _guides));
                }
            }
            if (config.ShowTodo)
            {
                foreach (var todo in config.Todos.Where(list => list.Visible))
                {
                    var key = "todo-" + todo.Id;
                    _ = FindOrCreate(key, () => new TodoWidgetWindow(todo,
                        next => EditTodo(todo.Id, current => current with { Items = next.Items, ShowCompleted = next.ShowCompleted }),
                        placement => EditTodo(todo.Id, current => current with { Placement = placement }), () => WidgetNeighbors(key),
                        () => { EditTodo(todo.Id, current => current with { Visible = false }); SyncWidgets(); }, _guides));
                }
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

    private FrameworkElement BuildWidgetControls()
    {
        var panel = new StackPanel();
        var toggles = new WrapPanel { Margin = new(0, 2, 0, 8) };
        _widgetToggles.Clear();
        foreach (var widget in DesktopActions.WidgetCommands)
        {
            var toggle = new CheckBox { Content = widget.Label, IsChecked = IsWidgetEnabled(widget.Widget), Margin = new(0, 4, 18, 4) };
            toggle.Click += (_, _) =>
            {
                SetWidget(widget.Widget, toggle.IsChecked == true);
                toggle.IsChecked = IsWidgetEnabled(widget.Widget);
            };
            _widgetToggles.Add(widget.Widget, toggle);
            toggles.Children.Add(toggle);
        }
        panel.Children.Add(toggles);
        var weatherRow = new WrapPanel();
        var weather = new CheckBox { Content = "联网天气", IsChecked = Widgets.WeatherEnabled, VerticalAlignment = VerticalAlignment.Center,
            Margin = new(0, 4, 10, 4) };
        var city = new TextBox { Text = Widgets.WeatherCity, MinWidth = 130, MaxLength = 100, ToolTip = "城市名称，例如 深圳",
            Margin = new(0, 4, 8, 4) };
        System.Windows.Automation.AutomationProperties.SetName(city, "天气城市");
        void SaveWeather()
        {
            if (SaveWidgets(Widgets with { WeatherEnabled = weather.IsChecked == true, WeatherCity = city.Text.Trim() })) SyncWidgets();
        }
        weather.Click += (_, _) => SaveWeather();
        weatherRow.Children.Add(weather);
        weatherRow.Children.Add(city);
        weatherRow.Children.Add(Button("保存天气城市", SaveWeather));
        weatherRow.Children.Add(Button("新建便签", AddNote));
        weatherRow.Children.Add(Button("新建待办", AddTodo));
        panel.Children.Add(weatherRow);
        return panel;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();
}
