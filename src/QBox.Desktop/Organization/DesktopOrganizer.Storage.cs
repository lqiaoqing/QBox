using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;
using QBox.Core.Organization;
using QBox.Windows;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer
{
    private DesktopBox[] _storageBoxes = [];
    private Task _storageStartup = Task.CompletedTask;
    private string? _storagePreviewRoot;
    private bool _commandOpen;
    internal bool IsCommandOpen => _commandOpen;
    internal bool ContextMenuEnabled => _state.DesktopContextMenu;

    internal async Task RunCommandAsync(DesktopAction action, Window? source = null)
    {
        if (_commandOpen || _archiving != null || _disposed) return;
        _commandOpen = true;
        try
        {
            if (source == null) _owner.ShowDesktopOrganizerPage();
            await _storageStartup;
            if (_disposed) return;
            switch (action)
            {
                case DesktopAction.Organize:
                    _tab = 0;
                    RefreshPage();
                    await OrganizeIconsAsync();
                    break;
                case DesktopAction.NewBox:
                    _tab = 0;
                    RefreshPage();
                    await NewIconBoxAsync(source);
                    break;
                case DesktopAction.Restore:
                    if (ShowIconBoxes || IconLayout.Length != 0) ExitIconOrganization();
                    else await ReviewRestoreAsync(null);
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error) ||
                                      error is System.Text.Json.JsonException or InvalidOperationException)
        {
            _log(error);
            Report(error.Message);
        }
        finally { _commandOpen = false; }
    }

    private async Task RunStorageCommandAsync(bool restore, string? folder = null, string[]? subset = null)
    {
        if (_commandOpen || _archiving != null || _disposed) return;
        _commandOpen = true;
        try
        {
            _owner.ShowDesktopOrganizerPage();
            await _storageStartup;
            _tab = 2;
            RefreshPage();
            if (restore) await ReviewRestoreAsync(folder);
            else await PreviewStorageAsync(folder, subset);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error) ||
                                      error is System.Text.Json.JsonException or InvalidOperationException)
        {
            _log(error);
            Report(error.Message);
        }
        finally { _commandOpen = false; }
    }

    private async Task PreviewStorageAsync(string? folder, string[]? subset)
    {
        var root = folder == null ? _state.StorageRoot : Path.GetDirectoryName(folder);
        if (root == null)
        {
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (documents.Length != 0) root = Path.Combine(documents, "QBox 桌面收纳");
        }
        while (true)
        {
            string? failure = null;
            if (root != null)
            {
                try
                {
                    root = await Task.Run(() => _archive.ValidateStorageRoot(root));
                    break;
                }
                catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error)) { failure = error.Message; }
            }
            if (folder != null) { Report(failure ?? "收纳目录不可用"); return; }
            var picker = new OpenFolderDialog { Title = (failure ?? "请选择收纳位置") + " · 选择与桌面同盘的独立目录" };
            if (picker.ShowDialog(_owner) != true) return;
            root = picker.FolderName;
        }
        if (_disposed) return;
        var validated = root!;
        var rules = _state.NameRules ?? [];
        var category = folder == null ? null : Path.GetFileName(folder);
        await RunArchiveAsync(async token =>
        {
            var rows = await Task.Run(() => _archive.PreviewStorage(validated, rules, token, subset, category), token);
            if (subset is { Length: > 0 } && rows.Length == 0)
            {
                Report("收纳格子只接收当前桌面的项目。");
                return;
            }
            _batch = null;
            _preview = rows.Select(item => new ArchiveRow(item)).ToArray();
            _storagePreviewRoot = validated;
            _previewReady = true;
            Report($"可收纳 {_preview.Count(row => row.CanSelect)} 项，确认后才会移动。");
        });
    }

    private async Task ApplyStorageAsync(string root, ArchivePlanItem[] rows)
    {
        var directories = rows.Count(item => item.Source.Kind == ArchiveItemKind.Directory);
        var prompt = $"按预览路径移动已勾选的 {rows.Length} 项到收纳格子？";
        if (directories != 0) prompt += $"\n其中 {directories} 个文件夹及其内容的完整路径会变化。";
        if (MessageBox.Show(_owner, prompt, "确认桌面收纳", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _hidden = false;
        if (!Update(_state with { Enabled = true, StorageRoot = root })) return;
        await RunArchiveAsync(async token =>
        {
            try
            {
                _batch = await Task.Run(() => _archive.ApplyStorage(root, rows, token));
                _previewReady = false;
                _preview = [];
                _storagePreviewRoot = null;
                Report($"已收纳 {_batch.Entries.Count(entry => entry.Status == ArchiveStatus.Moved)} 项。");
            }
            finally { await RefreshStorageAsync(recover: false); }
        });
    }

    private async Task ReviewRestoreAsync(string? folder)
    {
        StorageRestoreItem[] rows = [];
        await RunArchiveAsync(async token =>
        {
            await Task.Run(_archive.RecoverStorage, token);
            rows = await Task.Run(() => _archive.PreviewStorageRestore(folder, token), token);
        });
        if (rows.Length == 0)
        {
            if (_status == "正在处理…") Report(folder == null ? "暂无可恢复的收纳记录。" : "此格子暂无可恢复的收纳项目。");
            return;
        }
        var selected = rows.Select(row => new RestoreRow(row)).ToArray();
        var grid = CreateArchiveGrid();
        var checkbox = new FrameworkElementFactory(typeof(CheckBox));
        checkbox.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        checkbox.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(RestoreRow.CanSelect)));
        checkbox.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
            new Binding(nameof(RestoreRow.Selected)) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        grid.Columns.Add(new DataGridTemplateColumn { Header = "选中", CellTemplate = new DataTemplate { VisualTree = checkbox }, Width = 58 });
        AddColumn(grid, "收纳位置", nameof(RestoreRow.Source));
        AddColumn(grid, "还原路径", nameof(RestoreRow.Destination));
        AddColumn(grid, "说明", nameof(RestoreRow.Detail), 165);
        grid.ItemsSource = selected;
        var panel = new DockPanel { Margin = new Thickness(14) };
        var actions = new WrapPanel();
        DockPanel.SetDock(actions, Dock.Top);
        panel.Children.Add(actions);
        panel.Children.Add(grid);
        var dialog = new Window { Owner = _owner, Title = folder == null ? "恢复桌面预览" : "解散格子并恢复预览",
            Content = panel, Width = 840, Height = 465, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(Control.BackgroundProperty, "WarmSurface");
        var confirm = Button("确认恢复", () =>
        {
            if (selected.Any(row => row.Selected && row.CanSelect)) dialog.DialogResult = true;
        });
        confirm.IsEnabled = selected.Any(row => row.CanSelect);
        actions.Children.Add(confirm);
        actions.Children.Add(new Button { Content = "取消", IsCancel = true });
        if (dialog.ShowDialog() != true) { Report("已关闭恢复预览。"); return; }
        await RunArchiveAsync(async token =>
        {
            var results = await Task.Run(() => _archive.RestoreStorage(selected.Where(row => row.CanSelect && row.Selected)
                .Select(row => row.Item).ToArray(), token));
            await RefreshStorageAsync(recover: false);
            var failures = results.Where(entry => entry.Status != ArchiveStatus.Restored).ToArray();
            Report($"已恢复 {results.Length - failures.Length} 项。" +
                   (failures.Length == 0 ? "" : $" {failures.Length} 项未恢复。{failures[0].Detail}"));
            if (failures.Length != 0)
            {
                var resultGrid = CreateArchiveGrid();
                AddColumn(resultGrid, "收纳位置", nameof(RestoreRow.Source));
                AddColumn(resultGrid, "还原路径", nameof(RestoreRow.Destination));
                AddColumn(resultGrid, "说明", nameof(RestoreRow.Detail));
                resultGrid.ItemsSource = failures.Select(entry =>
                    new RestoreRow(new(Guid.Empty, 0, entry.Destination, entry.Source.Path, entry.Detail ?? "需重新预览"))).ToArray();
                new Window { Owner = _owner, Title = "未恢复的桌面项目", Width = 760, Height = 380, Content = resultGrid,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
            }
        });
    }

    private void DropForStorage(Guid id, string[] paths)
    {
        var box = _storageBoxes.FirstOrDefault(item => item.Id == id);
        if (box?.Folder != null) _ = RunStorageCommandAsync(restore: false, box.Folder, paths);
    }

    private async Task RefreshStorageAsync(bool recover)
    {
        try
        {
            var folders = await Task.Run(() =>
            {
                if (recover) _archive.RecoverStorage();
                return _archive.StorageFolders();
            }, _lifetime.Token);
            if (_disposed) return;
            var stored = _state.StorageLayout ?? [];
            var saved = stored.Concat(_storageBoxes).GroupBy(box => box.Id)
                .ToDictionary(group => group.Key, group => group.Last());
            var occupied = _state.Boxes.Concat(saved.Values).ToList();
            _storageBoxes = folders.Select(folder =>
            {
                var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(folder.Path.ToUpperInvariant())).AsSpan(0, 16));
                if (saved.TryGetValue(id, out var box)) return box with { Folder = folder.Path, GroupId = null };
                box = CreateStorageBox(folder, id, occupied);
                occupied.Add(box);
                return box;
            }).ToArray();
            // 新格子首次排好位置后持久化，后续分类和重启不重新挤占位置。
            var additions = _storageBoxes.Where(box => !stored.Any(item => item.Id == box.Id)).ToArray();
            if (additions.Length != 0 && _loadFailure == null)
                Save(_state with { StorageLayout = [.. stored, .. additions] });
            SyncWindows();
            RefreshPage();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error) || error is System.Text.Json.JsonException)
        {
            _log(error);
            Report("暂时无法恢复收纳格子：" + error.Message);
        }
    }

    private static DesktopBox CreateStorageBox(StorageFolder folder, Guid id, List<DesktopBox> occupied, IReadOnlyList<Rect>? reserved = null)
    {
        var screen = System.Windows.Forms.Screen.PrimaryScreen?.DeviceName;
        var work = SystemParameters.WorkArea;
        var box = new DesktopBox(id, folder.Category, null, folder.Path, screen);
        for (var top = 12.0; top + box.Height <= work.Height; top += box.Height + 12)
            for (var left = 12.0; left + box.Width <= work.Width; left += box.Width + 12)
            {
                var slot = new Rect(left, top, box.Width, box.Height);
                if (reserved?.Any(slot.IntersectsWith) != true && !occupied.Any(item => (item.Monitor == null || item.Monitor == screen) &&
                    slot.IntersectsWith(new Rect(item.Left, item.Top, item.Width, item.Collapsed ? 36 : item.Height))))
                    return box with { Left = left, Top = top };
            }
        return box with { Left = 24 + occupied.Count % 7 * 32, Top = 40 + occupied.Count % 7 * 28 };
    }

    private void RenameStorageBox(Guid id)
    {
        var current = _storageBoxes.FirstOrDefault(box => box.Id == id);
        if (current == null || Prompt("重命名收纳格子", current.Name) is not { } name) return;
        SaveBoxPlacement(current with { Name = name });
        if (_windows.Remove(id, out var old)) old.Close();
        SyncWindows();
        RefreshPage();
    }

    internal void SetContextMenu(bool enabled)
    {
        var defaultState = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DesktopDefaults.StateFolder);
        try
        {
            if (DesktopDefaults.StateFolder != "QBox" ||
                !string.Equals(Path.GetDirectoryName(_statePath), defaultState, StringComparison.OrdinalIgnoreCase))
                throw new IOException("请在标准 QBox 用户状态下设置桌面右键入口");
            var executable = Environment.ProcessPath ?? throw new IOException("无法定位 QBox.exe");
            DesktopOrganizerMenu.SetEnabled(enabled, executable);
            if (!Save(_state with { DesktopContextMenu = enabled }))
            {
                DesktopOrganizerMenu.SetEnabled(_state.DesktopContextMenu, executable);
                throw new IOException("无法保存桌面菜单设置");
            }
        }
        catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error) || error is System.Security.SecurityException)
        {
            _log(error);
            MessageBox.Show(_owner, error.Message, "QBox 桌面右键菜单", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private sealed class RestoreRow(StorageRestoreItem item)
    {
        public StorageRestoreItem Item { get; } = item;
        public bool Selected { get; set; } = item.SkipReason == null;
        public bool CanSelect => Item.SkipReason == null;
        public string Source => Item.Source;
        public string Destination => Item.Destination;
        public string Detail => Item.SkipReason ?? "";
    }
}
