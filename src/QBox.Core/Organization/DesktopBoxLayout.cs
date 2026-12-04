namespace QBox.Core.Organization;

public static class DesktopBoxLayout
{
    private static readonly string[] LegacyNames = ["软件", "文件夹", "文档", "图片与压缩"];

    public static DesktopSavedSnapshot MergeLegacy(DesktopSavedSnapshot layout)
    {
        var legacy = layout.Fences.Where(fence =>
            (fence.Kind == DesktopFenceKind.RecentFiles && fence.Name != "文件") ||
            (fence.Kind == DesktopFenceKind.Custom && LegacyNames.Contains(fence.Name))).ToArray();
        if (legacy.Length == 0) return layout;

        // 复用旧右侧格子的位置，并将旧软件格里的快捷方式交回散放桌面。
        var anchor = layout.Fences.FirstOrDefault(fence => fence.Kind == DesktopFenceKind.RecentFiles && fence.Name == "文件")
            ?? legacy.FirstOrDefault(fence => fence.Kind == DesktopFenceKind.RecentFiles)
            ?? legacy.OrderByDescending(fence => fence.Left).ThenBy(fence => fence.Top).First();
        var fileBox = anchor with { Kind = DesktopFenceKind.RecentFiles, Name = "文件", CategoryFilter = DesktopRecentCategoryFilter.All,
            ShowCategoryTabs = true, ViewMode = DesktopFenceViewMode.CompactList, SortMode = DesktopFenceSortMode.TimeGrouped };
        var oldIds = legacy.Select(fence => fence.Id).ToHashSet();
        var collected = layout.Assignments.Where(item => oldIds.Contains(item.BoxId) && IsFileTarget(item.Target))
            .Select(item => item with { BoxId = fileBox.Id });
        return layout with
        {
            Fences = [.. layout.Fences.Where(fence => !oldIds.Contains(fence.Id) && fence.Id != fileBox.Id), fileBox],
            Assignments = [.. layout.Assignments.Where(item => !oldIds.Contains(item.BoxId)), .. collected]
        };
    }

    private static bool IsFileTarget(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        var extension = Path.GetExtension(path);
        return Directory.Exists(path) || (!extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".url", StringComparison.OrdinalIgnoreCase));
    }

    public static FenceBounds? FindSlot(int workWidth, int workHeight, IReadOnlyList<FenceBounds> occupied, bool fileBox)
    {
        const int margin = 12;
        const int gap = 10;
        var width = Math.Min(320, Math.Max(190, (workWidth - margin * 2 - gap * 2) / 3));
        var columns = Math.Max(0, (workWidth - margin * 2 + gap) / (width + gap));
        var rows = workHeight >= margin * 2 + gap + 114 * 2 ? 2 : 1;
        var height = (workHeight - margin * 2 - gap * (rows - 1)) / rows;
        if (columns == 0 || height < 114) return null;

        // 从文件列左边逐列填空，最后尝试文件列剩余空位。矩形保留与邻格的间距。
        foreach (var column in fileBox ? Enumerable.Range(0, columns) : Enumerable.Range(1, columns - 1).Append(0))
        for (var row = 0; row < rows; row++)
        {
            var right = workWidth - margin - column * (width + gap);
            var top = margin + row * (height + gap);
            var slot = new FenceBounds(right - width, top, right, top + height);
            if (!occupied.Any(box => slot.Left < box.Right + gap && slot.Right + gap > box.Left &&
                slot.Top < box.Bottom + gap && slot.Bottom + gap > box.Top)) return slot;
        }
        return null;
    }
}
