namespace QBox.Core.Organization;

public sealed record DesktopAnchor(string Monitor, double OffsetX, double OffsetY, int? GridCol = null, int? GridRow = null);
public sealed record DesktopMonitorGeometry(string Name, FenceBounds WorkArea, double Scale);
public readonly record struct DesktopGridSlot(int Column, int Row, int X, int Y);
public readonly record struct DesktopSavedGrid(double OriginX, double OriginY, double CellWidth, double CellHeight)
{
    public (int Column, int Row) CellOf(DesktopAnchor anchor) =>
        ((int)Math.Round((anchor.OffsetX - OriginX) / CellWidth), (int)Math.Round((anchor.OffsetY - OriginY) / CellHeight));
}

public static class DesktopPlacement
{
    public static DesktopSavedGrid? InferSavedGrid(IEnumerable<DesktopAnchor> anchors)
    {
        var points = anchors.ToArray();
        var x = InferAxis(points.Select(point => point.OffsetX));
        var y = InferAxis(points.Select(point => point.OffsetY));
        return x is { } columns && y is { } rows ? new(columns.Origin, rows.Origin, columns.Step, rows.Step) : null;
    }

    private static (double Origin, double Step)? InferAxis(IEnumerable<double> offsets)
    {
        var ordered = offsets.Distinct().Order().ToArray();
        // 旧布局没有保存网格步长。仅在多行、多列均有规则间距时恢复格号，保留中间故意留空的整格。
        if (ordered.Length < 3) return null;
        var step = ordered.Zip(ordered.Skip(1), (left, right) => right - left).Min();
        if (step < 1 || !double.IsFinite(step) || (ordered[^1] - ordered[0]) / step > int.MaxValue || ordered.Any(offset =>
                Math.Abs(offset - ordered[0] - Math.Round((offset - ordered[0]) / step) * step) > 1)) return null;
        return (ordered[0], step);
    }

    public static (double X, double Y) ToLocal(DesktopMonitorGeometry monitor, int x, int y) =>
        ((x - monitor.WorkArea.Left) / monitor.Scale, (y - monitor.WorkArea.Top) / monitor.Scale);

    public static IEnumerable<DesktopGridSlot> FreeSlots(DesktopMonitorGeometry monitor, int originX, int originY,
        int cellWidth, int cellHeight, int iconSize, IEnumerable<DesktopLoosePosition> occupied, (double X, double Y)? near)
    {
        var area = monitor.WorkArea;
        originX = Math.Clamp(originX, area.Left, Math.Max(area.Left, area.Right - iconSize));
        originY = Math.Clamp(originY, area.Top, Math.Max(area.Top, area.Bottom - cellHeight));
        var used = occupied.Where(item => item.Monitor.Equals(monitor.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
        var columns = Math.Max(0, (area.Right - originX - iconSize + cellWidth) / cellWidth);
        var rows = Math.Max(0, (area.Bottom - originY) / cellHeight);
        var slots = from column in Enumerable.Range(0, columns)
                    from row in Enumerable.Range(0, rows)
                    let x = originX + column * cellWidth
                    let y = originY + row * cellHeight
                    where !used.Any(item => Overlaps(item.X, item.Y, x, y, cellWidth, cellHeight))
                    select new DesktopGridSlot(column, row, x, y);
        // 先按桌面逐列生成，离鼠标同样近的空格仍保持固定顺序。
        return near is not { } point ? slots : slots.OrderBy(slot =>
            Math.Pow(point.X - (slot.X + iconSize / 2.0), 2) + Math.Pow(point.Y - (slot.Y + iconSize / 2.0), 2));
    }

    public static bool Overlaps(int x1, int y1, int x2, int y2, int width, int height) =>
        Math.Abs(x1 - x2) < width && Math.Abs(y1 - y2) < height;

    public static DesktopLoosePosition Capture(string target, DesktopMonitorGeometry monitor, int column, int row, int x, int y) =>
        new(target, monitor.Name, column, row, x, y, new DesktopAnchor(monitor.Name,
            (x - monitor.WorkArea.Left) / monitor.Scale, (y - monitor.WorkArea.Top) / monitor.Scale, column, row));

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
}
