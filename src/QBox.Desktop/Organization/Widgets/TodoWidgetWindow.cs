using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QBox.Core.Organization;

namespace QBox.Desktop.Organization.Widgets;

/// <summary>
/// 轻量磨砂玻璃桌面待办清单：胶囊快速输入、行内双击编辑、悬停删除单项与完成计数。
/// </summary>
internal sealed class TodoWidgetWindow : DesktopWidgetWindow
{
    private DesktopTodoList _list;
    private readonly Action<DesktopTodoList> _save;
    private readonly StackPanel _rows = new();
    private readonly TextBlock _count = new() { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _inputPill = new() { CornerRadius = new(8), BorderThickness = new(1), Padding = new(8, 3, 4, 3), Margin = new(0, 0, 0, 8) };
    private readonly TextBox _input = new() { MaxLength = 400, BorderThickness = new(0), Background = Brushes.Transparent, VerticalContentAlignment = VerticalAlignment.Center, FontSize = 12.5 };
    private readonly TextBlock _inputHint = new() { Text = "添加新待办，按 Enter…", FontSize = 12.5, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _showCompleted = new() { Content = "显示已完成", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
    private Button? _addBtn;
    private Button? _clearBtn;

    internal TodoWidgetWindow(DesktopTodoList list, Action<DesktopTodoList> save,
        Action<DesktopWidgetPlacement> position, Func<IReadOnlyList<FenceBounds>> neighbors, Action delete,
        SnapGuideWindow? guides = null)
        : base(list.Title, list.Placement, Color.FromRgb(26, 32, 42), position, neighbors, delete, guides, "删除待办")
    {
        _list = list;
        _save = save;
        var root = new DockPanel();

        // 顶部胶囊输入栏。
        var inputRow = new Grid();
        inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        System.Windows.Automation.AutomationProperties.SetName(_input, "添加任务");
        void Add()
        {
            if (_input.Text.Trim() is not { Length: > 0 } text) return;
            Edit(_list with { Items = [.. _list.Items, new(Guid.NewGuid(), text, false, DateTimeOffset.UtcNow)] });
            _input.Clear();
            _input.Focus();
        }
        _input.TextChanged += (_, _) =>
            _inputHint.Visibility = string.IsNullOrEmpty(_input.Text) ? Visibility.Visible : Visibility.Collapsed;
        _input.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Add(); } };
        var textWrap = new Grid();
        textWrap.Children.Add(_inputHint);
        textWrap.Children.Add(_input);
        inputRow.Children.Add(textWrap);

        _addBtn = CreateVectorButton("M 3,7 H 11 M 7,3 V 11", "添加待办", Add);
        Grid.SetColumn(_addBtn, 1);
        inputRow.Children.Add(_addBtn);
        _inputPill.Child = inputRow;
        DockPanel.SetDock(_inputPill, Dock.Top);
        root.Children.Add(_inputPill);

        // 底部精简控制栏。
        var footer = new DockPanel { Margin = new(0, 8, 0, 0) };
        _showCompleted.IsChecked = list.ShowCompleted;
        _showCompleted.Checked += (_, _) => Edit(_list with { ShowCompleted = true });
        _showCompleted.Unchecked += (_, _) => Edit(_list with { ShowCompleted = false });
        _clearBtn = CreateVectorButton("M 2.5,3.5 H 11.5 M 5,3.5 V 2 H 9 V 3.5 M 4,3.5 L 4.5,12 H 9.5 L 10,3.5", "清理已完成项",
            () => Edit(_list with { Items = _list.Items.Where(item => !item.Completed).ToArray() }));
        DockPanel.SetDock(_clearBtn, Dock.Right);
        DockPanel.SetDock(_count, Dock.Right);
        _count.Margin = new(0, 0, 6, 0);
        footer.Children.Add(_clearBtn);
        footer.Children.Add(_count);
        footer.Children.Add(_showCompleted);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        root.Children.Add(new ScrollViewer { Content = _rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Body = root;
        OnTintApplied();
        Refresh();
    }

    protected override void OnTintApplied()
    {
        if (_inputPill == null) return;
        _inputPill.Background = SubtleSurfaceBrush;
        _inputPill.BorderBrush = SubtleBorderBrush;
        _input.Foreground = InkBrush;
        _input.CaretBrush = InkBrush;
        _inputHint.Foreground = MutedInkBrush;
        _count.Foreground = MutedInkBrush;
        _showCompleted.Foreground = MutedInkBrush;
        if (_addBtn != null) _addBtn.Foreground = InkBrush;
        if (_clearBtn != null) _clearBtn.Foreground = MutedInkBrush;
        Refresh();
    }

    internal bool HasUserContent => _list.Items.Length != 0 || !string.IsNullOrWhiteSpace(_input.Text);

    internal void PresentTitle(string title)
    {
        _list = _list with { Title = title };
        SetWidgetTitle(title);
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

    private void Delete(Guid id) => Edit(_list with
    {
        Items = _list.Items.Where(candidate => candidate.Id != id).ToArray()
    });

    private void Refresh()
    {
        _rows.Children.Clear();
        _count.Text = $"{_list.Items.Count(item => item.Completed)} / {_list.Items.Length}";
        foreach (var item in _list.Items.Where(item => _list.ShowCompleted || !item.Completed)
                     .OrderBy(item => item.Completed))
        {
            var row = new DockPanel { Margin = new(0, 2, 0, 2), Background = Brushes.Transparent };
            var check = new CheckBox { IsChecked = item.Completed, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 7, 0) };
            System.Windows.Automation.AutomationProperties.SetName(check, item.Text);
            check.Checked += (_, _) => Update(item with { Completed = true, CompletedUtc = DateTimeOffset.UtcNow });
            check.Unchecked += (_, _) => Update(item with { Completed = false, CompletedUtc = null });

            var remove = CreateVectorButton("M 3.5,3.5 L 10.5,10.5 M 10.5,3.5 L 3.5,10.5", "删除该任务", () => Delete(item.Id));
            remove.Foreground = MutedInkBrush;
            remove.Opacity = 0;
            row.MouseEnter += (_, _) => remove.Opacity = 1;
            row.MouseLeave += (_, _) => remove.Opacity = 0;

            DockPanel.SetDock(check, Dock.Left);
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(check);
            row.Children.Add(remove);

            var text = new TextBlock
            {
                Text = item.Text,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = item.Completed ? MutedInkBrush : InkBrush,
                TextDecorations = item.Completed ? TextDecorations.Strikethrough : null,
                Padding = new(0, 2, 4, 2)
            };
            row.Children.Add(text);
            row.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount != 2 || !row.Children.Contains(text)) return;
                var edit = new TextBox
                {
                    Text = item.Text,
                    MaxLength = 400,
                    Foreground = InkBrush,
                    CaretBrush = InkBrush,
                    Background = SubtleSurfaceBrush,
                    BorderBrush = SubtleBorderBrush,
                    BorderThickness = new(1),
                    Padding = new(4, 1, 4, 1)
                };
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
