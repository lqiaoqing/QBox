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
    private DispatcherTimer? _iconRefresh;
    private bool _iconAttaching;
    private bool _catalogReading;
    private bool _iconDropPreparing;
    private int _iconGeneration;

    private DesktopBox[] IconLayout => _state.IconLayout ?? [];
    private DesktopIconAssignment[] IconAssignments => _state.IconAssignments ?? [];
    private bool ShowIconBoxes => _state.IconOrganizationEnabled;
    private HashSet<string> AssignedTargets() => IconAssignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private async Task OrganizeIconsAsync()
    {
        // 冷启动时会先恢复启用中的布局，右键菜单同时唤起的一键整理共用这次恢复。
        if (_iconAttaching && _state.Enabled && ShowIconBoxes && !_hidden) return;
        if (IconLayout.Length == 0)
        {
            Report("还没有整理布局。请先新建桌面格子，再将想整理的图标拖入格子。");
            return;
        }

        var assigned = AssignedTargets();
        var entries = _iconVisibility != null ? _desktopIcons :
            assigned.Count == 0 ? [] : await ReadIconCatalogAsync(assigned);
        if (entries == null || _disposed) return;
        var previous = _state;
        var next = _state.SetIconLayoutActive(true);
        var wasHidden = _hidden;
        _hidden = false;
        if (!Update(next)) { _hidden = wasHidden; return; }
        // 新增或缺失的桌面项不改变上次保存的归属，只对当前仍存在的图标应用遮罩。
        if (!entries.Any(item => assigned.Contains(item.Target)) || await EnsureIconViewAsync(entries))
            Report("已显示上次的整理布局。");
        else if (ReferenceEquals(_state, next))
        {
            _hidden = wasHidden;
            Update(previous);
            Report("暂时无法显示上次的整理布局，桌面和保存的布局均已保留。");
        }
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
                if (item.Position is not { } p || !work.Contains(p.X + p.CellWidth / 2, p.Y + p.IconSize / 2)) continue;
                reserved.Add(new((p.X - work.Left) / scale, (p.Y - work.Top) / scale, p.CellWidth / scale, p.CellHeight / scale));
            }
        }
        var box = CreateStorageBox(new(name, ""), Guid.NewGuid(), _state.Boxes.Concat(_storageBoxes).Concat(IconLayout).ToList(), reserved)
            with { Folder = null, ListView = true };
        _hidden = false;
        if (Update((_state with { IconLayout = [.. IconLayout, box] }).SetIconLayoutActive(true)) &&
            _iconVisibility == null && IconAssignments.Length != 0)
            await EnsureIconViewAsync();
    }

    private async Task<DesktopIcon[]?> ReadIconCatalogAsync(IReadOnlySet<string>? deselect = null)
    {
        try { return await Task.Run(() => DesktopIconCatalog.Read(deselect), _lifetime.Token); }
        catch (OperationCanceledException) { return null; }
        catch (Exception error) when (error is IOException or COMException or UnauthorizedAccessException
                                       or InvalidOperationException or InvalidCastException or RuntimeBinderException)
        {
            _log(error);
            Report("无法读取 Windows 桌面图标，桌面保持原样。");
            return null;
        }
    }

    private async Task<bool> EnsureIconViewAsync(DesktopIcon[]? captured = null)
    {
        if (_disposed || _hidden || !_state.Enabled || !ShowIconBoxes || IconAssignments.Length == 0 ||
            _iconAttaching) return false;
        if (_iconVisibility != null) return _iconVisibility.ApplyMask(captured ?? _desktopIcons, AssignedTargets());
        _iconAttaching = true;
        var sequence = ++_iconGeneration;
        try
        {
            var entries = captured ?? await ReadIconCatalogAsync(AssignedTargets());
            if (entries == null || sequence != _iconGeneration || _disposed ||
                !entries.Any(item => IconAssignments.Any(a => a.Target.Equals(item.Target, StringComparison.OrdinalIgnoreCase)))) return false;
            _desktopIcons = entries;
            SyncWindows();
            if (_shellUnavailable || entries.Any(item => item.Bounds == null)) return false;
            var target = DesktopIconVisibility.FindIconList();
            var executable = Environment.ProcessPath;
            if (target == 0 || executable == null)
            {
                Report("系统桌面图标视图不可用。");
                return false;
            }
            var nativeCount = DesktopIconVisibility.ReadIconCount(target);
            if (nativeCount != _desktopIcons.Length)
            {
                Report("未能读全 Windows 桌面图标，已保留系统桌面。");
                return false;
            }
            var guard = await Task.Run(() => DesktopIconVisibility.Start(target, executable));
            if (sequence != _iconGeneration || _disposed || _hidden || !_state.IconOrganizationEnabled)
            {
                guard?.Dispose();
                return false;
            }
            if (guard == null || !guard.ApplyMask(entries, AssignedTargets()))
            {
                guard?.Dispose();
                Report("无法独立隐藏该桌面图标，已保持原桌面。");
                return false;
            }
            _iconVisibility = guard;
            _iconRefresh ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _iconRefresh.Tick -= RefreshDesktopIcons;
            _iconRefresh.Tick += RefreshDesktopIcons;
            _iconRefresh.Start();
            SyncWindows();
            return true;
        }
        catch (Exception error) when (error is IOException or COMException or UnauthorizedAccessException
                                       or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _log(error);
            StopIconView();
            Report("无法显示整理后的桌面图标。");
            return false;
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
        if (!DesktopIconVisibility.IsNativeVisible(_iconVisibility.Target))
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
            var current = await ReadIconCatalogAsync(AssignedTargets());
            if (current != null && generation == _iconGeneration && !_desktopIcons.SequenceEqual(current))
            {
                _desktopIcons = current;
                if (!_iconVisibility.ApplyMask(current, AssignedTargets())) StopIconView();
                RefreshIconMembership();
            }
        }
        finally { _catalogReading = false; }
    }

    private void CloseLooseIcons()
    {
        foreach (var window in _looseIcons.Values) window.Close();
        _looseIcons.Clear();
    }

    private void SetLooseDropSurface(bool active)
    {
        if (!active) { CloseLooseIcons(); return; }
        foreach (var screen in Screen.AllScreens)
        {
            var window = new DesktopLooseIconsWindow(screen, ReleaseIcon);
            _looseIcons.Add(screen.DeviceName, window);
            window.Show();
        }
        Arrange();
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
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var entries = await ReadIconCatalogAsync(paths.ToHashSet(StringComparer.OrdinalIgnoreCase));
            if (entries == null || _disposed || generation != _iconGeneration || !IconLayout.Any(box => box.Id == id)) return;
            var available = entries.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var selected = paths.Where(available.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (selected.Length == 0) { Report("此格子只接收 Windows 桌面上的图标。"); return; }
            var previous = IconAssignments;
            var next = selected.Aggregate(previous, (current, target) => DesktopIconOrganization.Assign(current, target, id));
            if (!Save(_state with { IconAssignments = next })) return;
            if (!await EnsureIconViewAsync(entries) && ReferenceEquals(IconAssignments, next))
            {
                Save(_state with { IconAssignments = previous });
                Report("无法独立隐藏该图标，桌面保持原样。");
            }
            else _desktopIcons = entries;
            RefreshIconMembership();
        }
        finally { _iconDropPreparing = false; }
    }

    private void ReleaseIcon(string target)
    {
        if (!Save(_state with { IconAssignments = DesktopIconOrganization.Assign(IconAssignments, target, null) })) return;
        if (_iconVisibility?.ApplyMask(_desktopIcons, AssignedTargets()) != true) StopIconView();
        RefreshIconMembership();
    }

    private void RefreshIconMembership()
    {
        foreach (var box in IconLayout)
            if (_windows.TryGetValue(box.Id, out var window)) _ = window.RefreshAsync();
        RefreshPage();
    }

    private void DissolveIconBox(Guid id)
    {
        var boxes = IconLayout.Where(item => item.Id != id).ToArray();
        if (Update(_state with { IconLayout = boxes, IconOrganizationEnabled = ShowIconBoxes && boxes.Length != 0,
                IconAssignments = IconAssignments.Where(item => item.BoxId != id).ToArray() }))
        {
            if (_iconVisibility?.ApplyMask(_desktopIcons, AssignedTargets()) != true) StopIconView();
            RefreshIconMembership();
        }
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
        if (!Save(_state.SetIconLayoutActive(false))) return;
        StopIconView();
        SyncWindows();
        RefreshPage();
        Report("已恢复普通桌面。点击「一键整理桌面」可回到上次的整理布局。");
    }

    private void StopIconView()
    {
        _iconGeneration++;
        _iconRefresh?.Stop();
        _iconVisibility?.Dispose();
        _iconVisibility = null;
        CloseLooseIcons();
    }
}
