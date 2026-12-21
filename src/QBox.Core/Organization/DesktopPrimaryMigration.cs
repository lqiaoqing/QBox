namespace QBox.Core.Organization;

public sealed record DesktopPrimaryMigrationResult(
    bool Success,
    bool HasChanges,
    bool LimitedProtection,
    string? SnapshotName,
    DesktopOrganizerState? CandidateState,
    string? ErrorMessage,
    int AdjustedCount = 0);

/// <summary>
/// 计算「移至主显示器」候选布局：原样迁移有效格子、可见散放图标和已有助手位置，
/// 仅对越界方向沿工作区边界限界，允许重叠，不自动重排、不强制避让、不移动实际文件。
/// </summary>
public static class DesktopPrimaryMigration
{
    private const double CoordinateEpsilon = 0.0001;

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
        var limitedProtection = string.IsNullOrWhiteSpace(primary.DeviceId);

        if (workW <= 0 || workH <= 0 || !double.IsFinite(workW) || !double.IsFinite(workH))
            return new(false, false, limitedProtection, null, null, "主显示器可用区域无效，已取消迁移。");

        var migratedFences = new DesktopFence[state.Fences.Length];
        var anyChanged = false;
        var adjustedCount = 0;

        // 按原顺序迁移格子：只换屏绑定并按实际尺寸对越界轴限界，保留 double 精度和原始尺寸。
        for (var i = 0; i < state.Fences.Length; i++)
        {
            var fence = state.Fences[i];
            var visualH = fence.Collapsed ? 36d : fence.Height;
            var newLeft = Math.Clamp(fence.Left, 0, Math.Max(0, workW - fence.Width));
            var newTop = Math.Clamp(fence.Top, 0, Math.Max(0, workH - visualH));
            if (Math.Abs(newLeft - fence.Left) > CoordinateEpsilon || Math.Abs(newTop - fence.Top) > CoordinateEpsilon)
                adjustedCount++;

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
            migratedFences[i] = nextFence;
        }

        // 仅迁移已存在的助手位置；缺少助手位置时不创建窗口，保留显隐、锁定、折叠和外观。
        var widgets = state.Widgets;
        if (widgets?.AssistantPlacement is { } assistant)
        {
            var visualH = assistant.Collapsed ? 34d : assistant.Height;
            var newLeft = Math.Clamp(assistant.Left, 0, Math.Max(0, workW - assistant.Width));
            var newTop = Math.Clamp(assistant.Top, 0, Math.Max(0, workH - visualH));
            if (Math.Abs(newLeft - assistant.Left) > CoordinateEpsilon || Math.Abs(newTop - assistant.Top) > CoordinateEpsilon)
                adjustedCount++;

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

        // 仅迁移当前可见且未归格的散放图标；历史未参与条目保持原样，不吸附网格、不避让。
        var assigned = state.Assignments.Select(a => a.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var migratedLoose = new DesktopLoosePosition[state.LooseLayout.Length];
        var safeCellW = Math.Max(1, cellWidth);
        var safeCellH = Math.Max(1, cellHeight);

        for (var i = 0; i < state.LooseLayout.Length; i++)
        {
            var item = state.LooseLayout[i];
            if (!liveLooseTargets.Contains(item.Target) || assigned.Contains(item.Target))
            {
                migratedLoose[i] = item;
                continue;
            }

            double offsetX;
            double offsetY;
            if (item.Anchor is { } anchor)
            {
                offsetX = anchor.OffsetX;
                offsetY = anchor.OffsetY;
            }
            else
            {
                // 旧记录没有锚点时，按可确认的源屏工作区原点与缩放换算偏移。
                var source = DesktopPlacement.MatchMonitor(monitors, item.Monitor, null, primary).Monitor ?? primary;
                offsetX = (item.X - source.WorkArea.Left) / source.Scale;
                offsetY = (item.Y - source.WorkArea.Top) / source.Scale;
            }

            var rawX = Math.Round(primary.WorkArea.Left + offsetX * primary.Scale);
            var rawY = Math.Round(primary.WorkArea.Top + offsetY * primary.Scale);
            var maxX = Math.Max(primary.WorkArea.Left, primary.WorkArea.Right - iconSize);
            var maxY = Math.Max(primary.WorkArea.Top, primary.WorkArea.Bottom - cellHeight);
            var x = (int)Math.Clamp(rawX, primary.WorkArea.Left, maxX);
            var y = (int)Math.Clamp(rawY, primary.WorkArea.Top, maxY);
            if (x != (int)rawX || y != (int)rawY)
                adjustedCount++;

            var col = Math.Max(0, (x - originX) / safeCellW);
            var row = Math.Max(0, (y - originY) / safeCellH);
            var placed = DesktopPlacement.Capture(item.Target, primary, col, row, x, y, bindDeviceId: true);

            if (!string.Equals(item.Monitor, placed.Monitor, StringComparison.OrdinalIgnoreCase) ||
                item.X != placed.X ||
                item.Y != placed.Y ||
                !string.Equals(item.Anchor?.Monitor, placed.Anchor?.Monitor, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(item.Anchor?.MonitorDeviceId, placed.Anchor?.MonitorDeviceId, StringComparison.OrdinalIgnoreCase))
                anyChanged = true;

            migratedLoose[i] = placed;
        }

        if (!anyChanged)
            return new(true, false, limitedProtection, null, null, null, 0);

        var snapshotName = MakeUniqueSnapshotName(state.SavedLayouts, snapshotBaseName);
        var backup = state.CaptureLayout(snapshotName);
        var candidate = state with
        {
            Fences = migratedFences,
            LooseLayout = migratedLoose,
            Widgets = widgets,
            SavedLayouts = [.. state.SavedLayouts, backup]
        };

        return new(true, true, limitedProtection, snapshotName, candidate, null, adjustedCount);
    }

    private static bool SamePlacement(string? m1, string? d1, double l1, double t1,
        string? m2, string? d2, double l2, double t2) =>
        string.Equals(m1, m2, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(d1, d2, StringComparison.OrdinalIgnoreCase) &&
        Math.Abs(l1 - l2) < CoordinateEpsilon &&
        Math.Abs(t1 - t2) < CoordinateEpsilon;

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
