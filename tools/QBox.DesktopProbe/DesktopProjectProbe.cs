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
            Button Row(string title) => Find<Button>(panel).Single(button => AutomationProperties.GetName(button) == $"管理{title}");
            Button Action(string label) => Find<Button>(panel).Single(button => Equals(button.Content, label));
            ContextMenu OpenMenu(Button button)
            {
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                var menu = button.ContextMenu!;
                menu.IsOpen = false;
                return menu;
            }
            void ClickMenu(Button button, string label)
            {
                var item = OpenMenu(button).Items.OfType<MenuItem>().Single(entry => Equals(entry.Header, label));
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
            void Check(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }

            Check(Action("一键整理桌面").Visibility == Visibility.Collapsed &&
                Action("＋ 新建 ▾").Visibility == Visibility.Visible, "开启整理后未切换主操作");
            Check(OpenMenu(Action("＋ 新建 ▾")).Items.Count == 3, "新建菜单缺少项目类型");
            var noteRow = Row("未命名便签");
            Check(OpenMenu(noteRow).Items.OfType<MenuItem>().Any(item => Equals(item.Header, "改名…")), "项目菜单缺少改名入口");
            type.GetMethod("RenameProject", members)!.Invoke(organizer, [DesktopProjectKind.Note, note.Id, "便签改名"]);
            Check(Current().Widgets!.Notes.Single().Title == "便签改名" && ReferenceEquals(noteRow, Row("便签改名")),
                "便签改名没有同步到原行和配置");
            ClickMenu(Row("空待办"), "删除");
            Check(Current().Widgets!.Todos.Length == 0 && ReferenceEquals(noteRow, Row("便签改名")), "删除待办时重建了其他项目行");

            stateField.SetValue(organizer, Current() with
            {
                Widgets = Current().Widgets! with { Todos = [todo with { Title = "新待办" }] }
            });
            type.GetMethod("UpdateProjectControls", members)!.Invoke(organizer, null);
            var todoRow = Row("新待办");
            ClickMenu(Row("第一个格子"), "解散格子");
            Check(Current().Fences.Length == 0 && ReferenceEquals(todoRow, Row("新待办")), "解散格子影响了别的项目");
            var backups = OpenMenu(Find<Button>(panel).Single(button => AutomationProperties.GetName(button) == "布局与备份的更多操作"));
            Check(backups.Items.OfType<MenuItem>().Count(item => Equals(item.Header, "导出布局…") || Equals(item.Header, "导入布局…")) == 2,
                "布局菜单缺少导入或导出入口");
            var settings = new StackPanel();
            type.GetMethod("BuildSettings", members)!.Invoke(organizer, [settings]);
            foreach (var label in new[] { "登录 Windows 时启动 QBox", "整理快捷键", "显示桌面助手", "天气城市" })
                Check(Find<TextBlock>(settings).Any(item => item.Text == label) &&
                    !Find<TextBlock>(panel).Any(item => item.Text == label), "桌面整理设置迁移失败：" + label);
            panel.Measure(new Size(410, 520));
            panel.Arrange(new Rect(0, 0, 410, 520));
            panel.UpdateLayout();
            foreach (var label in new[] { "保存当前布局", "切换布局 ▾" })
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
