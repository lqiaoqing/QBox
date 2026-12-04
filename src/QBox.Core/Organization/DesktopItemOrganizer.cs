namespace QBox.Core.Organization;

public enum DesktopTimeBand { ThreeDays, Week, Month, Older }

public enum DesktopAutoCategory { Recent, Software, Folders, Documents, MediaAndArchives }

public static class DesktopItemOrganizer
{
    private static readonly HashSet<string> DocumentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".rtf", ".pdf", ".doc", ".docx", ".odt", ".wps", ".xls", ".xlsx", ".csv", ".ods",
        ".et", ".ppt", ".pptx", ".odp", ".dps", ".epub"
    };
    private static readonly HashSet<string> ArchiveTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".xz", ".txz", ".cab", ".zst"
    };
    private static readonly HashSet<string> MediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".svg", ".ico", ".heic",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".mp3", ".wav", ".flac", ".aac"
    };
    private static readonly HashSet<string> SoftwareTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".lnk", ".url", ".exe", ".msi", ".bat", ".cmd"
    };
    private static readonly StringComparer Names = StringComparer.Create(System.Globalization.CultureInfo.CurrentCulture,
        System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.NumericOrdering);

    public static bool IsRecentFile(DesktopIcon icon) => !icon.IsShellItem && !icon.IsShortcut;

    /// <summary>
    /// 一键整理桌面的自动分类规则：系统虚项留在原生桌面，其余按软件/文件夹/图片压缩/近期/文档归格。
    /// </summary>
    public static DesktopAutoCategory? ClassifyForOneClickOrganize(DesktopIcon icon, DateTimeOffset now)
    {
        if (icon.IsShellItem) return null;
        if (icon.IsShortcut || (!icon.IsDirectory && SoftwareTypes.Contains(icon.Extension)))
            return DesktopAutoCategory.Software;
        if (icon.IsDirectory) return DesktopAutoCategory.Folders;
        if (ArchiveTypes.Contains(icon.Extension) || MediaTypes.Contains(icon.Extension))
            return DesktopAutoCategory.MediaAndArchives;
        return TimeBand(icon, now) == DesktopTimeBand.ThreeDays
            ? DesktopAutoCategory.Recent
            : DesktopAutoCategory.Documents;
    }

    public static bool Matches(DesktopIcon icon, DesktopRecentCategoryFilter filter) => filter switch
    {
        DesktopRecentCategoryFilter.Folders => icon.IsDirectory,
        DesktopRecentCategoryFilter.Documents => !icon.IsDirectory && DocumentTypes.Contains(icon.Extension),
        DesktopRecentCategoryFilter.Archives => !icon.IsDirectory && ArchiveTypes.Contains(icon.Extension),
        _ => true
    };

    public static DesktopTimeBand TimeBand(DesktopIcon icon, DateTimeOffset now)
    {
        var time = icon.ModifiedUtc ?? icon.CreatedUtc ?? DateTimeOffset.MinValue;
        if (time >= now.AddDays(-3)) return DesktopTimeBand.ThreeDays;
        if (time >= now.AddDays(-7)) return DesktopTimeBand.Week;
        return time >= now.AddMonths(-1) ? DesktopTimeBand.Month : DesktopTimeBand.Older;
    }

    public static DesktopOrganizerState AutoCollect(DesktopOrganizerState state, IEnumerable<DesktopIcon> incoming)
    {
        if (!state.AutoCollectNewFilesToRecent ||
            state.Fences.FirstOrDefault(fence => fence.Kind == DesktopFenceKind.RecentFiles && fence.AutoCollectNewFiles) is not { } recent)
            return state;
        var assigned = state.Assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var collected = incoming.Where(icon => IsRecentFile(icon) && !assigned.Contains(icon.Target)).Select(icon => icon.Target).ToArray();
        return collected.Length == 0 ? state : state.Assign(collected, recent.Id);
    }

    public static DesktopIcon[] Sort(IEnumerable<DesktopIcon> icons, DesktopFence fence)
    {
        var ranked = (fence.ManualOrder ?? []).Select((path, index) => (path, index))
            .DistinctBy(item => item.path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(item => item.path, item => item.index, StringComparer.OrdinalIgnoreCase);
        return (fence.SortMode switch
        {
            DesktopFenceSortMode.Manual => icons.OrderBy(item => ranked.GetValueOrDefault(item.Target, int.MaxValue)),
            DesktopFenceSortMode.NameAscending => icons.OrderBy(item => item.Name, Names),
            DesktopFenceSortMode.NameDescending => icons.OrderByDescending(item => item.Name, Names),
            DesktopFenceSortMode.SizeAscending => icons.OrderBy(item => item.Length).ThenBy(item => item.Name, Names),
            DesktopFenceSortMode.SizeDescending => icons.OrderByDescending(item => item.Length).ThenBy(item => item.Name, Names),
            DesktopFenceSortMode.Type => icons.OrderBy(item => item.IsShellItem ? 0 : item.IsDirectory ? 1 : 2)
                .ThenBy(item => item.Extension, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Name, Names),
            DesktopFenceSortMode.CreatedTime => icons.OrderByDescending(item => item.CreatedUtc).ThenBy(item => item.Name, Names),
            DesktopFenceSortMode.ModifiedTime or DesktopFenceSortMode.TimeGrouped =>
                icons.OrderByDescending(item => item.ModifiedUtc ?? item.CreatedUtc).ThenBy(item => item.Name, Names),
            _ => icons
        }).ToArray();
    }

    public static DesktopOrganizerState RenameTarget(DesktopOrganizerState state, string oldPath, string newPath)
    {
        bool Old(string path) => path.Equals(oldPath, StringComparison.OrdinalIgnoreCase);
        bool New(string path) => path.Equals(newPath, StringComparison.OrdinalIgnoreCase);

        // Windows 大小写改名也更新保存的拼写；目标曾有旧记录时优先沿用源文件的位置和归属。
        DesktopIconAssignment[] Assignments(DesktopIconAssignment[] items) => items.Any(item => Old(item.Target))
            ? items.Where(item => Old(item.Target) || !New(item.Target))
                .Select(item => Old(item.Target) ? item with { Target = newPath } : item).ToArray()
            : items;
        DesktopLoosePosition[] Loose(DesktopLoosePosition[] items) => items.Any(item => Old(item.Target))
            ? items.Where(item => Old(item.Target) || !New(item.Target))
                .Select(item => Old(item.Target) ? item with { Target = newPath } : item).ToArray()
            : items;
        DesktopFence[] Fences(DesktopFence[] items) => items.Select(fence => fence.ManualOrder?.Any(Old) == true
            ? fence with { ManualOrder = fence.ManualOrder.Where(path => Old(path) || !New(path))
                .Select(path => Old(path) ? newPath : path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() }
            : fence).ToArray();
        return state with
        {
            Assignments = Assignments(state.Assignments),
            LooseLayout = Loose(state.LooseLayout),
            Fences = Fences(state.Fences),
            SavedLayouts = state.SavedLayouts.Select(layout => layout with
            {
                Assignments = Assignments(layout.Assignments),
                LooseLayout = Loose(layout.LooseLayout),
                Fences = Fences(layout.Fences)
            }).ToArray()
        };
    }
}
