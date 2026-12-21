using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using QBox.Core.Organization;
using QBox.Windows;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer
{
    private static DesktopIconMetrics ScreenMetrics(Screen screen, DesktopIconSnapshot snapshot, int? desiredSize)
    {
        var native = snapshot.Metrics;
        var scale = DesktopDisplay.Dpi(screen);
        int Pixels(int value) => (int)Math.Round(value * scale / native.Scale);
        var originalSize = Pixels(native.IconSize);
        var size = desiredSize is { } dip ? (int)Math.Round(dip * scale) : originalSize;
        var delta = Math.Max(0, size - originalSize);
        return native with
        {
            CellWidth = Math.Max(1, Pixels(native.CellWidth) + delta),
            CellHeight = Math.Max(1, Pixels(native.CellHeight) + delta),
            IconSize = size,
            // 放大时网格已同步变宽，继续减去半个增量会把首列图标和标题推到屏幕左侧。
            IconOffsetX = Pixels(native.IconOffsetX) + Math.Max(0, originalSize - size) / 2,
            IconOffsetY = Pixels(native.IconOffsetY),
            Scale = scale
        };
    }

    private static (int OriginX, int OriginY, DesktopIconMetrics Metrics) GridGeometry(Screen screen, DesktopIconSnapshot snapshot, int? iconSize)
    {
        var monitor = DesktopDisplay.Geometry(screen);
        var metrics = ScreenMetrics(screen, snapshot, iconSize);
        var area = screen.WorkingArea;
        var anchors = snapshot.Icons.Where(icon => icon.HasNativePosition && area.Contains(icon.Position.X, icon.Position.Y)).ToArray();
        // 保留原生图标的网格对齐，同时把第一个图标左边、上边还空着的格子算进去。
        var originX = area.Left + (anchors.Length == 0 ? (int)Math.Round(15 * monitor.Scale) :
            (anchors.Min(icon => icon.Position.X) - area.Left) % metrics.CellWidth);
        var originY = area.Top + (anchors.Length == 0 ? (int)Math.Round(2 * monitor.Scale) :
            (anchors.Min(icon => icon.Position.Y) - area.Top) % metrics.CellHeight);
        return (originX, originY, metrics);
    }

    private static bool IsOnGrid(int originX, int originY, DesktopIconMetrics metrics, int x, int y)
    {
        return x >= originX && y >= originY &&
            (x - originX) % metrics.CellWidth == 0 &&
            (y - originY) % metrics.CellHeight == 0;
    }

    private static IEnumerable<DesktopGridSlot> FindLooseSlots(Screen screen, DesktopIconSnapshot snapshot, int? iconSize,
        IEnumerable<DesktopLoosePosition> occupied, Point? preferred, IReadOnlyList<FenceBounds>? covered = null)
    {
        var monitor = DesktopDisplay.Geometry(screen);
        var (originX, originY, metrics) = GridGeometry(screen, snapshot, iconSize);
        // 鼠标瞄准的是可见图标，网格记录的是原生落点，两者相差原生图标偏移。
        var slots = DesktopPlacement.FreeSlots(monitor, originX, originY, metrics.CellWidth, metrics.CellHeight,
            metrics.IconSize, occupied, preferred is { } point ? (point.X - metrics.IconOffsetX, point.Y - metrics.IconOffsetY) : null);
        return covered == null ? slots : slots.Where(slot => !covered.Any(bounds =>
            slot.X < bounds.Right && slot.X + metrics.CellWidth > bounds.Left &&
            slot.Y < bounds.Bottom && slot.Y + metrics.CellHeight > bounds.Top));
    }

    private static DesktopLoosePosition[] CompleteLooseLayout(DesktopOrganizerState state, DesktopIconSnapshot snapshot,
        IReadOnlyDictionary<string, Point>? newLocations = null, IReadOnlyList<FenceBounds>? covered = null,
        DesktopDisplaySnapshot? displaySnapshot = null)
    {
        var displays = displaySnapshot ?? DesktopDisplay.CaptureSnapshot();
        if (displays.Entries.Count == 0) return state.LooseLayout;
        var assigned = state.Assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var saved = state.LooseLayout.ToDictionary(item => item.Target, StringComparer.OrdinalIgnoreCase);
        var monitors = displays.Geometries;
        // 同一轮布局的 DPI、原生网格锚点和工作区一致，下一轮重新读取以支持热插拔。
        var geometry = displays.Entries.ToDictionary(e => e.Screen.DeviceName, e => GridGeometry(e.Screen, snapshot, state.LooseIconSize), StringComparer.OrdinalIgnoreCase);
        var loose = snapshot.Icons.Where(icon => !assigned.Contains(icon.Target)).ToArray();
        var accepted = new List<DesktopLoosePosition>(loose.Length);
        var ordered = loose.OrderBy(icon => newLocations?.ContainsKey(icon.Target) == true)
            .ThenByDescending(icon => saved.ContainsKey(icon.Target)).ThenByDescending(icon => icon.HasNativePosition);
        foreach (var icon in ordered)
        {
            if (newLocations != null && newLocations.TryGetValue(icon.Target, out var origin))
            {
                var clickedEntry = displays.Entries.FirstOrDefault(item => item.Screen.WorkingArea.Contains((int)origin.X, (int)origin.Y));
                var nearest = clickedEntry == null ? null : FindLooseSlots(clickedEntry.Screen, snapshot, state.LooseIconSize, accepted, origin, covered)
                    .Cast<DesktopGridSlot?>().FirstOrDefault();
                if (nearest is { } slot)
                {
                    // 先保留已有图标的位置，再把新项目放到右键所在屏幕的最近空格，并绑定该屏身份。
                    accepted.Add(DesktopPlacement.Capture(icon.Target, clickedEntry!.Geometry, slot.Column, slot.Row, slot.X, slot.Y, bindDeviceId: true));
                    continue;
                }
            }
            var native = icon.Position;
            var nativeEntry = icon.HasNativePosition
                ? displays.FindByName(Screen.FromPoint(new(native.X, native.Y)).DeviceName) ?? displays.Primary
                : displays.Primary;
            var known = saved.TryGetValue(icon.Target, out var prior);
            var matchedEntry = known
                ? displays.Match(prior!.Anchor?.Monitor ?? prior.Monitor, prior.Anchor?.MonitorDeviceId, out _, nativeEntry)
                : nativeEntry;
            if (matchedEntry == null) continue;
            var screen = matchedEntry.Screen;
            var targetMonitor = matchedEntry.Geometry;
            var (originX, originY, metrics) = geometry.TryGetValue(screen.DeviceName, out var grid)
                ? grid : GridGeometry(screen, snapshot, state.LooseIconSize);
            DesktopLoosePosition candidate;
            if (known)
            {
                candidate = DesktopPlacement.ResolveKnown(prior!, monitors, targetMonitor, originX, originY,
                    metrics.CellWidth, metrics.CellHeight, metrics.IconSize, accepted);
            }
            else
            {
                candidate = DesktopPlacement.Capture(icon.Target, targetMonitor, 0, 0, native.X, native.Y, bindDeviceId: true);
                var area = screen.WorkingArea;
                // 确保所有新散放图标严格对齐到同一套整数网格，消除缩放切换或历史坐标混用导致的上下左右错位。
                if (!icon.HasNativePosition || !area.Contains(candidate.X, candidate.Y) ||
                    !IsOnGrid(originX, originY, metrics, candidate.X, candidate.Y) ||
                    accepted.Any(item => item.Monitor == candidate.Monitor &&
                        DesktopPlacement.Overlaps(item.X, item.Y, candidate.X, candidate.Y, metrics.CellWidth, metrics.CellHeight)))
                {
                    var point = icon.HasNativePosition ? new Point(candidate.X, candidate.Y) : (Point?)null;
                    var slots = FindLooseSlots(screen, snapshot, state.LooseIconSize, accepted, point).Take(1).ToArray();
                    if (slots.Length != 0)
                    {
                        var slot = slots[0];
                        candidate = DesktopPlacement.Capture(icon.Target, targetMonitor, slot.Column, slot.Row, slot.X, slot.Y, bindDeviceId: true);
                    }
                }
            }
            accepted.Add(candidate);
        }
        var liveLoose = loose.Select(icon => icon.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. state.LooseLayout.Where(item => !liveLoose.Contains(item.Target)), .. accepted];
    }

    private void CaptureNativeMoves()
    {
        if (_snapshot is not { } before || _canvases.Count != 0) return;
        var current = DesktopIconCatalog.ReadWithPendingFiles();
        if (before.NativeView != current.NativeView)
        {
            ScheduleHostRefresh(replace: true);
            throw new IOException("Explorer 正在重建桌面，请稍后重试。");
        }
        if (IsPossiblyRebuilding(before, current))
        {
            QueueIconUpdate();
            throw new IOException("Explorer 正在刷新图标，请稍后重试。");
        }
        var displays = DesktopDisplay.CaptureSnapshot();
        if (displays.Entries.Count == 0 ||
            (_lastTopologySignature != null && _lastTopologySignature != displays.TopologySignature))
        {
            // 显示拓扑正在变化时，不把系统重排误判为用户主动移动，避免丢掉旧锚点和设备绑定。
            ScheduleHostRefresh(replace: false);
            return;
        }
        var positions = before.Icons.Where(icon => icon.HasNativePosition)
            .ToDictionary(icon => icon.Target, icon => icon.Position, StringComparer.OrdinalIgnoreCase);
        var changed = current.Icons.Where(icon => icon.HasNativePosition &&
            positions.TryGetValue(icon.Target, out var old) && (old.X != icon.Position.X || old.Y != icon.Position.Y))
            .Select(icon => icon.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (changed.Count != 0)
        {
            var next = _state with { LooseLayout = _state.LooseLayout.Where(item => !changed.Contains(item.Target)).ToArray() };
            Save(next with { LooseLayout = CompleteLooseLayout(next, current, displaySnapshot: displays) });
        }
        _snapshot = current;
    }

    private DesktopGridSlot[] PlanCanvasDrop(string[] targets, Point point)
    {
        if (_snapshot == null || _hidden || targets.Length == 0) return [];
        var paths = targets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var live = _snapshot.Icons.Select(icon => icon.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var occupied = _state.LooseLayout.Where(item => live.Contains(item.Target) && !paths.Contains(item.Target) &&
            !_state.Assignments.Any(assignment => assignment.Target.Equals(item.Target, StringComparison.OrdinalIgnoreCase))).ToList();
        var screen = Screen.FromPoint(new((int)point.X, (int)point.Y));
        var monitor = DesktopDisplay.Geometry(screen);
        var (originX, originY, metrics) = GridGeometry(screen, _snapshot, _state.LooseIconSize);
        var prior = _state.LooseLayout.ToDictionary(item => item.Target, StringComparer.OrdinalIgnoreCase);
        var anchor = prior.GetValueOrDefault(targets[0]);
        var planned = new List<DesktopGridSlot>(targets.Length);
        foreach (var target in targets)
        {
            // 多选拖动散放图标时保持相对于主拖拽项的行列偏移，避免聚拢成一团。
            var preferred = point;
            if (anchor != null && prior.TryGetValue(target, out var entry) &&
                entry.Monitor.Equals(anchor.Monitor, StringComparison.OrdinalIgnoreCase))
                preferred = new Point(point.X + (entry.X - anchor.X), point.Y + (entry.Y - anchor.Y));
            // 首选点只影响距离排序，不影响空格集合；同屏多选共用网格。
            var picked = DesktopPlacement.FreeSlots(monitor, originX, originY, metrics.CellWidth, metrics.CellHeight,
                metrics.IconSize, occupied, (preferred.X - metrics.IconOffsetX, preferred.Y - metrics.IconOffsetY))
                .FirstOrDefault(new DesktopGridSlot(-1, -1, 0, 0));
            if (picked.Column < 0) return [];
            planned.Add(picked);
            occupied.Add(DesktopPlacement.Capture(target, monitor, picked.Column, picked.Row, picked.X, picked.Y));
        }
        return [.. planned];
    }

    private bool DropOnCanvas(string[] targets, Point point)
    {
        var accepted = AvailableTargets(targets);
        if (accepted.Length == 0) return false;
        var placements = PlanCanvasDrop(accepted, point);
        if (placements.Length == 0) { Report("当前屏幕可用位置不足。"); return false; }
        var screen = Screen.FromPoint(new((int)point.X, (int)point.Y));
        var displays = DesktopDisplay.CaptureSnapshot();
        var monitor = displays.FindByName(screen.DeviceName)?.Geometry ?? DesktopDisplay.Geometry(screen);
        var changed = accepted.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var layout = _state.LooseLayout.Where(item => !changed.Contains(item.Target));
        var added = accepted.Zip(placements, (target, slot) =>
            DesktopPlacement.Capture(target, monitor, slot.Column, slot.Row, slot.X, slot.Y, bindDeviceId: true));
        var looseOnly = !_externalTransfer && _canvases.ContainsKey(screen.DeviceName) &&
            !_state.Assignments.Any(item => changed.Contains(item.Target)) &&
            !_state.Fences.Any(fence => fence.PinnedTargets?.Any(changed.Contains) == true);
        if (!SaveMovement(_state.Assign(accepted, null) with { LooseSortMode = null, LooseLayout = [.. layout, .. added] })) return false;
        // 散放图标换位置不改变格子、挂件或宿主；跨屏后仍需按目标 DPI 请求位图。
        if (looseOnly)
        {
            LoadMissingImages();
            PresentCanvases();
        }
        else _ = ApplyDesktopPresentationAsync();
        return true;
    }

    private bool HandleCanvasDrop(DesktopDrop drop, Point point, nint handle) =>
        HandleDrop(drop, handle, paths => DropOnCanvas(paths, point));

    private bool HandleFenceDrop(DesktopDrop drop, Guid fence, nint handle, string? insertTarget, bool insertAfter) =>
        HandleDrop(drop, handle, paths => DropOnFence(fence, paths, insertTarget, insertAfter));

    private bool HandleDrop(DesktopDrop drop, nint handle, Func<string[], bool> place)
    {
        if (_disposed || _transferring || _snapshot == null) return false;
        _transferring = true;
        try
        {
            if (drop is { Internal: true, Folder: null }) return place(drop.Paths);
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var target = drop.Folder ?? desktop;
            if (drop.Folder == null && _canvases.Count == 0) CaptureNativeMoves();
            var known = drop.Folder == null ? AvailableTargets(drop.Paths) : [];
            var incoming = drop.Paths.Except(known, StringComparer.OrdinalIgnoreCase)
                .Where(path => !string.Equals(Path.GetDirectoryName(path), target, StringComparison.OrdinalIgnoreCase)).ToArray();
            var moving = drop.Effect == DragDropEffects.Move;
            var transferred = DesktopShellActions.TransferToFolder(_source?.Handle ?? handle, incoming, target, moving);
            _externalTransfer = transferred.Length != 0;
            if (_externalTransfer) _history.FileOperation();
            if (_disposed || _snapshot is not { } snapshot) return transferred.Length != 0;
            if (drop.Folder != null)
            {
                if (moving && transferred.Length != 0)
                {
                    var moved = incoming.Where(path => !File.Exists(path) && !Directory.Exists(path))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    _removed.UnionWith(moved);
                    // 移动成功后立即撤掉源图标，文件监听随后持久化格子和散放位置的变化。
                    var remaining = snapshot.Icons.Where(icon => !moved.Contains(icon.Target)).ToArray();
                    if (remaining.Length != snapshot.Icons.Length)
                    {
                        _snapshot = snapshot with { Icons = remaining };
                        Present();
                    }
                }
                QueueIconUpdate();
                return transferred.Length != 0;
            }
            // 文件已落盘即可归格，Explorer 枚举慢一拍时由下一次文件通知补齐原生元数据。
            var present = snapshot.Icons.Select(icon => icon.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var newIcons = transferred.Where(present.Add).Select(path => DesktopIconCatalog.ReadPendingIcon(path, snapshot.Metrics)).ToArray();
            _snapshot = snapshot with { Icons = [.. snapshot.Icons, .. newIcons] };
            var placed = place([.. known, .. transferred]);
            QueueIconUpdate();
            return placed || transferred.Length != 0;
        }
        catch (OperationCanceledException) { QueueIconUpdate(); return false; }
        catch (Exception error) when (IsFileError(error) || error is COMException or Win32Exception or InvalidOperationException or ArgumentException)
        {
            _log(error);
            Report(error.Message);
            QueueIconUpdate();
            return false;
        }
        finally
        {
            _externalTransfer = false;
            _transferring = false;
            RunQueuedAction();
        }
    }

    private void SortLooseIcons(DesktopFenceSortMode mode)
    {
        if (_snapshot == null || _canvases.Count == 0) return;
        var next = _state;
        var icons = _snapshot.Icons.ToDictionary(icon => icon.Target, StringComparer.OrdinalIgnoreCase);
        var assigned = next.Assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var loose = next.LooseLayout.Where(position => icons.ContainsKey(position.Target) && !assigned.Contains(position.Target)).ToArray();
        var priorByTarget = loose.ToDictionary(item => item.Target, StringComparer.OrdinalIgnoreCase);
        var sorted = new List<DesktopLoosePosition>(loose.Length);
        foreach (var screen in Screen.AllScreens)
        {
            var items = DesktopItemOrganizer.SortLoose(loose.Where(item => item.Monitor == screen.DeviceName).Select(item => icons[item.Target]), mode);
            var slots = FindLooseSlots(screen, _snapshot, next.LooseIconSize, [], null).Take(items.Length).ToArray();
            if (slots.Length != items.Length) { Report("当前屏幕可用位置不足。"); return; }
            var monitor = DesktopDisplay.Geometry(screen);
            // 排序不借机补绑物理设备身份，保留每个图标原有的绑定状态。
            sorted.AddRange(items.Zip(slots, (icon, slot) =>
            {
                var priorDeviceId = priorByTarget.GetValueOrDefault(icon.Target)?.Anchor?.MonitorDeviceId;
                var captured = DesktopPlacement.Capture(icon.Target, monitor, slot.Column, slot.Row, slot.X, slot.Y, bindDeviceId: false);
                return priorDeviceId != null && captured.Anchor != null
                    ? captured with { Anchor = captured.Anchor with { MonitorDeviceId = priorDeviceId } }
                    : captured;
            }));
        }
        if (!SaveMovement(next with { LooseSortMode = mode, LooseLayout = [.. next.LooseLayout.Except(loose), .. sorted] })) return;
        LoadMissingImages();
        PresentCanvases();
    }

    private void ResizeLooseIcons(int size)
    {
        if (_snapshot == null) return;
        _wheelSize = null;
        var next = _state with { LooseIconSize = size };
        var assigned = next.Assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visible = _snapshot.Icons.Where(icon => !assigned.Contains(icon.Target)).Select(icon => icon.Target)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var screen in Screen.AllScreens)
        {
            var count = next.LooseLayout.Count(p => p.Monitor == screen.DeviceName && visible.Contains(p.Target));
            if (count > 0 && FindLooseSlots(screen, _snapshot, size, [], null).Take(count).Count() < count)
            {
                Report("当前屏幕已没有足够的图标位置。");
                return;
            }
        }
        if (!Save(next with { LooseLayout = CompleteLooseLayout(next, _snapshot) })) return;
        LoadMissingImages(resizing: true);
        PresentCanvases();
    }

    private void ToggleLooseIcons()
    {
        if (!_hidden) { SetLooseIconsVisible(!_state.LooseIconsVisible); return; }
        _hidden = false;
        SetLooseIconsVisible(true);
    }

    private void SetLooseIconsVisible(bool visible)
    {
        if (_snapshot == null) return;
        if (!visible && _canvases.Count == 0)
        {
            try { CaptureNativeMoves(); }
            catch (Exception error) when (IsFileError(error) || error is COMException or InvalidOperationException)
            { _log(error); Report(error.Message); return; }
        }
        if (Save(_state with { LooseIconsVisible = visible })) _ = ApplyDesktopPresentationAsync();
    }
}
