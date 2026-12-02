using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using QBox.Core.Organization;
using QBox.Windows;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer
{
    private void AddLayoutControls(Panel page)
    {
        var actions = new WrapPanel();
        var layouts = _state.Layouts ?? [];
        var choices = new ComboBox { ItemsSource = layouts, DisplayMemberPath = nameof(DesktopLayout.Name), MinWidth = 135,
            SelectedIndex = layouts.Length == 0 ? -1 : 0, Margin = new Thickness(0, 3, 8, 5) };
        actions.Children.Add(Button("保存为布局…", () =>
        {
            if (Prompt("布局名称", "") is not { } name) return;
            if (layouts.Any(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                Report("已有同名布局，请使用另一个名称。");
                return;
            }
            if (Update(_state with { Layouts = [.. layouts, new DesktopLayout(name, _state.Boxes)] }))
                Report($"已保存布局「{name}」。");
        }));
        if (layouts.Length != 0)
        {
            actions.Children.Add(choices);
            actions.Children.Add(Button("切换布局", () =>
            {
                if (choices.SelectedItem is DesktopLayout selected &&
                    MessageBox.Show(_owner, "切换会替换当前格子的布局。请先保存要保留的布局。", "切换布局",
                        MessageBoxButton.OKCancel) == MessageBoxResult.OK)
                    ReplaceLayout(_state with { Boxes = selected.Boxes });
            }));
            actions.Children.Add(Button("删除布局", () =>
            {
                if (choices.SelectedItem is DesktopLayout selected)
                    Update(_state with { Layouts = layouts.Where(item => item != selected).ToArray() });
            }));
        }
        actions.Children.Add(Button("导出布局…", ExportLayout));
        actions.Children.Add(Button("导入布局…", ImportLayout));
        page.Children.Add(actions);
    }

    private void ExportLayout()
    {
        var dialog = new SaveFileDialog { Filter = "QBox 桌面布局 (*.json)|*.json", FileName = "QBox-桌面布局.json" };
        if (dialog.ShowDialog(_owner) != true) return;
        if (string.Equals(dialog.FileName, _statePath, StringComparison.OrdinalIgnoreCase))
        {
            Report("请选择桌面整理配置之外的导出位置。");
            return;
        }
        try
        {
            DesktopStore.WriteJson(dialog.FileName, new DesktopLayoutExport(1, _state.Groups, _state.Boxes, _state.Layouts ?? []));
            Report("已导出布局和项目分组。");
        }
        catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error)) { Report(error.Message); }
    }

    private void ImportLayout()
    {
        var dialog = new OpenFileDialog { Filter = "QBox 桌面布局 (*.json)|*.json" };
        if (dialog.ShowDialog(_owner) != true) return;
        try
        {
            if (new FileInfo(dialog.FileName).Length > 16 * 1024 * 1024) throw new InvalidDataException("布局文件过大");
            var imported = JsonSerializer.Deserialize<DesktopLayoutExport>(File.ReadAllBytes(dialog.FileName), Json);
            if (imported is not { Version: 1, Groups: not null, Boxes: not null, Layouts: not null } ||
                !ValidLayout(imported.Groups, imported.Boxes, imported.Layouts))
                throw new InvalidDataException("不能识别此 QBox 布局文件");
            if (MessageBox.Show(_owner,
                    $"导入 {imported.Groups.Length} 个项目分组和 {imported.Boxes.Length} 个格子？当前分组和布局会被替换。",
                    "导入布局", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            ReplaceLayout(_state with { Groups = imported.Groups, Boxes = imported.Boxes, Layouts = imported.Layouts });
        }
        catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error) || error is JsonException) { Report(error.Message); }
    }

    private void ReplaceLayout(DesktopOrganization next)
    {
        if (!Save(next)) return;
        foreach (var window in _windows.Values) window.Close();
        _windows.Clear();
        SyncWindows();
        RefreshPage();
    }

    private static bool ValidLayout(DesktopGroup[] groups, DesktopBox[] boxes, DesktopLayout[] layouts)
    {
        if (groups.Any(group => group is not { Name.Length: > 0, Items: not null } ||
                group.Items.Any(item => item is not { Name.Length: > 0, Target.Length: > 0 })) ||
            groups.Select(group => group.Id).Distinct().Count() != groups.Length || !ValidBoxes(boxes))
            return false;
        return layouts.All(layout => layout is { Name.Length: > 0, Boxes: not null } && ValidBoxes(layout.Boxes)) &&
            layouts.Select(layout => layout.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == layouts.Length;

        bool ValidBoxes(DesktopBox[] list) => list.All(box => box is { Name.Length: > 0 } &&
            double.IsFinite(box.Width) && box.Width >= 190 && box.Width <= 20000 &&
            double.IsFinite(box.Height) && box.Height >= 114 && box.Height <= 20000 &&
            double.IsFinite(box.Left) && Math.Abs(box.Left) <= 20000 && double.IsFinite(box.Top) && Math.Abs(box.Top) <= 20000 &&
            (box.GroupId is { } groupId ? box.Folder == null && groups.Any(group => group.Id == groupId)
                : !string.IsNullOrWhiteSpace(box.Folder) && Path.IsPathFullyQualified(box.Folder))) &&
            list.Select(box => box.Id).Distinct().Count() == list.Length;
    }
}
