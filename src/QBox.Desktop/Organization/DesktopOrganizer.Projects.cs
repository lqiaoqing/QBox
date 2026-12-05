using System.Windows;
using System.Windows.Controls;
using QBox.Core.Organization;
using QBox.Desktop.Organization.Widgets;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer
{
    private StackPanel? _projectList;
    private TextBlock? _emptyProjects;
    private readonly Dictionary<(DesktopProjectKind Kind, Guid Id), ProjectRow> _projectRows = [];

    private void UpdateProjectControls()
    {
        foreach (var (action, button) in _arrangementButtons) button.IsEnabled = CanUseArrangement(action);
        if (_projectList == null) return;
        var projects = DesktopProjects.List(_state);
        var live = projects.Select(project => (project.Kind, project.Id)).ToHashSet();
        foreach (var key in _projectRows.Keys.Where(key => !live.Contains(key)).ToArray())
        {
            _projectList.Children.Remove(_projectRows[key].Panel);
            _projectRows.Remove(key);
        }
        _emptyProjects ??= new TextBlock { Text = "暂无格子、便签或待办。", Margin = new(2, 3, 0, 3) };
        _emptyProjects.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        if (!_projectList.Children.Contains(_emptyProjects)) _projectList.Children.Add(_emptyProjects);
        _emptyProjects.Visibility = projects.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        for (var index = 0; index < projects.Length; index++)
        {
            var project = projects[index];
            var key = (project.Kind, project.Id);
            if (!_projectRows.TryGetValue(key, out var row))
            {
                row = CreateProjectRow(project);
                _projectRows.Add(key, row);
            }
            // 保留正在编辑的输入框，另一行增删或便签正文变化时不丢失草稿和焦点。
            if (_projectList.Children.IndexOf(row.Panel) != index)
            {
                _projectList.Children.Remove(row.Panel);
                _projectList.Children.Insert(index, row.Panel);
            }
            if (row.Project.Title != project.Title) row.Title.Text = project.Title;
            if (row.Project.Hint != project.Hint) row.Hint.Text = project.Hint;
            row.Project = project;
        }
    }

    private ProjectRow CreateProjectRow(DesktopProject project)
    {
        var type = project.Kind switch { DesktopProjectKind.Fence => "格子", DesktopProjectKind.Note => "便签", _ => "待办" };
        var row = new Grid { Margin = new(0, 1, 0, 1) };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        void Add(UIElement child, int column)
        {
            Grid.SetColumn(child, column);
            row.Children.Add(child);
        }

        var badgeLabel = new TextBlock { Text = $"[{type}]", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        badgeLabel.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        Add(new Border { CornerRadius = new(4), Child = badgeLabel, Padding = new(3, 0, 8, 0) }, 0);

        var title = new TextBox { Text = project.Title, MaxLength = 80, Margin = new(0, 3, 8, 3) };
        var hint = new TextBlock { Text = project.Hint, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0, 15, 0), IsHitTestVisible = false };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        void ShowHint() => hint.Visibility = title.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        title.TextChanged += (_, _) => ShowHint();
        ShowHint();
        System.Windows.Automation.AutomationProperties.SetName(title, type + "标题");
        Add(new Grid { Children = { title, hint } }, 1);
        void Rename() => RenameProject(project.Kind, project.Id, title.Text.Trim());
        Add(Button("改名", Rename), 2);
        Add(Button(project.Kind == DesktopProjectKind.Fence ? "解散" : "删除", () => DeleteProject(project.Kind, project.Id)), 3);
        title.KeyDown += (_, args) =>
        {
            if (args.Key != System.Windows.Input.Key.Enter) return;
            args.Handled = true;
            Rename();
        };
        return new(project, row, title, hint);
    }

    private void RenameProject(DesktopProjectKind kind, Guid id, string name)
    {
        if (kind != DesktopProjectKind.Note && name.Length == 0) { Report("请输入标题。"); return; }
        var project = DesktopProjects.List(_state).FirstOrDefault(item => item.Kind == kind && item.Id == id);
        if (project == null || project.Title == name || !Save(DesktopProjects.Rename(_state, kind, id, name))) return;
        if (kind == DesktopProjectKind.Fence) Present();
        else if (kind == DesktopProjectKind.Note && _widgetWindows.GetValueOrDefault("note-" + id) is StickyNoteWindow note)
            note.PresentTitle(name);
        else if (kind == DesktopProjectKind.Todo && _widgetWindows.GetValueOrDefault("todo-" + id) is TodoWidgetWindow todo)
            todo.PresentTitle(name);
        UpdateProjectControls();
    }

    private void DeleteProject(DesktopProjectKind kind, Guid id)
    {
        if (kind == DesktopProjectKind.Fence) { Dissolve(id); return; }
        var hasContent = kind == DesktopProjectKind.Note
            ? (_widgetWindows.GetValueOrDefault("note-" + id) as StickyNoteWindow)?.HasUserContent ??
                Widgets.Notes.Any(note => note.Id == id && DesktopWidgetsConfig.HasNoteContent(note))
            : (_widgetWindows.GetValueOrDefault("todo-" + id) as TodoWidgetWindow)?.HasUserContent ??
                Widgets.Todos.Any(todo => todo.Id == id && todo.Items.Length != 0);
        if (hasContent && MessageBox.Show(_owner, kind == DesktopProjectKind.Note ? "删除这张便签？" : "删除这个待办清单？",
            "删除桌面项目", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (Save(DesktopProjects.Remove(_state, kind, id))) SyncWidgets();
    }

    private sealed class ProjectRow(DesktopProject project, Grid panel, TextBox title, TextBlock hint)
    {
        internal DesktopProject Project { get; set; } = project;
        internal Grid Panel { get; } = panel;
        internal TextBox Title { get; } = title;
        internal TextBlock Hint { get; } = hint;
    }
}
