using System.Windows;
using System.Windows.Controls;
using QBox.Core.Organization;
using QBox.Desktop.Organization.Widgets;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer
{
    private StackPanel? _projectList;
    private TextBlock? _projectCount;
    private TextBlock? _emptyProjects;
    private readonly Dictionary<(DesktopProjectKind Kind, Guid Id), ProjectRow> _projectRows = [];

    private void UpdateProjectControls()
    {
        if (_projectList == null) return;
        var active = _state.Enabled;
        _organizeButton!.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        _newProjectButton!.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        _restoreButton!.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        _useWindowsPositionsButton!.Visibility = _state.HasLayout ? Visibility.Visible : Visibility.Collapsed;
        _inactiveWidgetButton!.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        _arrangementStatus!.Text = active ? "● 已整理" : _state.HasLayout ? "● 已还原 · 布局已保存" : "● 未整理";
        UpdateLayoutControls();

        var projects = DesktopProjects.List(_state);
        _projectCount!.Text = $"{projects.Length} 项";
        var counts = _state.Assignments.CountBy(item => item.BoxId).ToDictionary();
        var live = projects.Select(project => (project.Kind, project.Id)).ToHashSet();
        foreach (var key in _projectRows.Keys.Where(key => !live.Contains(key)).ToArray())
        {
            _projectList.Children.Remove(_projectRows[key].Panel);
            _projectRows.Remove(key);
        }
        _emptyProjects ??= new TextBlock { Text = "暂无格子、便签或待办。", Margin = new(14, 12, 14, 12) };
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
            // 原位更新已有行，保留当前操作按钮的焦点。
            if (_projectList.Children.IndexOf(row.Panel) != index)
            {
                _projectList.Children.Remove(row.Panel);
                _projectList.Children.Insert(index, row.Panel);
            }
            row.Title.Text = string.IsNullOrWhiteSpace(project.Title) ? "未命名便签" : project.Title;
            row.Hint.Text = project.Kind switch
            {
                DesktopProjectKind.Fence => $"格子 · {counts.GetValueOrDefault(project.Id)} 个项目",
                DesktopProjectKind.Note => "便签",
                _ => "待办"
            };
            DescribeButton(row.Actions, $"管理{row.Title.Text}");
        }
    }

    private ProjectRow CreateProjectRow(DesktopProject project)
    {
        var row = new DockPanel { Margin = new(14, 6, 6, 6), MinHeight = 42 };
        var glyph = new TextBlock
        {
            Text = project.Kind switch { DesktopProjectKind.Fence => "\uE8B7", DesktopProjectKind.Note => "\uE70B", _ => "\uE73A" },
            FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
            FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "WarmAccent");
        var icon = new Border { Width = 34, Height = 34, CornerRadius = new(7), Child = glyph,
            Margin = new(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(Border.BackgroundProperty, "WarmShell");
        row.Children.Add(icon);

        var actions = MenuButton("···", "管理桌面项目", () =>
        [
            MenuAction("改名…", () =>
            {
                // 打开菜单时项目可能已被桌面窗口改名，使用最新标题作为初始值。
                var current = DesktopProjects.List(_state).FirstOrDefault(item => item.Kind == project.Kind && item.Id == project.Id);
                if (current != null && AskName("改名", "项目名称", current.Title) is { } name)
                    RenameProject(current.Kind, current.Id, name);
            }),
            MenuAction(project.Kind == DesktopProjectKind.Fence ? "解散格子" : "删除",
                () => DeleteProject(project.Kind, project.Id))
        ]);
        DockPanel.SetDock(actions, Dock.Right);
        row.Children.Add(actions);
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock { FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        title.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
        var hint = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        labels.Children.Add(title);
        labels.Children.Add(hint);
        row.Children.Add(labels);

        var border = new Border { Child = row, BorderThickness = new(0, 1, 0, 0) };
        border.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        return new(border, title, hint, actions);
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

    private sealed record ProjectRow(Border Panel, TextBlock Title, TextBlock Hint, Button Actions);
}
