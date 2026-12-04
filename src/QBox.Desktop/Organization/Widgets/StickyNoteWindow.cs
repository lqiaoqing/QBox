using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using QBox.Core.Organization;

namespace QBox.Desktop.Organization.Widgets;

/// <summary>
/// 一体化半透明桌面便签：无框输入、4 色圆点主题切换、防抖自动持久化。
/// </summary>
internal sealed class StickyNoteWindow : DesktopWidgetWindow
{
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly TextBox _title;
    private readonly TextBlock _titleHint;
    private readonly TextBox _content;
    private readonly TextBlock _contentHint;
    private readonly Action<DesktopStickyNote> _save;
    private readonly Action _delete;
    private readonly StackPanel _colorDots = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private Button? _deleteButton;
    private DesktopStickyNote _note;

    internal StickyNoteWindow(DesktopStickyNote note, Action<DesktopStickyNote> save,
        Action<DesktopWidgetPlacement> position, Func<IReadOnlyList<FenceBounds>> neighbors, Action hide, Action delete,
        SnapGuideWindow? guides = null)
        : base("桌面便签", note.Placement, Tint(note.Color), position, neighbors, hide, guides)
    {
        _note = note;
        _save = save;
        _delete = delete;

        var root = new DockPanel();

        // 标题输入（无白框，融入便签质感）。
        var titleGrid = new Grid { Margin = new(0, 0, 0, 6) };
        _titleHint = new TextBlock { Text = "输入标题…", FontSize = 13, FontWeight = FontWeights.SemiBold, IsHitTestVisible = false };
        _title = new TextBox
        {
            Text = note.Title,
            MaxLength = 80,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Background = Brushes.Transparent,
            BorderThickness = new(0),
            Padding = new(0, 2, 0, 2)
        };
        System.Windows.Automation.AutomationProperties.SetName(_title, "便签标题");
        _titleHint.Visibility = string.IsNullOrEmpty(note.Title) ? Visibility.Visible : Visibility.Collapsed;
        titleGrid.Children.Add(_titleHint);
        titleGrid.Children.Add(_title);
        DockPanel.SetDock(titleGrid, Dock.Top);
        root.Children.Add(titleGrid);

        // 底部色点选择器 + 删除按钮。
        var footer = new DockPanel { Margin = new(0, 6, 0, 0) };
        foreach (var theme in new[] { NoteColor.Sand, NoteColor.Sky, NoteColor.Gray, NoteColor.Dark })
        {
            var color = Tint(theme);
            var dot = new Ellipse
            {
                Width = 14,
                Height = 14,
                Fill = new SolidColorBrush(color),
                StrokeThickness = 1.5,
                Cursor = Cursors.Hand,
                Margin = new(0, 0, 7, 0),
                Tag = theme,
                ToolTip = theme switch { NoteColor.Sky => "淡蓝", NoteColor.Gray => "暖灰", NoteColor.Dark => "深色", _ => "浅黄" }
            };
            dot.MouseLeftButtonUp += (_, _) =>
            {
                _note = _note with { Color = theme };
                SetTint(Tint(theme));
                Persist();
            };
            _colorDots.Children.Add(dot);
        }
        _deleteButton = CreateVectorButton("M 2.5,3.5 H 11.5 M 5,3.5 V 2 H 9 V 3.5 M 4,3.5 L 4.5,12 H 9.5 L 10,3.5", "删除便签", () =>
        {
            if (MessageBox.Show(this, "删除这张便签？", "桌面便签", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                _debounce.Stop();
                _delete();
            }
        });
        DockPanel.SetDock(_deleteButton, Dock.Right);
        footer.Children.Add(_deleteButton);
        footer.Children.Add(_colorDots);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        // 多行正文区。
        var contentGrid = new Grid();
        _contentHint = new TextBlock { Text = "记点什么…", FontSize = 12.5, IsHitTestVisible = false, Margin = new(2, 2, 0, 0) };
        _content = new TextBox
        {
            Text = note.Content,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxLength = 50000,
            FontSize = 12.5,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new(0, 2, 0, 2),
            BorderThickness = new(0),
            Background = Brushes.Transparent
        };
        System.Windows.Automation.AutomationProperties.SetName(_content, "便签内容");
        _contentHint.Visibility = string.IsNullOrEmpty(note.Content) ? Visibility.Visible : Visibility.Collapsed;
        contentGrid.Children.Add(_contentHint);
        contentGrid.Children.Add(_content);
        root.Children.Add(contentGrid);

        Body = root;
        _title.TextChanged += (_, _) =>
        {
            _titleHint.Visibility = string.IsNullOrEmpty(_title.Text) ? Visibility.Visible : Visibility.Collapsed;
            Schedule();
        };
        _content.TextChanged += (_, _) =>
        {
            _contentHint.Visibility = string.IsNullOrEmpty(_content.Text) ? Visibility.Visible : Visibility.Collapsed;
            Schedule();
        };
        _debounce.Tick += (_, _) => Persist();
        Closed += (_, _) => { if (_debounce.IsEnabled) Persist(); };
        OnTintApplied();
    }

    protected override void OnTintApplied()
    {
        if (_title == null) return;
        _title.Foreground = InkBrush;
        _title.CaretBrush = InkBrush;
        _titleHint.Foreground = MutedInkBrush;
        _content.Foreground = InkBrush;
        _content.CaretBrush = InkBrush;
        _contentHint.Foreground = MutedInkBrush;
        if (_deleteButton != null) _deleteButton.Foreground = MutedInkBrush;
        foreach (var dot in _colorDots.Children.OfType<Ellipse>())
        {
            var selected = dot.Tag is NoteColor c && c == _note.Color;
            dot.Stroke = selected ? InkBrush : SubtleBorderBrush;
            dot.StrokeThickness = selected ? 2 : 1;
        }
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
        NoteColor.Sky => Color.FromRgb(210, 232, 248),
        NoteColor.Gray => Color.FromRgb(230, 224, 218),
        NoteColor.Dark => Color.FromRgb(32, 38, 48),
        _ => Color.FromRgb(252, 236, 178)
    };
}
