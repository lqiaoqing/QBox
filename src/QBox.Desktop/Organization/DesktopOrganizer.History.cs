using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using QBox.Core.Organization;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer
{
    private readonly DesktopLayoutHistory _history = new();
    private readonly DispatcherTimer _zoomTimer;
    private int _wheelDelta;
    private int? _wheelSize;

    private bool SaveMovement(DesktopOrganizerState next)
    {
        var previous = _state;
        if (!Save(next)) return false;
        if (!_externalTransfer) _history.Record(previous, next);
        return true;
    }

    private bool _externalTransfer;
    private void ApplyHistory(Window window, bool redo)
    {
        // 只读目录枚举不应吞掉紧跟撤销的重做；切换布局和文件传输仍互斥。
        if (_snapshot == null || _transferring || (_busy && !_readingCatalog)) return;
        var result = _history.Apply(redo, _state, Save,
            () => DesktopFileContextMenu.SystemHistory(_source?.Handle ?? new WindowInteropHelper(window).Handle, redo, true));
        if (result == DesktopHistoryResult.Layout) _ = ApplyDesktopPresentationAsync();
        else if (result == DesktopHistoryResult.Shell)
        {
            if (_readingCatalog) _catalogOutdated = true;
            QueueIconUpdate();
        }
        else Report(redo ? "当前没有可重做的操作。" : "当前没有可撤销的操作。");
    }

    internal static int WheelSize(int size, int steps) => Math.Clamp(size + steps * 4, 16, 256);

    private void ZoomDesktop(int delta)
    {
        if (_snapshot == null || _canvases.Count == 0) return;
        _wheelDelta += delta;
        var steps = _wheelDelta / 120;
        if (steps == 0) return;
        _wheelDelta %= 120;
        var size = _wheelSize ?? _state.LooseIconSize ?? (int)Math.Round(_snapshot.Metrics.IconSize / _snapshot.Metrics.Scale);
        _wheelSize = WheelSize(size, steps);
        if (!_zoomTimer.IsEnabled) _zoomTimer.Start();
    }

    private void FlushZoom()
    {
        _zoomTimer.Stop();
        if (_wheelSize is not { } size) return;
        _wheelSize = null;
        if (size != _state.LooseIconSize) ResizeLooseIcons(size);
    }

    private void CreateFolder(Window window)
    {
        if (_snapshot == null) return;
        var path = _fileCommands.Create(true);
        if (path == null) return;
        if (window is DesktopBoxWindow box && _state.Fences.Any(f => f.Id == box.FenceId))
        {
            var next = _state.Assign([path], box.FenceId);
            // 最近格处于文档等筛选状态时，新建的文件夹需要先可见才能接收原位编辑。
            next = next with { Fences = next.Fences.Select(f => f.Id == box.FenceId && f.Kind == DesktopFenceKind.RecentFiles &&
                f.CategoryFilter is not (DesktopRecentCategoryFilter.All or DesktopRecentCategoryFilter.Folders)
                    ? f with { CategoryFilter = DesktopRecentCategoryFilter.All } : f).ToArray() };
            if (!Save(next)) Report("文件夹已创建，但未能保存所属格子。");
        }
        RememberNewIcon(path, window.PointToScreen(new Point(50, 50)), autoRename: true);
    }
}

internal enum DesktopHistoryResult { None, Layout, Shell }

internal sealed class DesktopLayoutHistory
{
    // 只保留移动影响的路径与排序。空记录是系统文件操作边界，不持有文件内容或 Shell 对象。
    private sealed record Part(DesktopIconAssignment[] Assignments, DesktopLoosePosition[] Positions,
        Dictionary<Guid, (string[]? Order, string[]? Pins)> Orders, DesktopFenceSortMode? Sort);

    private sealed record Change(HashSet<string> Paths, Part Before, Part After, int? Size);
    private readonly List<Change?> _undo = [], _redo = [];

    internal void Clear() { _undo.Clear(); _redo.Clear(); }

    private static void Push(List<Change?> stack, Change? value)
    {
        if (stack.Count >= 50) stack.RemoveAt(0);
        stack.Add(value);
    }

    internal void FileOperation()
    {
        _redo.Clear();
        Push(_undo, null);
    }

    internal void Record(DesktopOrganizerState before, DesktopOrganizerState after)
    {
        var paths = before.Assignments.Except(after.Assignments).Concat(after.Assignments.Except(before.Assignments))
            .Select(x => x.Target).Concat(before.LooseLayout.Except(after.LooseLayout).Concat(after.LooseLayout.Except(before.LooseLayout))
                .Select(x => x.Target)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var orderIds = before.Fences.Join(after.Fences, f => f.Id, f => f.Id, (a, b) => (a, b))
            .Where(p => !(p.a.ManualOrder ?? []).SequenceEqual(p.b.ManualOrder ?? []) ||
                !(p.a.PinnedTargets ?? []).SequenceEqual(p.b.PinnedTargets ?? []))
            .Select(p => p.a.Id).ToHashSet();
        if (paths.Count == 0 && orderIds.Count == 0 && before.LooseSortMode == after.LooseSortMode) return;
        Part Slice(DesktopOrganizerState s) => new(s.Assignments.Where(x => paths.Contains(x.Target)).ToArray(),
            s.LooseLayout.Where(x => paths.Contains(x.Target)).ToArray(),
            s.Fences.Where(x => orderIds.Contains(x.Id)).ToDictionary(x => x.Id, x => (x.ManualOrder, x.PinnedTargets)), s.LooseSortMode);
        _redo.Clear();
        Push(_undo, new(paths, Slice(before), Slice(after), before.LooseIconSize));
    }

    internal DesktopHistoryResult Apply(bool redo, DesktopOrganizerState state, Func<DesktopOrganizerState, bool> save, Func<bool> shell)
    {
        var source = redo ? _redo : _undo;
        var target = redo ? _undo : _redo;
        var change = source.LastOrDefault();
        if (change == null)
        {
            if (!shell()) return DesktopHistoryResult.None;
        }
        else
        {
            var expected = redo ? change.Before : change.After;
            var restore = redo ? change.After : change.Before;
            // 外部文件移动、格子删除或切换布局后，旧差异不能覆盖新的归属。
            if (state.LooseIconSize != change.Size || state.LooseSortMode != expected.Sort ||
                !state.Assignments.Where(x => change.Paths.Contains(x.Target)).ToHashSet().SetEquals(expected.Assignments) ||
                !state.LooseLayout.Where(x => change.Paths.Contains(x.Target)).ToHashSet().SetEquals(expected.Positions) ||
                restore.Assignments.Any(a => !state.Fences.Any(f => f.Id == a.BoxId)) ||
                expected.Orders.Any(p => !state.Fences.Any(f => f.Id == p.Key &&
                    (f.ManualOrder ?? []).SequenceEqual(p.Value.Order ?? []) && (f.PinnedTargets ?? []).SequenceEqual(p.Value.Pins ?? []))))
            {
                Clear();
                return DesktopHistoryResult.None;
            }
            if (!save(state with
            {
                Assignments = [.. state.Assignments.Where(x => !change.Paths.Contains(x.Target)), .. restore.Assignments],
                LooseLayout = [.. state.LooseLayout.Where(x => !change.Paths.Contains(x.Target)), .. restore.Positions],
                LooseSortMode = restore.Sort,
                Fences = state.Fences.Select(f => restore.Orders.TryGetValue(f.Id, out var order)
                    ? f with { ManualOrder = order.Order, PinnedTargets = order.Pins } : f).ToArray()
            })) return DesktopHistoryResult.None;
        }
        if (source.Count != 0) source.RemoveAt(source.Count - 1);
        Push(target, change);
        return change == null ? DesktopHistoryResult.Shell : DesktopHistoryResult.Layout;
    }
}
