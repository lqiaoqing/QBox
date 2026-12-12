namespace QBox.Core.Search;

/// <summary>
/// 统一计算底部状态栏展示文本，确保一次性通知可被清除且持续性警告不遮挡有效搜索耗时。
/// </summary>
public static class StatusBarText
{
    // 工作进程只知道本次见过的卷，启动前已离线的卷还要与界面载入的快照比对。
    public static string? IndexWarning(string? enumerationError, IEnumerable<(string Root, string? Error)> drives,
        IEnumerable<string> snapshots)
    {
        if (!string.IsNullOrWhiteSpace(enumerationError)) return enumerationError;
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var issues = new List<string>();
        foreach (var (root, error) in drives)
        {
            present.Add(root.TrimEnd('\\'));
            if (!string.IsNullOrEmpty(error)) issues.Add(root + " " + error);
        }
        foreach (var root in snapshots)
            if (!present.Contains(root.TrimEnd('\\'))) issues.Add(root + " 仅快照，未同步");
        return issues.Count == 0 ? null : string.Join("；", issues);
    }

    public static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrEmpty(value)) return value;
        }
        return null;
    }

    public static string Format(
        string? updateText,
        bool loading,
        string? notice,
        bool showSearching,
        bool hasCurrentQueryResult,
        string searchSummaryText,
        string? persistentWarning,
        string snapshotText)
    {
        if (updateText != null) return updateText;
        if (loading) return "正在载入索引…";
        if (notice != null) return notice;
        if (showSearching) return "正在搜索…";
        if (hasCurrentQueryResult) return searchSummaryText;
        return persistentWarning ?? snapshotText;
    }
}
