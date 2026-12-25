using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using QBox.Core.Organization;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer
{
    private Button? _switchLayoutButton;

    private FrameworkElement BuildLayoutControls()
    {
        var panel = new WrapPanel { Margin = new(14, 4, 6, 4) };
        _switchLayoutButton = MenuButton("切换布局 ▾", "切换布局", () =>
        {
            var items = new List<MenuItem>();
            var manual = _state.SavedLayouts.Where(l => !DesktopAutoSnapshotPolicy.IsAutoSnapshot(l)).ToArray();
            var autos = _state.SavedLayouts.Where(DesktopAutoSnapshotPolicy.IsAutoSnapshot).ToArray();
            foreach (var layout in manual)
                items.Add(MenuAction(layout.Name, () => ApplySavedLayout(layout)));
            if (autos.Length > 0)
            {
                var autoGroup = new MenuItem { Header = $"自动备份历史（{autos.Length}）" };
                foreach (var layout in autos.Reverse())
                    autoGroup.Items.Add(MenuAction(layout.Name[DesktopAutoSnapshotPolicy.AutoPrefix.Length..], () => ApplySavedLayout(layout)));
                items.Add(autoGroup);
            }
            return items.ToArray();
        });
        panel.Children.Add(_switchLayoutButton);
        panel.Children.Add(Button("保存当前布局", SaveCurrentLayout));
        panel.Children.Add(MenuButton("···", "布局与备份的更多操作", () =>
        {
            var remove = new MenuItem { Header = "删除快照", IsEnabled = _state.SavedLayouts.Length > 0 };
            foreach (var layout in _state.SavedLayouts)
                remove.Items.Add(MenuAction(layout.Name, () => DeleteSavedLayout(layout)));
            return
            [
                MenuAction("导入布局…", () => { if (ImportLayout()) UpdateLayoutControls(); }),
                MenuAction("导出布局…", ExportLayout),
                MenuAction("移至主显示器", MoveToPrimaryMonitor, _state.Enabled),
                remove,
                MenuAction("一键整理桌面", () => _ = RunCommandAsync(DesktopAction.Organize), _state.Enabled),
                MenuAction("恢复初始格子", ResetInitialLayout, _state.Enabled)
            ];
        }));
        return panel;
    }

    private void UpdateLayoutControls()
    {
        if (_switchLayoutButton != null)
            _switchLayoutButton.IsEnabled = _state.Enabled && _state.SavedLayouts.Length > 0;
    }

    private void SaveCurrentLayout()
    {
        if (!_state.HasLayout) { Report("先完成一次桌面整理再保存布局。"); return; }
        var label = AskName("保存当前布局", "布局名称");
        if (label == null) return;
        if (label.Length == 0) { Report("请输入布局名称。"); return; }
        if (_state.SavedLayouts.Any(item => item.Name.Equals(label, StringComparison.OrdinalIgnoreCase)))
        { Report("已有同名布局。"); return; }
        if (!Save(_state with { SavedLayouts = [.. _state.SavedLayouts, _state.CaptureLayout(label)] })) return;
        UpdateLayoutControls();
        Report($"已保存「{label}」。");
    }

    private void ApplySavedLayout(DesktopSavedSnapshot layout)
    {
        if (!CanApplyLayout() || !_state.SavedLayouts.Contains(layout)) return;
        if (!DesktopAutoSnapshotPolicy.ValidateSnapshot(layout))
        {
            Report("该布局快照已损坏，已中止恢复并保留当前布局。");
            return;
        }
        var activeMonitors = System.Windows.Forms.Screen.AllScreens.Select(s => s.DeviceName).ToArray();
        var preview = DesktopAutoSnapshotPolicy.BuildRestorePreview(layout, activeMonitors);
        if (preview.MissingScreens > 0)
        {
            var confirm = MessageBox.Show(
                _owner,
                $"将恢复布局「{layout.Name}」：{preview.Summary}。{Environment.NewLine}存在失联显示器，恢复前会自动备份当前布局。是否继续？",
                "确认恢复布局",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning,
                MessageBoxResult.Cancel);
            if (confirm != MessageBoxResult.OK)
            {
                Report($"已取消切换到「{layout.Name}」。");
                return;
            }
        }
        // 显式切换布局不合并相邻撤销点，保证短时间内 A→B→C 连续切换后仍可退回 B。
        var withBackup = DesktopAutoSnapshotPolicy.TryCaptureAutoSnapshot(_state, "切换布局前", DateTimeOffset.UtcNow, TimeSpan.Zero);
        if (!Save(WithLivePositions(withBackup.WithLayout(layout)))) return;
        _ = ApplyDesktopPresentationAsync();
        Report($"已切换到「{layout.Name}」：{preview.Summary}。");
    }

    private async void MoveToPrimaryMonitor()
    {
        if (!CanApplyLayout()) return;
        if (_busy || _transferring)
        {
            Report("正在处理桌面操作，请稍后再试。");
            return;
        }
        var snapshot = _snapshot!;
        var displays = DesktopDisplay.CaptureSnapshot();
        if (displays.Primary is not { } primary)
        {
            Report("当前无法取得主显示器信息，已取消迁移。");
            return;
        }

        _busy = true;
        try
        {
            var assigned = _state.Assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var liveLoose = snapshot.Icons.Where(icon => !assigned.Contains(icon.Target))
                .Select(icon => icon.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var (originX, originY, metrics) = GridGeometry(primary.Screen, snapshot, _state.LooseIconSize);
            var baseName = $"迁回主屏前 {DateTime.Now:yyyy-MM-dd HH:mm}";

            var result = DesktopPrimaryMigration.Plan(_state, displays.Geometries, primary.Geometry, liveLoose,
                originX, originY, metrics.CellWidth, metrics.CellHeight, metrics.IconSize, baseName);

            // 计算途中若主显示器发生变化，取消本次操作以避免迁移到错误屏幕。
            var currentDisplays = DesktopDisplay.CaptureSnapshot();
            if (currentDisplays.Primary is not { } currentPrimary ||
                !string.Equals(currentPrimary.Screen.DeviceName, primary.Screen.DeviceName, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(currentPrimary.DeviceId, primary.DeviceId, StringComparison.OrdinalIgnoreCase))
            {
                Report("迁移途中主显示器已变化，已取消本次操作。");
                return;
            }

            if (!result.Success)
            {
                Report(result.ErrorMessage ?? "主显示器可用空间不足，已取消迁移。");
                return;
            }
            if (!result.HasChanges)
            {
                Report("格子、散放图标和桌面助手已在主显示器。");
                return;
            }
            if (!Save(result.CandidateState!)) return;
            UpdateLayoutControls();

            var presented = false;
            try { presented = await ApplyDesktopPresentationAsync(); }
            catch (Exception error) when (IsFileError(error) || error is InvalidOperationException)
            {
                _log(error);
            }

            var limitedTip = result.LimitedProtection ? "（目标屏幕缺少物理身份，断屏保护有限）" : "";
            LogTopologySummary($"move-to-primary(adjusted={result.AdjustedCount},presented={presented})", currentDisplays, "manual-migration");
            if (!presented)
            {
                Report($"已保存迁移前快照「{result.SnapshotName}」，但刷新显示失败，可从切换布局菜单恢复。{limitedTip}");
                return;
            }
            Report(result.AdjustedCount > 0
                ? $"已迁至主显示器（{result.AdjustedCount} 项越界已收回），原布局已备份为「{result.SnapshotName}」。{limitedTip}"
                : $"已迁至主显示器，原布局已备份为「{result.SnapshotName}」。{limitedTip}");
        }
        finally { FinishActivity(); }
    }

    private void DeleteSavedLayout(DesktopSavedSnapshot layout)
    {
        if (MessageBox.Show(_owner, $"删除布局快照「{layout.Name}」？", "删除快照",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (Save(_state with { SavedLayouts = _state.SavedLayouts.Where(item => item != layout).ToArray() }))
            UpdateLayoutControls();
    }

    private void ResetInitialLayout()
    {
        if (MessageBox.Show(_owner, "恢复初始格子会替换当前格子和文件归属（自动保留恢复前快照）。继续？", "恢复初始格子",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
        {
            var backedUp = DesktopAutoSnapshotPolicy.TryCaptureAutoSnapshot(_state, "恢复初始前", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));
            if (!ReferenceEquals(backedUp, _state)) Save(backedUp);
            _ = RunCommandAsync(DesktopAction.ResetInitial);
        }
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
            Report("已导出格子、图标归属、散放位置和助手布局。");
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
            if (!DesktopAutoSnapshotPolicy.ValidateSnapshot(imported.Current))
            {
                Report("导入的布局文件无效或已损坏，未覆盖当前布局。");
                return false;
            }
            var backedUp = DesktopAutoSnapshotPolicy.TryCaptureAutoSnapshot(_state, "导入布局前", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));
            // 布局文件只有桌面视图数据，保留当前电脑的登录启动、快捷键和自动整理开关，并保留导入前自动快照。
            var mergedLayouts = backedUp.SavedLayouts.Concat(imported.SavedLayouts)
                .DistinctBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (!Save(WithLivePositions(backedUp.WithLayout(imported.Current)) with { SavedLayouts = mergedLayouts })) return false;
            _ = ApplyDesktopPresentationAsync();
            Report("已导入格子、图标归属、散放位置和助手布局。");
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
