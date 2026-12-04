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
        var next = kind switch
        {
            DesktopWidgetKind.Assistant => current with { ShowAssistant = enabled,
                AssistantPlacement = current.AssistantPlacement ?? DefaultPlacement(0, 320, 298) },
            DesktopWidgetKind.ClockWeather => current with { ShowClockWeather = enabled,
                AssistantPlacement = current.AssistantPlacement ?? DefaultPlacement(0, 320, 298) },
            DesktopWidgetKind.Notes => current with { ShowNotes = enabled, Notes = !enabled ? current.Notes :
                current.Notes.Length == 0 ? [NewNote(0)] : current.Notes.Select(note => note with { Visible = true }).ToArray() },
            DesktopWidgetKind.Todo => current with { ShowTodo = enabled, Todos = !enabled ? current.Todos :
                current.Todos.Length == 0 ? [NewTodo(0)] : current.Todos.Select(todo => todo with { Visible = true }).ToArray() },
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

    private static DesktopStickyNote NewNote(int index) =>
        new(Guid.NewGuid(), "", "", NoteColor.Sand, DefaultPlacement(index + 1, 242, 235), DateTimeOffset.UtcNow);

    private static DesktopTodoList NewTodo(int index) =>
        new(Guid.NewGuid(), "桌面待办", [], DefaultPlacement(index + 2, 260, 230));

    private static DesktopWidgetPlacement DefaultPlacement(int index, int width, int height)
    {
        var screen = Screen.PrimaryScreen!;
        var dpi = DesktopDisplay.Dpi(screen);
        var area = screen.WorkingArea;
        var offset = index / 3 * 28;
        var left = (index % 3) switch
        {
            0 => area.Width / dpi - width - 376,
            1 => area.Width / dpi - width - 376,
            _ => area.Width / dpi - width - 24
        };
        var top = (index % 3) switch { 0 => 40, 1 => 338, _ => 472 };
        return new(screen.DeviceName, Math.Max(0, left - offset), Math.Max(0, top + offset), width, height);
    }

    private void AddNote()
    {
        if (SaveWidgets(Widgets with { ShowNotes = true, Notes = [.. Widgets.Notes, NewNote(Widgets.Notes.Length)] })) SyncWidgets();
    }

    private void AddTodo()
    {
        if (SaveWidgets(Widgets with { ShowTodo = true, Todos = [.. Widgets.Todos, NewTodo(Widgets.Todos.Length)] })) SyncWidgets();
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
                var window = FindOrCreate(key, () => new DesktopAssistantWindow(config, config.AssistantPlacement ?? DefaultPlacement(0, 320, 298),
                    new WeatherService(Path.GetDirectoryName(_statePath)!),
                    position => SaveWidgetsSilent(Widgets with { AssistantPlacement = position }), () => WidgetNeighbors(key),
                    () => { if (SaveWidgets(Widgets with { ShowAssistant = false, ShowClockWeather = false })) SyncWidgets(); },
                    _owner.ShowSearchWithQuery,
                    [
                        ("新建便签", AddNote), ("新建待办", AddTodo), ("整理 / 还原", () => _ = RunCommandAsync(_guard == null ? DesktopAction.Organize : DesktopAction.Restore)),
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
            toggle.Click += (_, _) => SetWidget(widget.Widget, toggle.IsChecked == true);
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
