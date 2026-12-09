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
            IconOffsetX = Pixels(native.IconOffsetX) + (originalSize - size) / 2,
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
        var originX = anchors.Length == 0 ? area.Left + (int)Math.Round(15 * monitor.Scale) : anchors.Min(icon => icon.Position.X);
        var originY = anchors.Length == 0 ? area.Top + (int)Math.Round(2 * monitor.Scale) : anchors.Min(icon => icon.Position.Y);
        return (originX, originY, metrics);
    }

    private static IEnumerable<DesktopGridSlot> FindLooseSlots(Screen screen, DesktopIconSnapshot snapshot, int? iconSize,
        IEnumerable<DesktopLoosePosition> occupied, Point? preferred)
    {
        var monitor = DesktopDisplay.Geometry(screen);
        var (originX, originY, metrics) = GridGeometry(screen, snapshot, iconSize);
        // 鼠标瞄准的是可见图标，网格记录的是原生落点，两者相差原生图标偏移。
        return DesktopPlacement.FreeSlots(monitor, originX, originY, metrics.CellWidth, metrics.CellHeight,
            metrics.IconSize, occupied, preferred is { } point ? (point.X - metrics.IconOffsetX, point.Y - metrics.IconOffsetY) : null);
    }

    private static DesktopLoosePosition[] CompleteLooseLayout(DesktopOrganizerState state, DesktopIconSnapshot snapshot,
        bool useWindowsPositions = false)
    {
        var assigned = state.Assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var saved = state.LooseLayout.ToDictionary(item => item.Target, StringComparer.OrdinalIgnoreCase);
        var screens = Screen.AllScreens;
        var monitors = screens.Select(DesktopDisplay.Geometry).ToArray();
        var loose = snapshot.Icons.Where(icon => !assigned.Contains(icon.Target)).ToArray();
        // 显式采用 Windows 位置时，只替换本次能读取原生位置的散放图标；已入格或暂不可见的坐标照常保留。
        if (useWindowsPositions)
            foreach (var icon in loose.Where(icon => icon.HasNativePosition)) saved.Remove(icon.Target);
        var legacyGrids = loose.Select(icon => saved.GetValueOrDefault(icon.Target)).OfType<DesktopLoosePosition>()
            .Where(item => item.Anchor is { GridCol: null } anchor &&
                (!item.Monitor.Equals(anchor.Monitor, StringComparison.OrdinalIgnoreCase) ||
                 !monitors.Any(monitor => monitor.Name.Equals(anchor.Monitor, StringComparison.OrdinalIgnoreCase))))
            .GroupBy(item => item.Anchor!.Monitor, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => DesktopPlacement.InferSavedGrid(group.Select(item => item.Anchor!)),
                StringComparer.OrdinalIgnoreCase);
        var accepted = new List<DesktopLoosePosition>(loose.Length);
        foreach (var icon in loose.OrderByDescending(icon => saved.ContainsKey(icon.Target)).ThenByDescending(icon => icon.HasNativePosition))
        {
            var native = icon.Position;
            var fallback = icon.HasNativePosition ? Screen.FromPoint(new(native.X, native.Y)) : Screen.PrimaryScreen!;
            var monitor = DesktopDisplay.Geometry(fallback);
            var known = saved.TryGetValue(icon.Target, out var prior);
            var screen = screens.FirstOrDefault(item => item.DeviceName == (prior?.Anchor?.Monitor ?? prior?.Monitor)) ?? fallback;
            var (originX, originY, metrics) = GridGeometry(screen, snapshot, state.LooseIconSize);
            var anchor = prior?.Anchor;
            if (anchor is { GridCol: null } && legacyGrids.GetValueOrDefault(anchor.Monitor) is { } grid &&
                grid.CellWidth * metrics.Scale >= 1.5 * metrics.CellWidth && grid.CellHeight * metrics.Scale >= 1.5 * metrics.CellHeight)
            {
                var (column, row) = grid.CellOf(anchor);
                // 旧版只更新了回退屏幕的临时格号。将恢复出的原行列写入锚点，原屏重新出现时仍沿用同一格号。
                anchor = anchor with { GridCol = column, GridRow = row };
            }
            var candidate = known ? DesktopPlacement.Project(prior!, monitors, monitor, metrics.IconSize, metrics.CellHeight) :
                DesktopPlacement.Capture(icon.Target, monitor, Math.Max(0, (native.X - originX) / metrics.CellWidth),
                    Math.Max(0, (native.Y - originY) / metrics.CellHeight), native.X, native.Y);
            if (anchor is { GridCol: int preferredCol, GridRow: int preferredRow })
            {
                candidate = candidate with { Anchor = anchor, GridCol = preferredCol, GridRow = preferredRow,
                    X = (int)Math.Min(int.MaxValue, originX + (long)preferredCol * metrics.CellWidth),
                    Y = (int)Math.Min(int.MaxValue, originY + (long)preferredRow * metrics.CellHeight) };
            }
            var area = screen.WorkingArea;
            var onGrid = candidate.X >= originX && candidate.Y >= originY &&
                (candidate.X - originX) % metrics.CellWidth == 0 && (candidate.Y - originY) % metrics.CellHeight == 0;
            // 确保所有散放图标严格对齐到同一套整数网格，消除缩放切换或历史坐标混用导致的上下左右错位。
            if ((!known && !icon.HasNativePosition) || !onGrid ||
                candidate.X > area.Right - metrics.IconSize || candidate.Y > area.Bottom - metrics.CellHeight ||
                accepted.Any(item => item.Monitor == candidate.Monitor &&
                    DesktopPlacement.Overlaps(item.X, item.Y, candidate.X, candidate.Y, metrics.CellWidth, metrics.CellHeight)))
            {
                var point = known || icon.HasNativePosition ? new Point(candidate.X, candidate.Y) : (Point?)null;
                var slots = FindLooseSlots(screen, snapshot, state.LooseIconSize, accepted, point).Take(1).ToArray();
                if (slots.Length != 0)
                {
                    var slot = slots[0];
                    candidate = DesktopPlacement.Capture(icon.Target, DesktopDisplay.Geometry(screen), slot.Column, slot.Row, slot.X, slot.Y);
                    // 自动避让只改变当前落点。屏幕缩小或短暂失联后，仍可回到原先的格号。
                    if (anchor != null && (anchor.GridCol.HasValue || anchor.Monitor != candidate.Monitor))
                        candidate = candidate with { Anchor = anchor };
                }
            }
            else if (candidate.Anchor is { GridCol: null } aligned && aligned.Monitor == candidate.Monitor)
            {
                var column = (candidate.X - originX) / metrics.CellWidth;
                var row = (candidate.Y - originY) / metrics.CellHeight;
                candidate = candidate with { GridCol = column, GridRow = row, Anchor = aligned with { GridCol = column, GridRow = row } };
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
        var positions = before.Icons.Where(icon => icon.HasNativePosition)
            .ToDictionary(icon => icon.Target, icon => icon.Position, StringComparer.OrdinalIgnoreCase);
        var changed = current.Icons.Where(icon => icon.HasNativePosition &&
            (!positions.TryGetValue(icon.Target, out var old) || old.X != icon.Position.X || old.Y != icon.Position.Y))
            .Select(icon => icon.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (changed.Count != 0)
        {
            var next = _state with { LooseLayout = _state.LooseLayout.Where(item => !changed.Contains(item.Target)).ToArray() };
            Save(next with { LooseLayout = CompleteLooseLayout(next, current) });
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
            var slot = FindLooseSlots(screen, _snapshot, _state.LooseIconSize, occupied, preferred).Cast<DesktopGridSlot?>().FirstOrDefault()
                ?? FindLooseSlots(screen, _snapshot, _state.LooseIconSize, occupied, point).Cast<DesktopGridSlot?>().FirstOrDefault();
            if (slot is not { } picked) return [];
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
        var monitor = DesktopDisplay.Geometry(screen);
        var changed = accepted.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var layout = _state.LooseLayout.Where(item => !changed.Contains(item.Target));
        var added = accepted.Zip(placements, (target, slot) =>
            DesktopPlacement.Capture(target, monitor, slot.Column, slot.Row, slot.X, slot.Y));
        if (!Save(_state.Assign(accepted, null) with { LooseSortMode = null, LooseLayout = [.. layout, .. added] })) return false;
        _ = ApplyDesktopPresentationAsync();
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
        var sorted = new List<DesktopLoosePosition>(loose.Length);
        foreach (var screen in Screen.AllScreens)
        {
            var items = DesktopItemOrganizer.SortLoose(loose.Where(item => item.Monitor == screen.DeviceName).Select(item => icons[item.Target]), mode);
            var slots = FindLooseSlots(screen, _snapshot, next.LooseIconSize, [], null).Take(items.Length).ToArray();
            if (slots.Length != items.Length) { Report("当前屏幕可用位置不足。"); return; }
            var monitor = DesktopDisplay.Geometry(screen);
            sorted.AddRange(items.Zip(slots, (icon, slot) =>
                DesktopPlacement.Capture(icon.Target, monitor, slot.Column, slot.Row, slot.X, slot.Y)));
        }
        if (!Save(next with { LooseSortMode = mode, LooseLayout = [.. next.LooseLayout.Except(loose), .. sorted] })) return;
        LoadMissingImages();
        PresentCanvases();
    }

    private void ResizeLooseIcons(int size)
    {
        if (_snapshot == null) return;
        var next = _state with { LooseIconSize = size };
        if (!Save(next with { LooseLayout = CompleteLooseLayout(next, _snapshot) })) return;
        LoadMissingImages();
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
