using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.CSharp.RuntimeBinder;
using QBox.Core.Organization;
using QBox.Windows;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer
{
    private DesktopIcon[] _desktopIcons = [];
    private DesktopIconVisibility? _iconVisibility;
    private readonly Dictionary<string, DesktopLooseIconsWindow> _looseIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DesktopIconPosition> _loosePositions = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _iconRefresh;
    private bool _iconAttaching;
    private bool _catalogReading;
    private bool _iconDropPreparing;
    private int _iconGeneration;

    private DesktopBox[] IconLayout => _state.IconLayout ?? [];
    private DesktopIconAssignment[] IconAssignments => _state.IconAssignments ?? [];
    private bool ShowIconBoxes => _state.IconOrganizationEnabled;

    private async Task OrganizeIconsAsync()
    {
        var entries = _iconVisibility != null ? _desktopIcons : await ReadIconCatalogAsync();
        if (entries == null || _disposed) return;
        var layout = IconLayout.ToList();
        var assignments = IconAssignments.ToDictionary(item => item.Target, item => item.BoxId, StringComparer.OrdinalIgnoreCase);
        foreach (var category in entries.Where(item => !assignments.ContainsKey(item.Target)).GroupBy(DesktopIconOrganization.Classify))
        {
            var box = layout.FirstOrDefault(item => item.Name == category.Key);
            if (box == null)
            {
                box = CreateStorageBox(new(category.Key, ""), Guid.NewGuid(), _state.Boxes.Concat(_storageBoxes).Concat(layout).ToList())
                    with { Folder = null, ListView = true };
                layout.Add(box);
            }
            foreach (var item in category) assignments[item.Target] = box.Id;
        }
        if (entries.Length == 0) { Report("系统桌面没有可整理的图标。"); return; }
        _desktopIcons = entries;
        _hidden = false;
        if (!Update(_state with { Enabled = true, IconOrganizationEnabled = true, IconLayout = [.. layout],
                 IconAssignments = assignments.Select(item => new DesktopIconAssignment(item.Key, item.Value)).ToArray() })) return;
        await EnsureIconViewAsync(entries);
        if (_iconVisibility != null) Report($"已整理 {entries.Length} 个桌面图标，文件仍在原位置。");
    }

    private async Task NewIconBoxAsync(Window? source)
    {
        var name = Prompt("新建桌面格子", "", source);
        if (name == null) return;
        var entries = _iconVisibility != null ? _desktopIcons : await ReadIconCatalogAsync();
        if (_disposed) return;
        var reserved = new List<Rect>();
        if (Screen.PrimaryScreen is { } screen && SystemParameters.WorkArea.Width > 0)
        {
            var work = screen.WorkingArea;
            var scale = work.Width / SystemParameters.WorkArea.Width;
            var assigned = _iconVisibility != null
                ? IconAssignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in entries ?? [])
            {
                if (assigned.Contains(item.Target)) continue;
                var position = _loosePositions.TryGetValue(item.Target, out var overridden) ? overridden : item.Position;
                if (position is not { } p || !work.Contains(p.X + p.CellWidth / 2, p.Y + p.IconSize / 2)) continue;
                reserved.Add(new((p.X - work.Left) / scale, (p.Y - work.Top) / scale, p.CellWidth / scale, p.CellHeight / scale));
            }
        }
        var box = CreateStorageBox(new(name, ""), Guid.NewGuid(), _state.Boxes.Concat(_storageBoxes).Concat(IconLayout).ToList(), reserved)
            with { Folder = null, ListView = true };
        _hidden = false;
        // 空格子直接叠在系统桌面上，重新开始整理时也不会带回上一次已恢复的分组。
        Update(_state with { Enabled = true, IconOrganizationEnabled = true, IconLayout = [.. IconLayout, box],
            IconAssignments = ShowIconBoxes ? IconAssignments : [] });
    }

    private async Task<DesktopIcon[]?> ReadIconCatalogAsync()
    {
        try { return await Task.Run(DesktopIconCatalog.Read, _lifetime.Token); }
        catch (OperationCanceledException) { return null; }
        catch (Exception error) when (error is IOException or COMException or UnauthorizedAccessException
                                       or InvalidOperationException or InvalidCastException or RuntimeBinderException)
        {
            _log(error);
            Report("无法读取 Windows 桌面图标，桌面保持原样。");
            return null;
        }
    }

    private async Task EnsureIconViewAsync(DesktopIcon[]? captured = null)
    {
        if (_disposed || _hidden || !_state.Enabled || !ShowIconBoxes || IconAssignments.Length == 0 ||
            _iconAttaching || _iconVisibility != null) return;
        _iconAttaching = true;
        var sequence = ++_iconGeneration;
        try
        {
            var entries = captured ?? await ReadIconCatalogAsync();
            if (entries == null || sequence != _iconGeneration || _disposed ||
                !entries.Any(item => IconAssignments.Any(a => a.Target.Equals(item.Target, StringComparison.OrdinalIgnoreCase)))) return;
            _desktopIcons = entries;
            SyncWindows();
            if (_shellUnavailable || _looseIcons.Count == 0 || entries.Any(item => item.Position is not { } p ||
                    !_looseIcons.Values.Any(window => window.Contains(p)))) return;
            var target = DesktopIconVisibility.FindIconList();
            var executable = Environment.ProcessPath;
            if (target == 0 || executable == null)
            {
                Report("系统桌面图标视图不可用。");
                return;
            }
            var nativeCount = DesktopIconVisibility.ReadIconCount(target);
            if (nativeCount != _desktopIcons.Length)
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
            SyncWindows();
        }
        catch (Exception error) when (error is IOException or COMException or UnauthorizedAccessException
                                       or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _log(error);
            StopIconView();
            Report("无法显示整理后的桌面图标。");
        }
        finally
        {
            _iconAttaching = false;
            if (!_disposed)
            {
                if (_iconVisibility == null) SyncWindows();
                RefreshPage();
            }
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
                // Explorer 的图标列表隐藏后仍可能重新排列。已显示的散放图标沿用接管前坐标。
                var stable = DesktopIconOrganization.KeepDisplayedPositions(_desktopIcons, current);
                if (_desktopIcons.SequenceEqual(stable)) return;
                _desktopIcons = stable;
                if (!HasVisibleIconAssignments()) StopIconView();
                RefreshIconMembership();
            }
        }
        finally { _catalogReading = false; }
    }

    private void SyncLooseIcons()
    {
        if (!ShowIconBoxes || _hidden || !_state.Enabled || (!_iconAttaching && _iconVisibility == null))
        {
            CloseLooseIcons();
            return;
        }
        var screens = Screen.AllScreens;
        foreach (var device in _looseIcons.Keys.Where(device => !screens.Any(screen => screen.DeviceName == device)).ToArray())
        {
            _looseIcons[device].Close();
            _looseIcons.Remove(device);
        }
        foreach (var screen in screens)
        {
            if (!_looseIcons.TryGetValue(screen.DeviceName, out var window))
            {
                window = new(screen, OpenReference, (target, at) => ReleaseIcon(target, at),
                    () => _ = RunCommandAsync(DesktopAction.Organize), ExitIconOrganization, _reveal);
                _looseIcons.Add(screen.DeviceName, window);
            }
            if (_iconVisibility != null && !window.IsVisible) window.Show();
            window.Place(screen);
        }
        ShowLooseIcons();
    }

    private void CloseLooseIcons()
    {
        foreach (var window in _looseIcons.Values) window.Close();
        _looseIcons.Clear();
    }

    private void SetLooseDropSurface(bool active)
    {
        foreach (var window in _looseIcons.Values) window.ForDrop(active);
    }

    private void ShowLooseIcons()
    {
        if (_looseIcons.Count == 0) return;
        var assigned = IconAssignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var loose = _desktopIcons.Where(item => !assigned.Contains(item.Target))
            .Select(item => _loosePositions.TryGetValue(item.Target, out var position) ? item with { Position = position } : item).ToArray();
        foreach (var window in _looseIcons.Values) window.ShowIcons(loose, _boxIcons);
    }

    private DesktopReference[] GetIconItems(DesktopBox box)
    {
        if (_iconVisibility == null) return [];
        var assigned = IconAssignments.Where(item => item.BoxId == box.Id).Select(item => item.Target)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entries = _desktopIcons.Where(item => assigned.Contains(item.Target));
        return DesktopIconOrganization.OrderItems(entries, box.Sort).Select(item => new DesktopReference(item.Name, item.Target)).ToArray();
    }

    private async Task PlaceIconsInBoxAsync(Guid id, string[] paths)
    {
        if (!ShowIconBoxes || _iconAttaching || _iconDropPreparing || !IconLayout.Any(box => box.Id == id)) return;
        _iconDropPreparing = true;
        try
        {
            var generation = _iconGeneration;
            var entries = _iconVisibility != null ? _desktopIcons : await ReadIconCatalogAsync();
            if (entries == null || _disposed || generation != _iconGeneration || !IconLayout.Any(box => box.Id == id)) return;
            var available = entries.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var selected = paths.Where(available.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (selected.Length == 0) { Report("此格子只接收 Windows 桌面上的图标。"); return; }
            var previous = IconAssignments;
            var next = selected.Aggregate(previous, (current, target) => DesktopIconOrganization.Assign(current, target, id));
            if (!Save(_state with { IconAssignments = next })) return;
            await EnsureIconViewAsync(entries);
            if (_iconVisibility == null && ReferenceEquals(IconAssignments, next))
                Save(_state with { IconAssignments = previous });
            RefreshIconMembership();
        }
        finally { _iconDropPreparing = false; }
    }

    private void ReleaseIcon(string target, Point? dropPoint = null)
    {
        if (!Save(_state with { IconAssignments = DesktopIconOrganization.Assign(IconAssignments, target, null) })) return;
        if (!HasVisibleIconAssignments())
        {
            StopIconView();
            RefreshIconMembership();
            return;
        }
        if (dropPoint is { } point && _desktopIcons.FirstOrDefault(item =>
                item.Target.Equals(target, StringComparison.OrdinalIgnoreCase))?.Position is { } position)
        {
            var cursor = new System.Drawing.Point((int)point.X, (int)point.Y);
            var work = Screen.FromPoint(cursor).WorkingArea;
            var inset = (position.CellWidth - position.IconSize) / 2;
            var left = work.Left + inset;
            _loosePositions[target] = position with
            {
                X = Math.Clamp(cursor.X - position.IconSize / 2, left, Math.Max(left, work.Right - position.CellWidth + inset)),
                Y = Math.Clamp(cursor.Y - position.IconSize / 2, work.Top, Math.Max(work.Top, work.Bottom - position.CellHeight))
            };
        }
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
        if (Update(_state with { IconLayout = boxes, IconOrganizationEnabled = ShowIconBoxes && boxes.Length != 0,
                IconAssignments = IconAssignments.Where(item => item.BoxId != id).ToArray() }) && !HasVisibleIconAssignments())
        {
            StopIconView();
            RefreshIconMembership();
        }
    }

    private bool HasVisibleIconAssignments()
    {
        var assigned = IconAssignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _desktopIcons.Any(item => assigned.Contains(item.Target));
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
        if (!Save(_state with { IconOrganizationEnabled = false, IconAssignments = [] })) return;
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
        CloseLooseIcons();
        _loosePositions.Clear();
    }
}
