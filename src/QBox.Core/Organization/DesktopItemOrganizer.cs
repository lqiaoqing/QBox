namespace QBox.Core.Organization;

public enum DesktopTimeBand { ThreeDays, Week, Month, Older }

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
    private static readonly HashSet<string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".svg", ".ico", ".heic", ".tiff", ".avif"
    };
    private static readonly HashSet<string> AudioVideoTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".mp3", ".wav", ".flac", ".aac", ".webm", ".m4a"
    };
    private static readonly StringComparer Names = StringComparer.Create(System.Globalization.CultureInfo.CurrentCulture,
        System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.NumericOrdering);

    // 手动整理只收纳普通文件和目录，时间只影响格内展示。
    public static bool CanCollect(DesktopIcon icon) => !icon.IsShellItem && !icon.IsShortcut;

    public static bool Matches(DesktopIcon icon, DesktopRecentCategoryFilter filter) => filter switch
    {
        DesktopRecentCategoryFilter.Folders => icon.IsDirectory,
        DesktopRecentCategoryFilter.Documents => !icon.IsDirectory && DocumentTypes.Contains(icon.Extension),
        DesktopRecentCategoryFilter.Archives => !icon.IsDirectory && ArchiveTypes.Contains(icon.Extension),
        DesktopRecentCategoryFilter.Images => !icon.IsDirectory && ImageTypes.Contains(icon.Extension),
        DesktopRecentCategoryFilter.AudioVideo => !icon.IsDirectory && AudioVideoTypes.Contains(icon.Extension),
        _ => true
    };

    public static DesktopTimeBand TimeBand(DesktopIcon icon, DateTimeOffset now)
    {
        var time = icon.ModifiedUtc ?? icon.CreatedUtc ?? DateTimeOffset.MinValue;
        if (time >= now.AddDays(-3)) return DesktopTimeBand.ThreeDays;
        if (time >= now.AddDays(-7)) return DesktopTimeBand.Week;
        return time >= now.AddMonths(-1) ? DesktopTimeBand.Month : DesktopTimeBand.Older;
    }

    public static string[] PendingCollection(DesktopOrganizerState state, IEnumerable<DesktopIcon> icons)
    {
        var assigned = state.Assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return icons.Where(icon => CanCollect(icon) && !assigned.Contains(icon.Target)).Select(icon => icon.Target)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static DesktopIcon[] Sort(IEnumerable<DesktopIcon> icons, DesktopFence fence)
    {
        var ranked = (fence.ManualOrder ?? []).Select((path, index) => (path, index))
            .DistinctBy(item => item.path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(item => item.path, item => item.index, StringComparer.OrdinalIgnoreCase);
        var pinned = (fence.PinnedTargets ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return SortBy(icons, fence.SortMode, ranked).OrderByDescending(icon => pinned.Contains(icon.Target)).ToArray();
    }

    public static DesktopIcon[] SortLoose(IEnumerable<DesktopIcon> icons, DesktopFenceSortMode mode) => SortBy(icons, mode, null).ToArray();

    private static IEnumerable<DesktopIcon> SortBy(IEnumerable<DesktopIcon> icons, DesktopFenceSortMode mode,
        IReadOnlyDictionary<string, int>? ranked) => mode switch
        {
            DesktopFenceSortMode.Manual => icons.OrderBy(item => ranked?.GetValueOrDefault(item.Target, int.MaxValue) ?? int.MaxValue),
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
        };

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
        string[]? RenameOrder(string[]? items) => items?.Any(Old) == true
            ? items.Where(path => Old(path) || !New(path)).Select(path => Old(path) ? newPath : path)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : items;
        DesktopFence[] Fences(DesktopFence[] items) => items.Select(fence => fence with
        {
            ManualOrder = RenameOrder(fence.ManualOrder),
            PinnedTargets = RenameOrder(fence.PinnedTargets)
        }).ToArray();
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
