namespace QBox.Core.Organization;

public sealed record DesktopPrimaryMigrationResult(
    bool Success,
    bool HasChanges,
    bool LimitedProtection,
    string? SnapshotName,
    DesktopOrganizerState? CandidateState,
    string? ErrorMessage);

/// <summary>
/// 计算「移至主显示器」候选布局：仅迁移有效格子、可见散放图标和已有助手位置，
/// 保持文件归属、排序、外观及其他小组件不变；空间不足时整体取消，不产生部分迁移。
/// </summary>
public static class DesktopPrimaryMigration
{
    public static DesktopPrimaryMigrationResult Plan(
        DesktopOrganizerState state,
        IReadOnlyList<DesktopMonitorGeometry> monitors,
        DesktopMonitorGeometry primary,
        IReadOnlySet<string> liveLooseTargets,
        int originX,
        int originY,
        int cellWidth,
        int cellHeight,
        int iconSize,
        string snapshotBaseName)
    {
        var workW = primary.WorkArea.Width / primary.Scale;
        var workH = primary.WorkArea.Height / primary.Scale;
        var intW = (int)Math.Floor(workW);
        var intH = (int)Math.Floor(workH);
        var limitedProtection = string.IsNullOrWhiteSpace(primary.DeviceId);

        if (workW <= 0 || workH <= 0 || intW <= 0 || intH <= 0)
            return new(false, false, limitedProtection, null, null, "主显示器可用区域无效，已取消迁移。");

        bool IsOnPrimary(string? monitorName, string? deviceId)
        {
            var m = DesktopPlacement.MatchMonitor(monitors, monitorName, deviceId);
            return m.Monitor != null &&
                   !m.IsTemporaryFallback &&
                   m.Monitor.Name.Equals(primary.Name, StringComparison.OrdinalIgnoreCase);
        }

        FenceBounds ClampBox(double left, double top, double width, double height, double minW, double minH)
        {
            var w = Math.Min(Math.Max(width, minW), workW);
            var h = Math.Min(Math.Max(height, minH), workH);
            var x = Math.Clamp(left, 0, Math.Max(0, workW - w));
            var y = Math.Clamp(top, 0, Math.Max(0, workH - h));
            return new((int)Math.Floor(x), (int)Math.Floor(y), (int)Math.Ceiling(x + w), (int)Math.Ceiling(y + h));
        }

        static bool OverlapsAny(FenceBounds rect, IReadOnlyList<FenceBounds> others) =>
            others.Any(o => rect.Left < o.Right && rect.Right > o.Left && rect.Top < o.Bottom && rect.Bottom > o.Top);

        var occupiedBoxes = new List<FenceBounds>();
        var migratedFences = new DesktopFence[state.Fences.Length];
        var anyChanged = false;

        // 优先保留已在主屏的格子位置，再迁移副屏/缺失屏格子。
        var fenceOrder = state.Fences
            .Select((fence, index) => (Fence: fence, Index: index, OnPrimary: IsOnPrimary(fence.Monitor, fence.MonitorDeviceId)))
            .OrderByDescending(item => item.OnPrimary);

        foreach (var (fence, index, onPrimary) in fenceOrder)
        {
            var visualH = fence.Collapsed ? 36 : fence.Height;
            if (fence.Width > workW || visualH > workH)
                return new(false, false, limitedProtection, null, null, $"主显示器空间不足，无法容纳格子「{fence.Name}」。");

            var clamped = ClampBox(fence.Left, fence.Top, fence.Width, visualH, 190, fence.Collapsed ? 36 : 114);
            double newLeft = clamped.Left;
            double newTop = clamped.Top;
            if (!onPrimary && OverlapsAny(clamped, occupiedBoxes))
            {
                var slot = DesktopBoxLayout.FindSlot(intW, intH, occupiedBoxes, fileBox: fence.Kind == DesktopFenceKind.RecentFiles);
                if (slot is not { } picked)
                    return new(false, false, limitedProtection, null, null, $"主显示器可用空间不足，无法容纳格子「{fence.Name}」，已取消迁移。");
                newLeft = picked.Left;
                newTop = picked.Top;
                clamped = new((int)Math.Floor(newLeft), (int)Math.Floor(newTop),
                    (int)Math.Ceiling(newLeft + fence.Width), (int)Math.Ceiling(newTop + visualH));
            }
            occupiedBoxes.Add(clamped);

            var nextFence = fence with
            {
                Monitor = primary.Name,
                MonitorDeviceId = primary.DeviceId,
                Left = newLeft,
                Top = newTop
            };
            if (!SamePlacement(fence.Monitor, fence.MonitorDeviceId, fence.Left, fence.Top,
                    nextFence.Monitor, nextFence.MonitorDeviceId, nextFence.Left, nextFence.Top))
                anyChanged = true;
            migratedFences[index] = nextFence;
        }

        // 仅迁移已存在的助手位置；缺少助手位置时不创建窗口，保留显隐、锁定、折叠和外观。
        var widgets = state.Widgets;
        if (widgets?.AssistantPlacement is { } assistant)
        {
            var onPrimary = IsOnPrimary(assistant.Monitor, assistant.MonitorDeviceId);
            var visualH = assistant.Collapsed ? 34 : assistant.Height;
            if (assistant.Width > workW || visualH > workH)
                return new(false, false, limitedProtection, null, null, "主显示器空间不足，无法容纳桌面助手。");

            var clamped = ClampBox(assistant.Left, assistant.Top, assistant.Width, visualH, 176, assistant.Collapsed ? 34 : 108);
            double newLeft = clamped.Left;
            double newTop = clamped.Top;
            if (!onPrimary && OverlapsAny(clamped, occupiedBoxes))
            {
                var slot = DesktopBoxLayout.FindWidgetSlot(intW, intH, occupiedBoxes, (int)Math.Ceiling(assistant.Width), (int)Math.Ceiling(visualH), null);
                if (slot is not { } picked)
                    return new(false, false, limitedProtection, null, null, "主显示器可用空间不足，无法容纳桌面助手，已取消迁移。");
                newLeft = picked.Left;
                newTop = picked.Top;
                clamped = new((int)Math.Floor(newLeft), (int)Math.Floor(newTop),
                    (int)Math.Ceiling(newLeft + assistant.Width), (int)Math.Ceiling(newTop + visualH));
            }
            occupiedBoxes.Add(clamped);

            var nextAssistant = assistant with
            {
                Monitor = primary.Name,
                MonitorDeviceId = primary.DeviceId,
                Left = newLeft,
                Top = newTop
            };
            if (!SamePlacement(assistant.Monitor, assistant.MonitorDeviceId, assistant.Left, assistant.Top,
                    nextAssistant.Monitor, nextAssistant.MonitorDeviceId, nextAssistant.Left, nextAssistant.Top))
                anyChanged = true;
            widgets = widgets with { AssistantPlacement = nextAssistant };
        }

        // 仅迁移当前可见且未归格的散放图标，历史未参与条目保持原样。
        var assigned = state.Assignments.Select(a => a.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var untouchedLoose = new List<DesktopLoosePosition>();
        var visibleLoose = new List<DesktopLoosePosition>();
        foreach (var item in state.LooseLayout)
        {
            if (liveLooseTargets.Contains(item.Target) && !assigned.Contains(item.Target))
                visibleLoose.Add(item);
            else
                untouchedLoose.Add(item);
        }

        var acceptedLoose = new List<DesktopLoosePosition>(visibleLoose.Count);
        var looseOrder = visibleLoose
            .Select(item => (Item: item, OnPrimary: IsOnPrimary(item.Anchor?.Monitor ?? item.Monitor, item.Anchor?.MonitorDeviceId)))
            .OrderByDescending(entry => entry.OnPrimary);

        foreach (var (item, onPrimary) in looseOrder)
        {
            var effectiveAnchor = item.Anchor ?? new DesktopAnchor(item.Monitor,
                (item.X - primary.WorkArea.Left) / primary.Scale,
                (item.Y - primary.WorkArea.Top) / primary.Scale);
            var targetX = (int)Math.Clamp(Math.Round(primary.WorkArea.Left + effectiveAnchor.OffsetX * primary.Scale),
                primary.WorkArea.Left, Math.Max(primary.WorkArea.Left, primary.WorkArea.Right - iconSize));
            var targetY = (int)Math.Clamp(Math.Round(primary.WorkArea.Top + effectiveAnchor.OffsetY * primary.Scale),
                primary.WorkArea.Top, Math.Max(primary.WorkArea.Top, primary.WorkArea.Bottom - cellHeight));
            var onGrid = targetX >= originX && targetY >= originY &&
                         (targetX - originX) % cellWidth == 0 &&
                         (targetY - originY) % cellHeight == 0;
            var collides = acceptedLoose.Any(o => DesktopPlacement.Overlaps(o.X, o.Y, targetX, targetY, cellWidth, cellHeight));

            DesktopLoosePosition placed;
            if (onPrimary && onGrid && !collides)
            {
                placed = DesktopPlacement.Capture(item.Target, primary,
                    (targetX - originX) / cellWidth, (targetY - originY) / cellHeight, targetX, targetY, bindDeviceId: true);
            }
            else
            {
                var slot = DesktopPlacement.FreeSlots(primary, originX, originY, cellWidth, cellHeight, iconSize,
                        acceptedLoose, (targetX + iconSize / 2.0, targetY + iconSize / 2.0))
                    .Cast<DesktopGridSlot?>().FirstOrDefault();
                if (slot is not { } picked)
                    return new(false, false, limitedProtection, null, null, "主显示器可用空间不足，无法容纳全部散放图标，已取消迁移。");
                placed = DesktopPlacement.Capture(item.Target, primary, picked.Column, picked.Row, picked.X, picked.Y, bindDeviceId: true);
            }

            if (!onPrimary ||
                item.Monitor != placed.Monitor ||
                item.X != placed.X || item.Y != placed.Y ||
                !string.Equals(item.Anchor?.MonitorDeviceId, placed.Anchor?.MonitorDeviceId, StringComparison.OrdinalIgnoreCase))
                anyChanged = true;

            acceptedLoose.Add(placed);
        }

        if (!anyChanged)
            return new(true, false, limitedProtection, null, null, null);

        var snapshotName = MakeUniqueSnapshotName(state.SavedLayouts, snapshotBaseName);
        var backup = state.CaptureLayout(snapshotName);
        var candidate = state with
        {
            Fences = migratedFences,
            LooseLayout = [.. untouchedLoose, .. acceptedLoose],
            Widgets = widgets,
            SavedLayouts = [.. state.SavedLayouts, backup]
        };

        return new(true, true, limitedProtection, snapshotName, candidate, null);
    }

    private static bool SamePlacement(string? m1, string? d1, double l1, double t1,
        string? m2, string? d2, double l2, double t2) =>
        string.Equals(m1, m2, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(d1, d2, StringComparison.OrdinalIgnoreCase) &&
        Math.Abs(l1 - l2) < 0.01 &&
        Math.Abs(t1 - t2) < 0.01;

    private static string MakeUniqueSnapshotName(DesktopSavedSnapshot[] existing, string baseName)
    {
        var names = existing.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!names.Contains(baseName)) return baseName;
        for (var i = 2; ; i++)
        {
            var candidate = $"{baseName} ({i})";
            if (!names.Contains(candidate)) return candidate;
        }
    }
}
