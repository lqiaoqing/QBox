using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using QBox.Core.Organization;
using QBox.Desktop;

internal static class DesktopProjectProbe
{
    internal static void Run(MainWindow owner)
    {
        var directory = Directory.CreateTempSubdirectory("qbox-desktop-projects-");
        try
        {
            const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var type = typeof(MainWindow).Assembly.GetType("QBox.Desktop.Organization.DesktopOrganizer", true)!;
            using var organizer = (IDisposable)Activator.CreateInstance(type, members, null,
                [owner, directory.FullName, (Action<Exception>)(error => throw new InvalidDataException("项目管理无法保存", error)),
                    (Func<string, bool>)(_ => true)], null)!;
            var stateField = type.GetField("_state", members)!;
            DesktopOrganizerState Current() => (DesktopOrganizerState)stateField.GetValue(organizer)!;
            var fence = new DesktopFence(Guid.NewGuid(), "第一个格子");
            var position = new DesktopWidgetPlacement(null, 0, 0, 240, 220);
            var note = new DesktopStickyNote(Guid.NewGuid(), "", "", NoteColor.Sand, position, DateTimeOffset.UnixEpoch);
            var todo = new DesktopTodoList(Guid.NewGuid(), "空待办", [], position);
            stateField.SetValue(organizer, DesktopOrganizerState.Empty with { Enabled = true, Fences = [fence], HasLayout = true,
                Widgets = DesktopWidgetsConfig.Empty with { Notes = [note], Todos = [todo] } });
            // 使用同一套面板和持久化入口，避免把探针窗口或便签挂到当前 Explorer。
            type.GetField("_hidden", members)!.SetValue(organizer, true);
            var panel = (ScrollViewer)type.GetMethod("Build", members)!.Invoke(organizer, null)!;
            IEnumerable<T> Find<T>(DependencyObject node) where T : DependencyObject
            {
                if (node is T match) yield return match;
                foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                    foreach (var matchChild in Find<T>(child)) yield return matchChild;
            }
            TextBox Title(string kind) => Find<TextBox>(panel).Single(input => AutomationProperties.GetName(input) == kind + "标题");
            Button ActionInRow(TextBox input, string label) =>
                Find<Button>(LogicalTreeHelper.GetParent(LogicalTreeHelper.GetParent(input))).Single(button => Equals(button.Content, label));
            void Click(TextBox input, string label) => ActionInRow(input, label).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            void Check(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
            var editor = Title("便签");
            editor.Text = "便签改名";
            Click(editor, "改名");
            Check(Current().Widgets!.Notes.Single().Title == "便签改名" && ReferenceEquals(editor, Title("便签")), "便签改名没有同步到原行和配置");
            editor.Text = "待保存的草稿";
            Click(Title("待办"), "删除");
            Check(Current().Widgets!.Todos.Length == 0 && editor.Text == "待保存的草稿", "删除待办时重建了其他编辑行");

            stateField.SetValue(organizer, Current() with
            {
                Widgets = Current().Widgets! with { Todos = [todo with { Title = "新待办" }] }
            });
            type.GetMethod("UpdateProjectControls", members)!.Invoke(organizer, null);
            Check(Title("待办").Text == "新待办", "新增待办未进入统一管理列表");
            Click(Title("格子"), "解散");
            Check(Current().Fences.Length == 0 && Title("待办").Text == "新待办", "解散格子影响了别的项目");
            panel.Measure(new Size(410, 520));
            panel.Arrange(new Rect(0, 0, 410, 520));
            panel.UpdateLayout();
            foreach (var label in new[] { "保存当前布局", "导出布局…", "导入布局…" })
            {
                var button = Find<Button>(panel).Single(item => Equals(item.Content, label));
                Check(button.ActualWidth > 0 && button.TranslatePoint(new Point(button.ActualWidth, 0), panel).X <= 410,
                    "窄窗口裁切布局操作：" + label);
            }
        }
        finally
        {
            foreach (var file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }
}
