using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QBox.Core.Organization;

namespace QBox.Desktop.Organization.Widgets;

internal sealed class TodoWidgetWindow : DesktopWidgetWindow
{
    private DesktopTodoList _list;
    private readonly Action<DesktopTodoList> _save;
    private readonly StackPanel _rows = new();
    private readonly TextBlock _count = new() { Margin = new(1, 4, 0, 0) };

    internal TodoWidgetWindow(DesktopTodoList list, Action<DesktopTodoList> save,
        Action<DesktopWidgetPlacement> position, Func<IReadOnlyList<FenceBounds>> neighbors, Action hide)
        : base(list.Title, list.Placement, Color.FromRgb(226, 242, 235), position, neighbors, hide)
    {
        _list = list;
        _save = save;
        var root = new DockPanel();
        var row = new DockPanel { Margin = new(0, 0, 0, 4) };
        var input = new TextBox { MaxLength = 400, ToolTip = "添加任务，按 Enter", VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(input, "添加任务");
        void Add()
        {
            if (input.Text.Trim() is not { Length: > 0 } text) return;
            Edit(_list with { Items = [.. _list.Items, new(Guid.NewGuid(), text, false, DateTimeOffset.UtcNow)] });
            input.Clear();
            input.Focus();
        }
        input.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Add(); } };
        var add = MakeButton("添加", Add);
        DockPanel.SetDock(add, Dock.Right);
        row.Children.Add(add);
        row.Children.Add(input);
        DockPanel.SetDock(row, Dock.Top);
        root.Children.Add(row);
        var tools = new WrapPanel();
        var show = new CheckBox { Content = "显示已完成", IsChecked = list.ShowCompleted, VerticalAlignment = VerticalAlignment.Center };
        show.Checked += (_, _) => Edit(_list with { ShowCompleted = true });
        show.Unchecked += (_, _) => Edit(_list with { ShowCompleted = false });
        tools.Children.Add(show);
        tools.Children.Add(MakeButton("清理完成项", () => Edit(_list with { Items = _list.Items.Where(item => !item.Completed).ToArray() })));
        tools.Children.Add(_count);
        DockPanel.SetDock(tools, Dock.Bottom);
        root.Children.Add(tools);
        root.Children.Add(new ScrollViewer { Content = _rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Body = root;
        Refresh();
    }

    private void Edit(DesktopTodoList next)
    {
        _save(next);
        _list = next;
        Refresh();
    }

    private void Update(DesktopTodoItem item) => Edit(_list with
    {
        Items = _list.Items.Select(candidate => candidate.Id == item.Id ? item : candidate).ToArray()
    });

    private void Refresh()
    {
        _rows.Children.Clear();
        _count.Text = $"{_list.Items.Count(item => item.Completed)} / {_list.Items.Length}";
        foreach (var item in _list.Items.Where(item => _list.ShowCompleted || !item.Completed)
                     .OrderBy(item => item.Completed))
        {
            var row = new DockPanel { Margin = new(1, 2, 1, 2), Background = Brushes.Transparent };
            var check = new CheckBox { IsChecked = item.Completed, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 6, 0) };
            System.Windows.Automation.AutomationProperties.SetName(check, item.Text);
            // UI Automation 的切换也会修改 IsChecked，需要与鼠标和键盘共用持久化入口。
            check.Checked += (_, _) => Update(item with { Completed = true, CompletedUtc = DateTimeOffset.UtcNow });
            check.Unchecked += (_, _) => Update(item with { Completed = false, CompletedUtc = null });
            DockPanel.SetDock(check, Dock.Left);
            row.Children.Add(check);
            var text = new TextBlock { Text = item.Text, TextWrapping = TextWrapping.Wrap,
                TextDecorations = item.Completed ? TextDecorations.Strikethrough : null, Padding = new(1, 2, 0, 2) };
            row.Children.Add(text);
            row.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount != 2 || !row.Children.Contains(text)) return;
                var edit = new TextBox { Text = item.Text, MaxLength = 400 };
                row.Children.Remove(text);
                row.Children.Add(edit);
                edit.Focus();
                edit.SelectAll();
                void Complete(bool keep)
                {
                    if (!row.Children.Contains(edit)) return;
                    row.Children.Remove(edit);
                    row.Children.Add(text);
                    if (keep && edit.Text.Trim() is { Length: > 0 } value) Update(item with { Text = value });
                }
                edit.LostKeyboardFocus += (_, _) => Complete(true);
                edit.KeyDown += (_, key) =>
                {
                    if (key.Key is not (Key.Enter or Key.Escape)) return;
                    key.Handled = true;
                    Complete(key.Key == Key.Enter);
                };
            };
            _rows.Children.Add(row);
        }
    }
}
