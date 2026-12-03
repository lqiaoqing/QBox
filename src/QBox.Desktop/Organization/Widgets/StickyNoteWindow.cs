using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using QBox.Core.Organization;

namespace QBox.Desktop.Organization.Widgets;

internal sealed class StickyNoteWindow : DesktopWidgetWindow
{
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly TextBox _title;
    private readonly TextBox _content;
    private readonly Action<DesktopStickyNote> _save;
    private DesktopStickyNote _note;

    internal StickyNoteWindow(DesktopStickyNote note, Action<DesktopStickyNote> save,
        Action<DesktopWidgetPlacement> position, Func<IReadOnlyList<FenceBounds>> neighbors, Action hide, Action delete)
        : base("桌面便签", note.Placement, Tint(note.Color), position, neighbors, hide)
    {
        _note = note;
        _save = save;
        var root = new DockPanel();
        _title = new TextBox { Text = note.Title, MaxLength = 80, ToolTip = "便签标题", Padding = new(3),
            Margin = new(0, 0, 0, 5) };
        System.Windows.Automation.AutomationProperties.SetName(_title, "便签标题");
        DockPanel.SetDock(_title, Dock.Top);
        root.Children.Add(_title);
        var tools = new DockPanel();
        var colors = new ComboBox { MinWidth = 84, ItemsSource = new[] { "浅黄", "淡蓝", "暖灰", "深色" },
            SelectedIndex = (int)note.Color, Margin = new(0, 5, 0, 0), ToolTip = "便签颜色" };
        colors.SelectionChanged += (_, _) =>
        {
            if (colors.SelectedIndex < 0) return;
            _note = _note with { Color = (NoteColor)colors.SelectedIndex };
            SetTint(Tint(_note.Color));
            Persist();
        };
        tools.Children.Add(colors);
        var remove = MakeButton("删除便签", () =>
        {
            if (MessageBox.Show(this, "删除这张便签？", "桌面便签", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                _debounce.Stop();
                delete();
            }
        });
        DockPanel.SetDock(remove, Dock.Right);
        tools.Children.Insert(0, remove);
        DockPanel.SetDock(tools, Dock.Bottom);
        root.Children.Add(tools);
        _content = new TextBox { Text = note.Content, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxLength = 50000,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(4), BorderThickness = new(0),
            Background = new SolidColorBrush(Color.FromArgb(195, 255, 255, 255)) };
        System.Windows.Automation.AutomationProperties.SetName(_content, "便签内容");
        root.Children.Add(_content);
        Body = root;
        _title.TextChanged += (_, _) => Schedule();
        _content.TextChanged += (_, _) => Schedule();
        _debounce.Tick += (_, _) => Persist();
        // 隐藏或退出时立即提交未到防抖期限的文本。
        Closed += (_, _) => { if (_debounce.IsEnabled) Persist(); };
    }

    private void Schedule()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    private void Persist()
    {
        _debounce.Stop();
        _note = _note with { Title = _title.Text, Content = _content.Text, UpdatedUtc = DateTimeOffset.UtcNow };
        _save(_note);
    }

    private static Color Tint(NoteColor theme) => theme switch
    {
        NoteColor.Sky => Color.FromRgb(216, 235, 249), NoteColor.Gray => Color.FromRgb(233, 227, 221),
        NoteColor.Dark => Color.FromRgb(43, 49, 62), _ => Color.FromRgb(253, 239, 186)
    };
}
