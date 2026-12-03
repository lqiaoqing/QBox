namespace QBox.Core.Organization;

public sealed record DesktopAnchor(string Monitor, double OffsetX, double OffsetY);
public sealed record DesktopMonitorGeometry(string Name, FenceBounds WorkArea, double Scale);

public static class DesktopPlacement
{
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
}
