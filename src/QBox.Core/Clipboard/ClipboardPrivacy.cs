namespace QBox.Core.Clipboard;

/// <summary>
/// 判断系统剪贴板快照是否带有密码管理器或系统历史排除标记。
/// </summary>
public static class ClipboardPrivacy
{
    public const string ExcludeFromMonitorFormat = "ExcludeClipboardContentFromMonitorProcessing";
    public const string ViewerIgnoreFormat = "Clipboard Viewer Ignore";
    public const string CanIncludeInHistoryFormat = "CanIncludeInClipboardHistory";

    public static bool ShouldIgnore(IEnumerable<string> formatNames, bool canIncludeInHistory = true)
    {
        ArgumentNullException.ThrowIfNull(formatNames);
        if (!canIncludeInHistory) return true;
        foreach (var name in formatNames)
        {
            if (string.Equals(name, ExcludeFromMonitorFormat, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, ViewerIgnoreFormat, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
