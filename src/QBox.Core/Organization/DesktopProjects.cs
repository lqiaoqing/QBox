namespace QBox.Core.Organization;

public enum DesktopProjectKind { Fence, Note, Todo }

public sealed record DesktopProject(Guid Id, DesktopProjectKind Kind, string Title, string Hint = "");

public static class DesktopProjects
{
    public static DesktopProject[] List(DesktopOrganizerState state)
    {
        var widgets = state.Widgets ?? DesktopWidgetsConfig.Empty;
        return
        [
            .. state.Fences.Select(fence => new DesktopProject(fence.Id, DesktopProjectKind.Fence, fence.Name)),
            .. widgets.Notes.Select(note => new DesktopProject(note.Id, DesktopProjectKind.Note, note.Title, NoteHint(note.Content))),
            .. widgets.Todos.Select(todo => new DesktopProject(todo.Id, DesktopProjectKind.Todo, todo.Title))
        ];
    }

    public static DesktopOrganizerState Rename(DesktopOrganizerState state, DesktopProjectKind kind, Guid id, string title)
    {
        var widgets = state.Widgets ?? DesktopWidgetsConfig.Empty;
        return kind switch
        {
            DesktopProjectKind.Fence => state with { Fences = state.Fences.Select(fence => fence.Id == id ? fence with { Name = title } : fence).ToArray() },
            DesktopProjectKind.Note => state with { Widgets = widgets with
            {
                Notes = widgets.Notes.Select(note => note.Id == id ? note with { Title = title, UpdatedUtc = DateTimeOffset.UtcNow } : note).ToArray()
            } },
            DesktopProjectKind.Todo => state with { Widgets = widgets with
            {
                Todos = widgets.Todos.Select(todo => todo.Id == id ? todo with { Title = title } : todo).ToArray()
            } },
            _ => state
        };
    }

    public static DesktopOrganizerState Remove(DesktopOrganizerState state, DesktopProjectKind kind, Guid id)
    {
        var widgets = state.Widgets ?? DesktopWidgetsConfig.Empty;
        return kind switch
        {
            DesktopProjectKind.Fence => state with
            {
                Fences = state.Fences.Where(fence => fence.Id != id).ToArray(),
                Assignments = state.Assignments.Where(item => item.BoxId != id).ToArray()
            },
            DesktopProjectKind.Note => state with { Widgets = widgets with { Notes = widgets.Notes.Where(note => note.Id != id).ToArray() } },
            DesktopProjectKind.Todo => state with { Widgets = widgets with { Todos = widgets.Todos.Where(todo => todo.Id != id).ToArray() } },
            _ => state
        };
    }

    private static string NoteHint(string content)
    {
        foreach (var line in content.Split('\n'))
            if (line.Trim() is { Length: > 0 } text) return text.Length <= 32 ? text : text[..32] + "…";
        return "便签标题";
    }
}
