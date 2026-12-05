namespace QBox.Core.Organization;

public static class DesktopBoxLayout
{
    private const int Margin = 12;
    private const int Gap = 10;
    public const string RecentName = "最近";

    public static DesktopFence[] RenameDefaultRecent(DesktopFence[] fences) =>
        fences.Select(fence => fence.Kind == DesktopFenceKind.RecentFiles && fence.Name == "文件"
            ? fence with { Name = RecentName } : fence).ToArray();

    public static DesktopSavedSnapshot RenameDefaultRecent(DesktopSavedSnapshot snapshot) =>
        snapshot with { Fences = RenameDefaultRecent(snapshot.Fences) };

    private static readonly string[] LegacyNames = ["软件", "文件夹", "文档", "图片与压缩"];

    public static DesktopSavedSnapshot MergeLegacy(DesktopSavedSnapshot layout)
    {
        var legacy = layout.Fences.Where(fence =>
            (fence.Kind == DesktopFenceKind.RecentFiles && fence.Name != "文件") ||
            (fence.Kind == DesktopFenceKind.Custom && LegacyNames.Contains(fence.Name))).ToArray();
        if (legacy.Length == 0) return RenameDefaultRecent(layout);

        // 复用旧右侧格子的位置，并将旧软件格里的快捷方式交回散放桌面。
        var anchor = layout.Fences.FirstOrDefault(fence => fence.Kind == DesktopFenceKind.RecentFiles && fence.Name == "文件")
            ?? legacy.FirstOrDefault(fence => fence.Kind == DesktopFenceKind.RecentFiles)
            ?? legacy.OrderByDescending(fence => fence.Left).ThenBy(fence => fence.Top).First();
        var fileBox = anchor with { Kind = DesktopFenceKind.RecentFiles, Name = RecentName, CategoryFilter = DesktopRecentCategoryFilter.All,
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
        var width = Math.Min(320, Math.Max(190, (workWidth - Margin * 2 - Gap * 2) / 3));
        var columns = Math.Max(0, (workWidth - Margin * 2 + Gap) / (width + Gap));
        var rows = workHeight >= Margin * 2 + Gap + 114 * 2 ? 2 : 1;
        var height = (workHeight - Margin * 2 - Gap * (rows - 1)) / rows;
        if (columns == 0 || height < 114) return null;

        // 从文件列左边逐列填空，最后尝试文件列剩余空位。矩形保留与邻格的间距。
        foreach (var column in fileBox ? Enumerable.Range(0, columns) : Enumerable.Range(1, columns - 1).Append(0))
        for (var row = 0; row < rows; row++)
        {
            var right = workWidth - Margin - column * (width + Gap);
            var top = Margin + row * (height + Gap);
            var slot = new FenceBounds(right - width, top, right, top + height);
            if (IsFree(slot, occupied)) return slot;
        }
        return null;
    }

    public static FenceBounds? FindWidgetSlot(int workWidth, int workHeight, IReadOnlyList<FenceBounds> occupied,
        int width, int height, int? recentLeft)
    {
        const int cellWidth = 260;
        const int cellHeight = 235;
        var right = workWidth - Margin;
        var firstColumnRight = (recentLeft ?? right - Math.Min(320, Math.Max(190, (workWidth - Margin * 2 - Gap * 2) / 3))) - Gap;
        // 混排采用统一行列。先填最近列左侧，再回到工作区右侧检查剩余空位。
        return FindToLeft(firstColumnRight) ?? FindToLeft(right);

        FenceBounds? FindToLeft(int columnRight)
        {
            for (var left = columnRight - cellWidth; left >= Margin; left -= cellWidth + Gap)
            for (var top = Margin; top + height <= workHeight - Margin; top += cellHeight + Gap)
            {
                var slot = new FenceBounds(left, top, left + width, top + height);
                if (IsFree(slot, occupied)) return slot;
            }
            return null;
        }
    }

    private static bool IsFree(FenceBounds slot, IReadOnlyList<FenceBounds> occupied) =>
        !occupied.Any(box => slot.Left < box.Right + Gap && slot.Right + Gap > box.Left &&
            slot.Top < box.Bottom + Gap && slot.Bottom + Gap > box.Top);
}
