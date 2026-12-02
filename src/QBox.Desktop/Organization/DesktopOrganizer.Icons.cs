using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using QBox.Core.Organization;
using QBox.Windows;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer
{
    private DesktopIcon[] _desktopIcons = [];
    private DesktopIconVisibility? _iconVisibility;
    private DesktopLooseIconsWindow? _looseIcons;
    private DispatcherTimer? _iconRefresh;
    private bool _iconAttaching;
    private bool _catalogReading;
    private int _iconGeneration;

    private DesktopBox[] IconLayout => _state.IconLayout ?? [];
    private DesktopIconAssignment[] IconAssignments => _state.IconAssignments ?? [];
    private bool ShowIconBoxes => _state.IconOrganizationEnabled && (_iconAttaching || _iconVisibility != null);

    private async Task OrganizeIconsAsync()
    {
        var entries = await ReadIconCatalogAsync();
        if (entries == null || _disposed) return;
        var layout = IconLayout.ToList();
        var assignments = IconAssignments.ToDictionary(item => item.Target, item => item.BoxId, StringComparer.OrdinalIgnoreCase);
        foreach (var category in entries.Where(item => !assignments.ContainsKey(item.Target)).GroupBy(DesktopIconOrganization.Classify))
        {
            var box = layout.FirstOrDefault(item => item.Name == category.Key);
            if (box == null)
            {
                box = CreateStorageBox(new(category.Key, ""), Guid.NewGuid(), _state.Boxes.Concat(_storageBoxes).Concat(layout).ToList())
                    with { Folder = null };
                layout.Add(box);
            }
            foreach (var item in category) assignments[item.Target] = box.Id;
        }
        if (entries.Length == 0) { Report("系统桌面没有可整理的图标。"); return; }
        _desktopIcons = entries;
        _hidden = false;
        if (!Update(_state with { Enabled = true, IconOrganizationEnabled = true, IconLayout = [.. layout],
                 IconAssignments = assignments.Select(item => new DesktopIconAssignment(item.Key, item.Value)).ToArray() })) return;
        await EnsureIconViewAsync();
        if (_iconVisibility != null) Report($"已整理 {entries.Length} 个桌面图标，文件仍在原位置。");
    }

    private async Task NewIconBoxAsync()
    {
        var name = Prompt("新建桌面格子", "");
        if (name == null) return;
        var entries = await ReadIconCatalogAsync();
        if (entries == null || _disposed) return;
        _desktopIcons = entries;
        var box = CreateStorageBox(new(name, ""), Guid.NewGuid(), _state.Boxes.Concat(_storageBoxes).Concat(IconLayout).ToList())
            with { Folder = null };
        _hidden = false;
        if (!Update(_state with { Enabled = true, IconOrganizationEnabled = true, IconLayout = [.. IconLayout, box] })) return;
        await EnsureIconViewAsync();
    }

    private async Task<DesktopIcon[]?> ReadIconCatalogAsync()
    {
        try { return await Task.Run(DesktopIconCatalog.Read, _lifetime.Token); }
        catch (OperationCanceledException) { return null; }
        catch (Exception error) when (error is IOException or COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log(error);
            Report("无法读取 Windows 桌面图标，桌面保持原样。");
            return null;
        }
    }

    private async Task EnsureIconViewAsync()
    {
        if (_disposed || _hidden || !_state.Enabled || !_state.IconOrganizationEnabled || _iconAttaching || _iconVisibility != null) return;
        _iconAttaching = true;
        var sequence = ++_iconGeneration;
        try
        {
            var entries = await ReadIconCatalogAsync();
            if (entries == null || sequence != _iconGeneration || _disposed) return;
            _desktopIcons = entries;
            SyncWindows();
            if (_shellUnavailable || _looseIcons is not { IsVisible: true }) return;
            var target = DesktopIconVisibility.FindIconList();
            var executable = Environment.ProcessPath;
            if (target == 0 || executable == null)
            {
                Report("系统桌面图标视图不可用。");
                return;
            }
            var nativeCount = DesktopIconVisibility.ReadIconCount(target);
            if (nativeCount < 0 || nativeCount > _desktopIcons.Length)
            {
                Report("未能读全 Windows 桌面图标，已保留系统桌面。");
                return;
            }
            var guard = await Task.Run(() => DesktopIconVisibility.Start(target, executable));
            if (sequence != _iconGeneration || _disposed || _hidden || !_state.IconOrganizationEnabled)
            {
                guard?.Dispose();
                return;
            }
            if (guard == null)
            {
                Report("无法接管桌面图标。若其他整理工具正在使用桌面图标，请先退出该工具。");
                return;
            }
            _iconVisibility = guard;
            _iconRefresh ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _iconRefresh.Tick -= RefreshDesktopIcons;
            _iconRefresh.Tick += RefreshDesktopIcons;
            _iconRefresh.Start();
        }
        catch (Exception error) when (error is IOException or COMException or UnauthorizedAccessException
                                       or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _log(error);
            Report("无法显示整理后的桌面图标。");
        }
        finally
        {
            _iconAttaching = false;
            if (!_disposed) { SyncWindows(); RefreshPage(); }
        }
    }

    private async void RefreshDesktopIcons(object? sender, EventArgs args)
    {
        if (_disposed || _iconVisibility == null || _catalogReading) return;
        if (!_iconVisibility.Alive || _iconVisibility.Target != DesktopIconVisibility.FindIconList())
        {
            StopIconView();
            await EnsureIconViewAsync();
            return;
        }
        if (DesktopIconVisibility.IsNativeVisible(_iconVisibility.Target))
        {
            StopIconView();
            SyncWindows();
            RefreshPage();
            Report("Windows 桌面图标显示已变化，已回到普通桌面。");
            return;
        }
        _catalogReading = true;
        var generation = _iconGeneration;
        try
        {
            var current = await ReadIconCatalogAsync();
            if (current != null && generation == _iconGeneration && !_desktopIcons.SequenceEqual(current))
            {
                _desktopIcons = current;
                RefreshIconMembership();
            }
        }
        finally { _catalogReading = false; }
    }

    private void SyncLooseIcons()
    {
        if (!ShowIconBoxes || _hidden || !_state.Enabled)
        {
            if (_looseIcons != null) { _looseIcons.Close(); _looseIcons = null; }
            return;
        }
        if (_looseIcons == null)
        {
            _looseIcons = new(OpenReference, ReleaseIcon, () => _ = RunCommandAsync(DesktopAction.Organize),
                ExitIconOrganization, _reveal);
            _looseIcons.Place();
        }
        if (!_looseIcons.IsVisible) _looseIcons.Show();
        ShowLooseIcons();
    }

    private void ShowLooseIcons()
    {
        if (_looseIcons == null) return;
        var assigned = IconAssignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _looseIcons.ShowIcons(_desktopIcons.Where(item => !assigned.Contains(item.Target)).ToArray(), _boxIcons);
    }

    private DesktopReference[] GetIconItems(Guid id)
    {
        var assigned = IconAssignments.Where(item => item.BoxId == id).Select(item => item.Target)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _desktopIcons.Where(item => assigned.Contains(item.Target)).Select(item => new DesktopReference(item.Name, item.Target)).ToArray();
    }

    private void PlaceIconsInBox(Guid id, string[] paths)
    {
        if (!IconLayout.Any(box => box.Id == id)) return;
        var available = _desktopIcons.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selected = paths.Where(available.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (selected.Length == 0) { Report("此格子只接收 Windows 桌面上的图标。"); return; }
        var next = selected.Aggregate(IconAssignments, (current, target) => DesktopIconOrganization.Assign(current, target, id));
        if (Save(_state with { IconAssignments = next })) RefreshIconMembership();
    }

    private void ReleaseIcon(string target)
    {
        if (Save(_state with { IconAssignments = DesktopIconOrganization.Assign(IconAssignments, target, null) }))
            RefreshIconMembership();
    }

    private void RefreshIconMembership()
    {
        foreach (var box in IconLayout)
            if (_windows.TryGetValue(box.Id, out var window)) _ = window.RefreshAsync();
        ShowLooseIcons();
        RefreshPage();
    }

    private void DissolveIconBox(Guid id)
    {
        var boxes = IconLayout.Where(item => item.Id != id).ToArray();
        if (Update(_state with { IconLayout = boxes, IconOrganizationEnabled = boxes.Length != 0,
                IconAssignments = IconAssignments.Where(item => item.BoxId != id).ToArray() }) && boxes.Length == 0)
            StopIconView();
    }

    private void RenameIconBox(Guid id)
    {
        var box = IconLayout.FirstOrDefault(item => item.Id == id);
        if (box == null || Prompt("重命名桌面格子", box.Name) is not { } name) return;
        if (!Save(_state with { IconLayout = IconLayout.Select(item => item.Id == id ? item with { Name = name } : item).ToArray() })) return;
        if (_windows.Remove(id, out var old)) old.Close();
        SyncWindows();
        RefreshPage();
    }

    private void ExitIconOrganization()
    {
        if (!Save(_state with { IconOrganizationEnabled = false })) return;
        StopIconView();
        SyncWindows();
        RefreshPage();
        Report("已恢复普通桌面。");
    }

    private void StopIconView()
    {
        _iconGeneration++;
        _iconRefresh?.Stop();
        _iconVisibility?.Dispose();
        _iconVisibility = null;
        if (_looseIcons != null) { _looseIcons.Close(); _looseIcons = null; }
    }
}
