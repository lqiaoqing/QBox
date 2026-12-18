namespace QBox.Core.Organization;

public enum DesktopMenuSlot { Replaced, Paste, Undo, Redo, New, Terminal, Display, Personalize, Extension }

public readonly record struct DesktopShellMenuItem(string Label, string? Verb = null, bool Separator = false);

public sealed record DesktopBackgroundMenu(IReadOnlyDictionary<DesktopMenuSlot, int> Primary, int?[] More)
{
    public static DesktopBackgroundMenu Plan(IReadOnlyList<DesktopShellMenuItem> items)
    {
        var primary = new Dictionary<DesktopMenuSlot, int>();
        var more = new List<int?>();
        var separator = false;
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (item.Separator) { separator = more.Count != 0; continue; }
            var slot = Classify(item);
            if (slot == DesktopMenuSlot.Replaced) continue;
            if (slot != DesktopMenuSlot.Extension && primary.TryAdd(slot, index)) continue;
            // 原始分组仍有扩展时才带入分隔线，避免搬移后出现空分组。
            if (separator) more.Add(null);
            more.Add(index);
            separator = false;
        }
        return new(primary, [.. more]);
    }

    public static DesktopMenuSlot Classify(DesktopShellMenuItem item)
    {
        var label = item.Label.Replace("&", "", StringComparison.Ordinal).Split('(', '（', '\t')[0].Trim().ToLowerInvariant();
        var name = label switch
        {
            "view" or "查看" or "sort by" or "排序方式" or "refresh" or "刷新" or "qbox 桌面整理" => DesktopMenuSlot.Replaced,
            "paste" or "粘贴" => DesktopMenuSlot.Paste,
            "new" or "新建" => DesktopMenuSlot.New,
            "open in terminal" or "open in windows terminal" or "在终端中打开" or "在 windows 终端中打开" => DesktopMenuSlot.Terminal,
            "display settings" or "显示设置" => DesktopMenuSlot.Display,
            "personalize" or "个性化" => DesktopMenuSlot.Personalize,
            // 简体中文 Shell 使用“恢复 重命名(&R)”，仅识别带系统助记键的恢复命令，避免匹配恢复工具。
            _ when (label == "恢复" || label.StartsWith("恢复 ", StringComparison.Ordinal)) &&
                item.Label.Contains("(&R)", StringComparison.OrdinalIgnoreCase) => DesktopMenuSlot.Redo,
            _ when label == "redo" || label.StartsWith("redo ", StringComparison.Ordinal) ||
                label.StartsWith("重做", StringComparison.Ordinal) || label.StartsWith("恢复操作", StringComparison.Ordinal) => DesktopMenuSlot.Redo,
            _ when label == "undo" || label.StartsWith("undo ", StringComparison.Ordinal) ||
                label.StartsWith("撤消", StringComparison.Ordinal) || label.StartsWith("撤销", StringComparison.Ordinal) => DesktopMenuSlot.Undo,
            _ => DesktopMenuSlot.Extension
        };
        if (name != DesktopMenuSlot.Extension) return name;
        return item.Verb?.ToLowerInvariant() switch
        {
            "view" or "sortby" or "refresh" => DesktopMenuSlot.Replaced,
            "paste" => DesktopMenuSlot.Paste,
            "redo" => DesktopMenuSlot.Redo,
            "undo" => DesktopMenuSlot.Undo,
            "new" => DesktopMenuSlot.New,
            "openinterminal" or "openterminal" or "windows.terminal" => DesktopMenuSlot.Terminal,
            "displaysettings" or "display" => DesktopMenuSlot.Display,
            "personalize" => DesktopMenuSlot.Personalize,
            _ => DesktopMenuSlot.Extension
        };
    }
}
