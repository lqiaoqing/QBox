namespace QBox.Core.Organization;

public sealed record DesktopReference(string Name, string Target, string? Arguments = null, string? AppId = null,
    string? IndexedId = null)
{
    public bool Matches(DesktopReference other) =>
        AppId != null || other.AppId != null
            ? string.Equals(AppId, other.AppId, StringComparison.OrdinalIgnoreCase)
            : string.Equals(Target, other.Target, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Arguments ?? "", other.Arguments ?? "", StringComparison.Ordinal);
}

public sealed record DesktopGroup(Guid Id, string Name, DesktopReference[] Items)
{
    public DesktopGroup Add(DesktopReference item) =>
        Items.Any(existing => existing.Matches(item)) ? this : this with { Items = [.. Items, item] };
}

public sealed record DesktopBox(Guid Id, string Name, Guid? GroupId, string? Folder, string? Monitor,
    double Left = 24, double Top = 40, double Width = 280, double Height = 260,
    bool Collapsed = false, bool Locked = false, bool ListView = false,
    DesktopBoxSort Sort = DesktopBoxSort.DesktopOrder, DesktopBoxSurface Surface = DesktopBoxSurface.Translucent);

public enum DesktopBoxSort { DesktopOrder, NameAscending, NameDescending, Type }
public enum DesktopBoxSurface { Translucent, Darker }

public sealed record DesktopOrganization(int Version, bool Enabled, bool StartWithWindows, string Hotkey,
    DesktopGroup[] Groups, DesktopBox[] Boxes, Dictionary<string, string> Destinations,
    DesktopLayout[]? Layouts = null, ArchiveNameRule[]? NameRules = null, string? StorageRoot = null,
    DesktopBox[]? StorageLayout = null, bool DesktopContextMenu = false,
    bool IconOrganizationEnabled = false, DesktopBox[]? IconLayout = null, DesktopIconAssignment[]? IconAssignments = null)
{
    public static DesktopOrganization Empty => new(1, false, false, "", [], [], []);

    // 切回普通桌面时保留格子与图标归属，供下一次一键整理使用。
    public DesktopOrganization SetIconLayoutActive(bool active)
    {
        if (!active) return this with { IconOrganizationEnabled = false };
        return IconLayout is { Length: > 0 } ? this with { Enabled = true, IconOrganizationEnabled = true } : this;
    }
}

public sealed record DesktopLayout(string Name, DesktopBox[] Boxes);
public sealed record DesktopLayoutExport(int Version, DesktopGroup[] Groups, DesktopBox[] Boxes, DesktopLayout[] Layouts);
public sealed record ArchiveNameRule(string Pattern, string Category);

public sealed record ArchiveIdentity(string Id, long Length, long LastWriteUtc);
public enum ArchiveItemKind { File, Shortcut, Directory }
public sealed record ArchiveSource(string Path, ArchiveIdentity? Identity, string? SkipReason = null, ArchiveItemKind Kind = ArchiveItemKind.File);
public sealed record ArchivePlanItem(ArchiveSource Source, string Category, string? Destination, bool Selected, string? SkipReason);
public enum ArchiveStatus { Pending, Copied, Moved, Skipped, RetainedBoth, Restored, Review }
public sealed record ArchiveEntry(ArchiveSource Source, string Destination, ArchiveStatus Status,
    ArchiveIdentity? DestinationIdentity = null, string? Detail = null, string? StagingPath = null,
    ArchiveIdentity? RestoreIdentity = null, bool Restoring = false, string? StorageFolderIdentity = null);
public sealed record ArchiveBatch(Guid Id, DateTimeOffset Created, ArchiveEntry[] Entries,
    string? StorageRoot = null, string? DesktopIdentity = null);
public sealed record StorageFolder(string Category, string Path);
public sealed record StorageRestoreItem(Guid BatchId, int Index, string Source, string Destination, string? SkipReason);
public sealed record DesktopIconAssignment(string Target, Guid BoxId);
public sealed record DesktopIconPosition(int X, int Y, int CellWidth, int CellHeight, int IconSize);
public readonly record struct DesktopIconBounds(int Left, int Top, int Right, int Bottom)
{
    public bool Intersects(DesktopIconBounds other) =>
        Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;
}
public sealed record DesktopIcon(string Name, string Target, bool IsDirectory = false, bool IsShellItem = false,
    DesktopIconPosition? Position = null, DesktopIconBounds? Bounds = null);

public static class DesktopIconOrganization
{
    public static DesktopIconBounds[]? PlanMask(DesktopIcon[] icons, IReadOnlySet<string> assigned)
    {
        if (icons.Any(icon => icon.Bounds == null)) return null;
        var cuts = icons.Where(icon => assigned.Contains(icon.Target)).Select(icon => icon.Bounds!.Value).Distinct().ToArray();
        if (cuts.Length == 0 || icons.Any(icon => !assigned.Contains(icon.Target) &&
                cuts.Any(cut => cut.Intersects(icon.Bounds!.Value)))) return null;
        return cuts;
    }

    public static IEnumerable<DesktopIcon> OrderItems(IEnumerable<DesktopIcon> icons, DesktopBoxSort sort)
    {
        var names = StringComparer.Create(System.Globalization.CultureInfo.CurrentCulture,
            System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.NumericOrdering);
        return sort switch
        {
            DesktopBoxSort.NameAscending => icons.OrderBy(item => item.Name, names),
            DesktopBoxSort.NameDescending => icons.OrderByDescending(item => item.Name, names),
            DesktopBoxSort.Type => icons.OrderBy(item => item.IsShellItem ? 0 : item.IsDirectory ? 1 : 2)
                .ThenBy(item => Path.GetExtension(item.Target), StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.Name, names),
            _ => icons
        };
    }

    public static DesktopIconAssignment[] Assign(IEnumerable<DesktopIconAssignment> current, string target, Guid? box) =>
        [.. current.Where(item => !string.Equals(item.Target, target, StringComparison.OrdinalIgnoreCase)),
         .. (box is { } id ? new[] { new DesktopIconAssignment(target, id) } : [])];
}
public enum DesktopAction { Organize, NewBox, Restore }

public static class DesktopActions
{
    public static readonly (DesktopAction Action, string Argument, string Label)[] Commands =
        [(DesktopAction.Organize, "organize", "一键整理桌面"), (DesktopAction.NewBox, "new-box", "新建格子"),
         (DesktopAction.Restore, "restore", "恢复桌面")];
}

public static class DesktopArchivePlanner
{
    public const string Images = "图片";
    public const string Documents = "文档";
    public const string Packages = "压缩包";
    public const string Other = "其他";
    public const string Shortcuts = "应用快捷方式";
    public const string Folders = "文件夹";
    public static IReadOnlyList<string> Categories { get; } = [Images, Documents, Packages, Other];
    public static IReadOnlyList<string> StorageCategories { get; } = [Shortcuts, Folders, Documents, Images, Packages, Other];

    public static ArchivePlanItem[] Plan(IEnumerable<ArchiveSource> sources, IReadOnlyDictionary<string, string> destinations,
        Func<string, bool> exists, IReadOnlyList<ArchiveNameRule>? rules = null, string? targetCategory = null)
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<ArchivePlanItem>();
        foreach (var source in sources.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(source.Path);
            var category = targetCategory ?? (source.Kind switch
            {
                ArchiveItemKind.Shortcut => Shortcuts,
                ArchiveItemKind.Directory => Folders,
                _ => rules?.FirstOrDefault(rule => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
                    rule.Pattern, name, ignoreCase: true))?.Category ?? Classify(source.Path)
            });
            if (source.SkipReason != null || source.Identity == null)
            {
                output.Add(new(source, category, null, false, source.SkipReason ?? "无法核对源文件"));
                continue;
            }
            var folder = destinations[category];
            var path = Path.Combine(folder, name);
            if (string.Equals(path, source.Path, StringComparison.OrdinalIgnoreCase))
            {
                output.Add(new(source, category, null, false, "目标与源文件相同"));
                continue;
            }
            var extension = source.Kind == ArchiveItemKind.Directory ? "" : Path.GetExtension(name);
            for (var suffix = 2; exists(path) || !reserved.Add(path); suffix++)
                path = Path.Combine(folder, $"{name[..(name.Length - extension.Length)]} ({suffix}){extension}");
            output.Add(new(source, category, path, category != Other && source.Kind != ArchiveItemKind.Directory, null));
        }
        return [.. output];
    }

    public static string Classify(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".svg" => Images,
        ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".pdf" or ".txt" or ".md" or ".csv" => Documents,
        ".zip" or ".7z" or ".rar" or ".gz" or ".tar" => Packages,
        _ => Other
    };
}
