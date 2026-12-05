using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using QBox.Core.Organization;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer
{
    private FrameworkElement BuildLayoutControls()
    {
        var panel = new StackPanel();
        var saveRow = new WrapPanel();
        var actions = new WrapPanel();
        var transfer = new WrapPanel();
        var layouts = new ComboBox { DisplayMemberPath = nameof(DesktopSavedSnapshot.Name), MinWidth = 140,
            Margin = new Thickness(0, 4, 8, 4) };
        var name = new TextBox { MinWidth = 120, MaxLength = 80, ToolTip = "输入要保存的布局名称",
            Margin = new Thickness(0, 4, 8, 4) };
        System.Windows.Automation.AutomationProperties.SetName(name, "布局名称");
        void Refresh()
        {
            layouts.ItemsSource = _state.SavedLayouts;
            layouts.SelectedIndex = layouts.Items.Count - 1;
            actions.Visibility = layouts.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        Refresh();
        saveRow.Children.Add(name);
        saveRow.Children.Add(Button("保存当前布局", () =>
        {
            if (!_state.HasLayout) { Report("先完成一次桌面整理再保存布局。"); return; }
            if (name.Text.Trim() is not { Length: > 0 } label) { Report("请输入布局名称。"); return; }
            if (_state.SavedLayouts.Any(item => item.Name.Equals(label, StringComparison.OrdinalIgnoreCase)))
            { Report("已有同名布局。"); return; }
            if (!Save(_state with { SavedLayouts = [.. _state.SavedLayouts, _state.CaptureLayout(label)] })) return;
            Refresh();
            name.Clear();
            Report($"已保存「{label}」。");
        }));
        actions.Children.Add(layouts);
        actions.Children.Add(Button("切换布局", () =>
        {
            if (!CanApplyLayout() || layouts.SelectedItem is not DesktopSavedSnapshot selected || !Save(WithLivePositions(_state.WithLayout(selected)))) return;
            SyncNativeOverlay(_state);
            Present();
            Arrange();
            UpdateBoxControls();
            Report($"已切换到「{selected.Name}」。");
        }));
        actions.Children.Add(Button("删除快照", () =>
        {
            if (layouts.SelectedItem is DesktopSavedSnapshot selected &&
                Save(_state with { SavedLayouts = _state.SavedLayouts.Where(item => item != selected).ToArray() }))
                Refresh();
        }));
        transfer.Children.Add(Button("导出布局…", ExportLayout));
        transfer.Children.Add(Button("导入布局…", () =>
        {
            if (ImportLayout()) Refresh();
        }));
        panel.Children.Add(saveRow);
        panel.Children.Add(actions);
        panel.Children.Add(transfer);
        return panel;
    }

    private void ExportLayout()
    {
        if (!_state.HasLayout) { Report("先完成一次桌面整理再导出布局。"); return; }
        var dialog = new SaveFileDialog { Filter = "QBox 桌面布局 (*.json)|*.json", FileName = "QBox-桌面布局.json" };
        if (dialog.ShowDialog(_owner) != true) return;
        if (dialog.FileName.Equals(_statePath, StringComparison.OrdinalIgnoreCase) ||
            dialog.FileName.Equals(_statePath + ".v1.bak", StringComparison.OrdinalIgnoreCase))
        {
            Report("请选择桌面配置及其备份以外的位置。");
            return;
        }
        try
        {
            DesktopStore.WriteJson(dialog.FileName, new DesktopLayoutExport(2, _state.CaptureLayout("当前布局"), _state.SavedLayouts, UsesFileBoxRules: true));
            Report("已导出格子、图标归属和散放位置。");
        }
        catch (Exception error) when (IsFileError(error)) { _log(error); Report(error.Message); }
    }

    private bool ImportLayout()
    {
        if (!CanApplyLayout()) return false;
        var dialog = new OpenFileDialog { Filter = "QBox 桌面布局 (*.json)|*.json" };
        if (dialog.ShowDialog(_owner) != true) return false;
        try
        {
            var imported = DesktopOrganizerStateFile.ReadExport(dialog.FileName);
            // 布局文件只有桌面视图数据，保留当前电脑的登录启动、快捷键和自动整理开关。
            if (!Save(WithLivePositions(_state.WithLayout(imported.Current)) with { SavedLayouts = imported.SavedLayouts })) return false;
            SyncNativeOverlay(_state);
            Present();
            Arrange();
            UpdateBoxControls();
            Report("已导入格子、图标归属和散放位置。");
            return true;
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException) { _log(error); Report(error.Message); return false; }
    }

    private bool CanApplyLayout()
    {
        if (_state.Enabled && _snapshot != null) return true;
        Report("请先开启桌面整理。");
        return false;
    }

    private DesktopOrganizerState WithLivePositions(DesktopOrganizerState state) =>
        _snapshot == null ? state : state with { LooseLayout = CompleteLooseLayout(state, _snapshot) };
}
