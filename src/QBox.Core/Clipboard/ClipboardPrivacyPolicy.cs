namespace QBox.Core.Clipboard;

/// <summary>
/// 剪贴板历史采集隐私策略：支持应用排除、限时暂停与敏感文本启发式识别。
/// 排除与暂停仅控制历史入库，不影响用户正常的系统剪贴板复制粘贴。
/// </summary>
public sealed class ClipboardPrivacyPolicy
{
    private readonly Lock _gate = new();
    private HashSet<string> _excludedApps = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? _pauseUntilUtc;

    public void SetExcludedApps(IEnumerable<string>? apps)
    {
        var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (apps != null)
        {
            foreach (var raw in apps)
            {
                var normalized = NormalizeAppName(raw);
                if (normalized.Length > 0) next.Add(normalized);
            }
        }
        lock (_gate) _excludedApps = next;
    }

    public string[] GetExcludedApps()
    {
        lock (_gate) return _excludedApps.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public void Pause(TimeSpan duration, DateTimeOffset nowUtc)
    {
        if (duration <= TimeSpan.Zero)
        {
            Resume();
            return;
        }
        lock (_gate) _pauseUntilUtc = nowUtc + duration;
    }

    public void Resume()
    {
        lock (_gate) _pauseUntilUtc = null;
    }

    public TimeSpan RemainingPause(DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            if (_pauseUntilUtc is not { } until) return TimeSpan.Zero;
            var left = until - nowUtc;
            if (left <= TimeSpan.Zero)
            {
                _pauseUntilUtc = null;
                return TimeSpan.Zero;
            }
            return left;
        }
    }

    public bool IsPaused(DateTimeOffset nowUtc) => RemainingPause(nowUtc) > TimeSpan.Zero;

    public bool ShouldSkipHistory(string? sourceApp, DateTimeOffset nowUtc)
    {
        if (IsPaused(nowUtc)) return true;
        if (string.IsNullOrWhiteSpace(sourceApp)) return false;
        var normalized = NormalizeAppName(sourceApp);
        lock (_gate) return _excludedApps.Contains(normalized);
    }

    public static bool IsLikelySensitive(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        return trimmed.Contains("BEGIN PRIVATE KEY", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("BEGIN RSA PRIVATE KEY", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) && trimmed.Length >= 24;
    }

    private static string NormalizeAppName(string raw)
    {
        var name = raw.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        return name.Trim();
    }
}
