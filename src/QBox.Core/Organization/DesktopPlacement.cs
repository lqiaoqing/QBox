namespace QBox.Core.Organization;

public sealed record DesktopAnchor(string Monitor, double OffsetX, double OffsetY);
public sealed record DesktopMonitorGeometry(string Name, FenceBounds WorkArea, double Scale);
public readonly record struct DesktopGridSlot(int Column, int Row, int X, int Y);

public static class DesktopPlacement
{
    public static (double X, double Y) ToLocal(DesktopMonitorGeometry monitor, int x, int y) =>
        ((x - monitor.WorkArea.Left) / monitor.Scale, (y - monitor.WorkArea.Top) / monitor.Scale);

    public static IEnumerable<DesktopGridSlot> FreeSlots(DesktopMonitorGeometry monitor, int originX, int originY,
        int cellWidth, int cellHeight, int iconSize, IEnumerable<DesktopLoosePosition> occupied, (double X, double Y)? near)
    {
        var area = monitor.WorkArea;
        originX = Math.Clamp(originX, area.Left, Math.Max(area.Left, area.Right - iconSize));
        originY = Math.Clamp(originY, area.Top, Math.Max(area.Top, area.Bottom - cellHeight));
        var columns = Math.Max(0, (area.Right - originX - iconSize + cellWidth) / cellWidth);
        var rows = Math.Max(0, (area.Bottom - originY) / cellHeight);
        // 一个未对齐的图标最多覆盖四格。按原有严格相交条件标记，避免逐格扫描全部图标。
        var blocked = new bool[columns * rows];
        foreach (var item in occupied)
        {
            if (!item.Monitor.Equals(monitor.Name, StringComparison.OrdinalIgnoreCase)) continue;
            var left = (int)Math.Floor((item.X - originX) / (double)cellWidth);
            var top = (int)Math.Floor((item.Y - originY) / (double)cellHeight);
            for (var col = Math.Max(0, left); col <= left + 1 && col < columns; col++)
                for (var row = Math.Max(0, top); row <= top + 1 && row < rows; row++)
                    if (Overlaps(item.X, item.Y, originX + col * cellWidth, originY + row * cellHeight, cellWidth, cellHeight))
                        blocked[col * rows + row] = true;
        }
        IEnumerable<DesktopGridSlot> Available()
        {
            for (var col = 0; col < columns; col++)
                for (var row = 0; row < rows; row++)
                    if (!blocked[col * rows + row])
                        yield return new(col, row, originX + col * cellWidth, originY + row * cellHeight);
        }
        var slots = Available();
        // 先按桌面逐列生成，离鼠标同样近的空格仍保持固定顺序。
        return near is not { } point ? slots : slots.OrderBy(slot =>
            Math.Pow(point.X - (slot.X + iconSize / 2.0), 2) + Math.Pow(point.Y - (slot.Y + iconSize / 2.0), 2));
    }

    public static bool Overlaps(int x1, int y1, int x2, int y2, int width, int height) =>
        Math.Abs(x1 - x2) < width && Math.Abs(y1 - y2) < height;

    public static DesktopLoosePosition Capture(string target, DesktopMonitorGeometry monitor, int column, int row, int x, int y) =>
        new(target, monitor.Name, column, row, x, y, new DesktopAnchor(monitor.Name,
            (x - monitor.WorkArea.Left) / monitor.Scale, (y - monitor.WorkArea.Top) / monitor.Scale));

    public static DesktopLoosePosition Project(DesktopLoosePosition saved, IReadOnlyList<DesktopMonitorGeometry> monitors,
        DesktopMonitorGeometry fallback, int iconWidth, int cellHeight)
    {
        var anchor = saved.Anchor;
        var monitor = monitors.FirstOrDefault(item => item.Name.Equals(anchor?.Monitor ?? saved.Monitor, StringComparison.OrdinalIgnoreCase));
        if (monitor == null && anchor == null)
            return Capture(saved.Target, fallback, 0, 0, fallback.WorkArea.Left, fallback.WorkArea.Top);
        monitor ??= fallback;
        var area = monitor.WorkArea;
        // 旧版绝对坐标在原屏上首次使用时迁移；拔屏后的临时落点仍保留原屏锚点。
        anchor ??= new DesktopAnchor(saved.Monitor, (saved.X - area.Left) / monitor.Scale, (saved.Y - area.Top) / monitor.Scale);
        var x = (int)Math.Clamp(Math.Round(area.Left + anchor.OffsetX * monitor.Scale), area.Left, Math.Max(area.Left, area.Right - iconWidth));
        var y = (int)Math.Clamp(Math.Round(area.Top + anchor.OffsetY * monitor.Scale), area.Top, Math.Max(area.Top, area.Bottom - cellHeight));
        return saved with { Monitor = monitor.Name, X = x, Y = y, Anchor = anchor };
    }

    /// <summary>
    /// 将已有散放图标投影到当前屏幕网格；若因休眠唤醒时的 DPI 瞬态切换、分辨率变化或临时冲突需要暂放空格，
    /// 仍保留原锚点，确保屏幕恢复正常后能回到原位而不会被错误锚点永久覆盖。
    /// </summary>
    public static DesktopLoosePosition ResolveKnown(DesktopLoosePosition prior, IReadOnlyList<DesktopMonitorGeometry> monitors,
        DesktopMonitorGeometry monitor, int originX, int originY, int cellWidth, int cellHeight, int iconSize,
        IEnumerable<DesktopLoosePosition> occupied)
    {
        var candidate = Project(prior, monitors, monitor, iconSize, cellHeight);
        var area = monitor.WorkArea;
        var onGrid = candidate.X >= originX && candidate.Y >= originY &&
            (candidate.X - originX) % cellWidth == 0 &&
            (candidate.Y - originY) % cellHeight == 0;
        var inArea = candidate.X >= area.Left && candidate.X < area.Right &&
            candidate.Y >= area.Top && candidate.Y < area.Bottom;
        var collides = occupied.Any(item => item.Monitor.Equals(candidate.Monitor, StringComparison.OrdinalIgnoreCase) &&
            Overlaps(item.X, item.Y, candidate.X, candidate.Y, cellWidth, cellHeight));
        if (inArea && onGrid && !collides)
        {
            return candidate with
            {
                GridCol = (candidate.X - originX) / cellWidth,
                GridRow = (candidate.Y - originY) / cellHeight
            };
        }
        var slot = FreeSlots(monitor, originX, originY, cellWidth, cellHeight, iconSize, occupied,
                (candidate.X + iconSize / 2.0, candidate.Y + iconSize / 2.0))
            .Cast<DesktopGridSlot?>().FirstOrDefault();
        if (slot is not { } picked) return candidate;
        var placed = Capture(prior.Target, monitor, picked.Column, picked.Row, picked.X, picked.Y);
        // 仅在自动重排时保留既有锚点；用户主动拖动或排序会直接调用 Capture 更新锚点。
        return prior.Anchor is { } anchor ? placed with { Anchor = anchor } : placed;
    }
}
