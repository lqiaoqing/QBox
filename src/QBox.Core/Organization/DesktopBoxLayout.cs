namespace QBox.Core.Organization;

public static class DesktopBoxLayout
{
    private const int Margin = 12;
    private const int Gap = 10;
    public const int DefaultProjectWidth = 260;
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

    public static FenceBounds? FindSlot(int workWidth, int workHeight, IReadOnlyList<FenceBounds> occupied, bool fileBox, int? recentLeft = null)
    {
        var recentWidth = RecentWidth(workWidth);
        var width = fileBox ? recentWidth : Math.Clamp(workWidth - Margin * 2, 190, DefaultProjectWidth);
        var rightmost = workWidth - Margin;
        var rows = workHeight >= Margin * 2 + Gap + 114 * 2 ? 2 : 1;
        var height = (workHeight - Margin * 2 - Gap * (rows - 1)) / rows;
        if (height < 114) return null;
        if (!fileBox) return FindWidgetSlot(workWidth, workHeight, occupied, width, height, recentLeft);

        var columns = ColumnsFrom(rightmost);
        foreach (var right in columns)
        for (var row = 0; row < rows; row++)
        {
            var top = Margin + row * (height + Gap);
            var slot = new FenceBounds(right - width, top, right, top + height);
            if (IsFree(slot, occupied)) return slot;
        }
        return null;

        IEnumerable<int> ColumnsFrom(int right)
        {
            for (; right - width >= Margin; right -= width + Gap) yield return right;
        }
    }

    public static FenceBounds? FindWidgetSlot(int workWidth, int workHeight, IReadOnlyList<FenceBounds> occupied,
        int width, int height, int? recentLeft)
    {
        var right = workWidth - Margin;
        var firstColumnRight = (recentLeft ?? right - RecentWidth(workWidth)) - Gap;
        // 混排采用统一行列。先填最近列左侧，再回到工作区右侧检查剩余空位。
        return FindToLeft(firstColumnRight) ?? FindToLeft(right);

        FenceBounds? FindToLeft(int columnRight)
        {
            var columns = Math.Max(width, DefaultProjectWidth) + Gap;
            for (var edge = columnRight; edge - width >= Margin; edge -= columns)
            {
                var left = edge - width;
                // 紧接同一列已有项目的底边，混排时也保持固定间距。
                var tops = occupied.Where(box => left < box.Right + Gap && edge + Gap > box.Left)
                    .Select(box => box.Bottom + Gap).Append(Margin).Distinct().Order();
                foreach (var top in tops)
                {
                    if (top < Margin || top + height > workHeight - Margin) continue;
                    var slot = new FenceBounds(left, top, edge, top + height);
                    if (IsFree(slot, occupied)) return slot;
                }
            }
            return null;
        }
    }

    private static int RecentWidth(int workWidth) => Math.Clamp((workWidth - Margin * 2 - Gap * 2) / 3, 190, 320);

    private static bool IsFree(FenceBounds slot, IReadOnlyList<FenceBounds> occupied) =>
        !occupied.Any(box => slot.Left < box.Right + Gap && slot.Right + Gap > box.Left &&
            slot.Top < box.Bottom + Gap && slot.Bottom + Gap > box.Top);
}
