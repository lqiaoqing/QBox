using QBox.Core.Matching;

namespace QBox.Core.Search;

/// <summary>
/// 已注册的 QBox 工具命令定义；仅允许执行白名单内动作，拒绝任意命令注入。
/// </summary>
public sealed record ToolCommandDefinition(string Id, string Title, string Subtitle, string Aliases);

public static class ToolCommandCatalog
{
    public static IReadOnlyList<ToolCommandDefinition> All { get; } =
    [
        new("capture", "截图", "框选截图与离线识字", "screen capture screenshot ocr 截屏 截图 识字"),
        new("pin-clipboard", "剪贴板贴图", "将剪贴板图片或文字贴到屏幕", "pin image 贴图 置顶图片"),
        new("clipboard", "剪贴板历史", "打开剪贴板快捷面板", "clipboard history 剪贴板 历史 粘贴"),
        new("translate", "划词翻译", "打开翻译窗口", "translate 翻译 词典 中英"),
        new("notes", "速记", "打开速记快捷窗口", "notes 速记 笔记 卡片"),
        new("desktop-organize", "桌面整理", "切换桌面整理与恢复桌面", "desktop organize 桌面整理 格子 恢复桌面"),
        new("settings", "设置", "打开 QBox 设置页", "settings preferences 设置 偏好 热键 备份")
    ];

    public static bool IsRegistered(string? commandId) =>
        !string.IsNullOrEmpty(commandId) && All.Any(c => string.Equals(c.Id, commandId, StringComparison.Ordinal));

    public static IReadOnlyList<ToolCommandDefinition> Search(string? query, IReadOnlyCollection<string>? pinnedIds = null)
    {
        var pinned = pinnedIds is { Count: > 0 }
            ? new HashSet<string>(pinnedIds, StringComparer.Ordinal)
            : null;
        var q = query?.Trim() ?? "";
        IEnumerable<ToolCommandDefinition> matches = All;
        if (q.Length > 0)
        {
            var prepared = new FuzzyMatcher().Prepare(q);
            matches = All.Where(cmd =>
                cmd.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                cmd.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                cmd.Aliases.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                new PreparedApplicationName(cmd.Title).Match(prepared, default, extended: true).Score > 0 ||
                prepared.Score(cmd.Aliases) > 0);
        }
        return matches
            .OrderByDescending(cmd => pinned != null && pinned.Contains(cmd.Id))
            .ToArray();
    }
}
