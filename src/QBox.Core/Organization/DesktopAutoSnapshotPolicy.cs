namespace QBox.Core.Organization;

/// <summary>
/// 恢复桌面布局快照前的屏幕与影响范围预检结果。
/// </summary>
public sealed record DesktopRestorePreview(
    string SnapshotName,
    int FenceCount,
    int LooseIconCount,
    int MatchedScreens,
    int MissingScreens,
    string Summary);

/// <summary>
/// 管理桌面布局自动快照：区分手工快照与自动快照、合并短时间重复事件、校验完整性并生成恢复预检。
/// </summary>
public static class DesktopAutoSnapshotPolicy
{
    public const string AutoPrefix = "[自动] ";

    public static bool IsAutoSnapshot(DesktopSavedSnapshot snapshot) =>
        snapshot.Name != null && snapshot.Name.StartsWith(AutoPrefix, StringComparison.Ordinal);

    public static bool ValidateSnapshot(DesktopSavedSnapshot? snapshot) =>
        snapshot != null &&
        !string.IsNullOrWhiteSpace(snapshot.Name) &&
        snapshot.Fences != null;

    public static DesktopRestorePreview BuildRestorePreview(
        DesktopSavedSnapshot snapshot,
        IReadOnlyCollection<string> activeMonitors)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var active = new HashSet<string>(activeMonitors ?? [], StringComparer.OrdinalIgnoreCase);
        var referenced = snapshot.Fences
            .Select(f => f.Monitor)
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var matched = referenced.Count(m => active.Contains(m!));
        var missing = referenced.Length - matched;
        var looseCount = snapshot.LooseLayout?.Length ?? 0;
        var summary = missing > 0
            ? $"包含 {snapshot.Fences.Length} 个格子、{looseCount} 个散放图标（{missing} 个原显示器当前未连接）"
            : $"包含 {snapshot.Fences.Length} 个格子、{looseCount} 个散放图标（全部显示器已匹配）";
        return new DesktopRestorePreview(snapshot.Name, snapshot.Fences.Length, looseCount, matched, missing, summary);
    }

    public static DesktopOrganizerState TryCaptureAutoSnapshot(
        DesktopOrganizerState state,
        string reason,
        DateTimeOffset nowUtc,
        TimeSpan coalesceWindow,
        int maxAutoSnapshots = 10)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!state.HasLayout) return state;

        var existing = state.SavedLayouts ?? [];
        var latestAuto = existing.LastOrDefault(IsAutoSnapshot);
        if (latestAuto != null && TryParseTimestamp(latestAuto.Name, out var latestTime) &&
            nowUtc - latestTime < coalesceWindow)
        {
            // 短时间内的重复事件合并为一次快照，避免频繁拓扑抖动挤占历史上限。
            return state;
        }

        var name = $"{AutoPrefix}{reason} {nowUtc:yyyy-MM-dd HH:mm:ss}Z";
        var seq = 2;
        while (existing.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            // 同秒内多次切换时在时间戳前追加序号，既保证名称唯一，又保留尾部 UTC 时间戳可解析。
            name = $"{AutoPrefix}{reason} ({seq++}) {nowUtc:yyyy-MM-dd HH:mm:ss}Z";
        }
        var captured = state.CaptureLayout(name);
        var manual = existing.Where(s => !IsAutoSnapshot(s)).ToList();
        var autos = existing.Where(IsAutoSnapshot).ToList();
        autos.Add(captured);

        var cap = Math.Max(1, maxAutoSnapshots);
        if (autos.Count > cap)
            autos.RemoveRange(0, autos.Count - cap);

        // 仅裁剪最旧的自动快照，永远保留全部手工快照。
        return state with { SavedLayouts = [.. manual, .. autos] };
    }

    private static bool TryParseTimestamp(string name, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (string.IsNullOrEmpty(name) || name.Length < 20) return false;
        var tail = name[^20..];
        return DateTimeOffset.TryParseExact(
            tail,
            "yyyy-MM-dd HH:mm:ss'Z'",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out timestamp);
    }
}
