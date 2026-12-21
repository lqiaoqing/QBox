using System.Security.Cryptography;
using System.Text;

namespace QBox.Core.Organization;

public enum DesktopMonitorMatchReason
{
    DeviceIdMatched,
    DeviceIdMissingFallbackPrimary,
    DeviceIdAmbiguousFallbackPrimary,
    LegacyNameMatched,
    LegacyNameMissingFallbackPrimary,
    LegacyNameMissingNativeFallback,
    NoMonitorAvailable
}

public readonly record struct DesktopMonitorMatch(
    DesktopMonitorGeometry? Monitor,
    DesktopMonitorMatchReason Reason,
    bool IsTemporaryFallback)
{
    public bool IsBoundMatch => Reason == DesktopMonitorMatchReason.DeviceIdMatched;
}

public sealed record DesktopAnchor(string Monitor, double OffsetX, double OffsetY, string? MonitorDeviceId = null);
public sealed record DesktopMonitorGeometry(string Name, FenceBounds WorkArea, double Scale,
    string? DeviceId = null, FenceBounds? Bounds = null, bool IsPrimary = false);
public readonly record struct DesktopGridSlot(int Column, int Row, int X, int Y);

public static class DesktopPlacement
{
    /// <summary>
    /// 统一屏幕匹配规则：已绑定设备身份时仅唯一命中才返回该屏，缺失或歧义临时回退主屏且不按旧名称猜测；
    /// 未绑定对象沿用旧的名称匹配逻辑。
    /// </summary>
    public static DesktopMonitorMatch MatchMonitor(
        IReadOnlyList<DesktopMonitorGeometry> monitors,
        string? monitorName,
        string? deviceId,
        DesktopMonitorGeometry? nativeFallback = null)
    {
        if (monitors.Count == 0)
            return new(null, DesktopMonitorMatchReason.NoMonitorAvailable, IsTemporaryFallback: true);

        var primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            var hits = monitors.Where(m => !string.IsNullOrWhiteSpace(m.DeviceId) &&
                m.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            return hits.Length switch
            {
                1 => new(hits[0], DesktopMonitorMatchReason.DeviceIdMatched, IsTemporaryFallback: false),
                > 1 => new(primary, DesktopMonitorMatchReason.DeviceIdAmbiguousFallbackPrimary, IsTemporaryFallback: true),
                _ => new(primary, DesktopMonitorMatchReason.DeviceIdMissingFallbackPrimary, IsTemporaryFallback: true)
            };
        }

        if (!string.IsNullOrWhiteSpace(monitorName))
        {
            var named = monitors.FirstOrDefault(m => m.Name.Equals(monitorName, StringComparison.OrdinalIgnoreCase));
            if (named != null)
                return new(named, DesktopMonitorMatchReason.LegacyNameMatched, IsTemporaryFallback: false);
        }

        if (nativeFallback != null)
            return new(nativeFallback, DesktopMonitorMatchReason.LegacyNameMissingNativeFallback, IsTemporaryFallback: true);

        return new(primary, DesktopMonitorMatchReason.LegacyNameMissingFallbackPrimary, IsTemporaryFallback: true);
    }

    /// <summary>生成用于日志摘要的简短设备代号，避免记录完整序列号。</summary>
    public static string ShortDeviceCode(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return "none";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(deviceId.ToUpperInvariant()));
        return Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant();
    }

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

    public static DesktopLoosePosition Capture(string target, DesktopMonitorGeometry monitor, int column, int row, int x, int y,
        bool bindDeviceId = true) =>
        new(target, monitor.Name, column, row, x, y, new DesktopAnchor(monitor.Name,
            (x - monitor.WorkArea.Left) / monitor.Scale, (y - monitor.WorkArea.Top) / monitor.Scale,
            bindDeviceId ? monitor.DeviceId : null));

    public static DesktopLoosePosition Project(DesktopLoosePosition saved, IReadOnlyList<DesktopMonitorGeometry> monitors,
        DesktopMonitorGeometry fallback, int iconWidth, int cellHeight)
    {
        var anchor = saved.Anchor;
        var match = MatchMonitor(monitors, anchor?.Monitor ?? saved.Monitor, anchor?.MonitorDeviceId, fallback);
        var monitor = match.Monitor ?? fallback;
        if (match.IsTemporaryFallback && anchor == null)
            return Capture(saved.Target, monitor, 0, 0, monitor.WorkArea.Left, monitor.WorkArea.Top, bindDeviceId: false);
        var area = monitor.WorkArea;
        // 旧版绝对坐标在原屏上首次使用时仅计算逻辑偏移，不自动补绑物理设备身份。
        anchor ??= new DesktopAnchor(saved.Monitor, (saved.X - area.Left) / monitor.Scale, (saved.Y - area.Top) / monitor.Scale);
        var x = (int)Math.Clamp(Math.Round(area.Left + anchor.OffsetX * monitor.Scale), area.Left, Math.Max(area.Left, area.Right - iconWidth));
        var y = (int)Math.Clamp(Math.Round(area.Top + anchor.OffsetY * monitor.Scale), area.Top, Math.Max(area.Top, area.Bottom - cellHeight));
        return saved with { Monitor = monitor.Name, X = x, Y = y, Anchor = anchor };
    }

    /// <summary>
    /// 将已有散放图标投影到调用方已选定的目标屏幕网格；不在内部按旧名称重新选屏。
    /// 若因休眠唤醒时的 DPI 瞬态切换、分辨率变化、临时回退或冲突需要暂放空格，
    /// 仍保留原锚点（含设备身份），确保屏幕恢复正常后能回到原位而不会被错误锚点永久覆盖。
    /// </summary>
    public static DesktopLoosePosition ResolveKnown(DesktopLoosePosition prior, IReadOnlyList<DesktopMonitorGeometry> monitors,
        DesktopMonitorGeometry monitor, int originX, int originY, int cellWidth, int cellHeight, int iconSize,
        IEnumerable<DesktopLoosePosition> occupied)
    {
        var anchor = prior.Anchor;
        var area = monitor.WorkArea;
        // 旧版无锚点记录直接按目标屏缩放投影，不自动补绑物理设备身份。
        var effectiveAnchor = anchor ?? new DesktopAnchor(prior.Monitor,
            (prior.X - area.Left) / monitor.Scale, (prior.Y - area.Top) / monitor.Scale);
        var projectedX = (int)Math.Clamp(Math.Round(area.Left + effectiveAnchor.OffsetX * monitor.Scale),
            area.Left, Math.Max(area.Left, area.Right - iconSize));
        var projectedY = (int)Math.Clamp(Math.Round(area.Top + effectiveAnchor.OffsetY * monitor.Scale),
            area.Top, Math.Max(area.Top, area.Bottom - cellHeight));
        var candidate = prior with { Monitor = monitor.Name, X = projectedX, Y = projectedY, Anchor = effectiveAnchor };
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
        var placed = Capture(prior.Target, monitor, picked.Column, picked.Row, picked.X, picked.Y, bindDeviceId: false);
        // 仅在自动重排时保留既有锚点；用户主动拖动或排序会直接调用 Capture 更新锚点。
        return anchor is not null ? placed with { Anchor = anchor } : placed;
    }
}
