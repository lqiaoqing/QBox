using QBox.Core.Organization;
using QBox.Windows.Applications;
using QBox.Windows.Shortcuts;

namespace QBox.Windows;

public sealed partial class DesktopArchiveService
{
    public string ValidateStorageRoot(string root)
    {
        if (!Path.IsPathFullyQualified(root)) throw new IOException("请选择绝对收纳路径");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var desktopPath = Path.GetFullPath(desktop);
        var state = Path.GetFullPath(stateDirectory);
        if (ContainsPath(desktopPath, root) || ContainsPath(root, desktopPath) ||
            ContainsPath(root, state) || ContainsPath(state, root))
            throw new IOException("请选择桌面及 QBox 数据目录之外的独立文件夹");
        DesktopArchiveFileSystem.ValidateLocalPath(desktopPath, allowMissing: false);
        DesktopArchiveFileSystem.ValidateLocalPath(root, allowMissing: true);
        if (File.Exists(root)) throw new IOException("收纳位置必须是文件夹");
        var nearest = root;
        while (!Directory.Exists(nearest))
            nearest = Path.GetDirectoryName(nearest) ?? throw new IOException("收纳磁盘不可用");
        if (DesktopArchiveFileSystem.DirectoryIdentity(desktopPath).Volume != DesktopArchiveFileSystem.DirectoryIdentity(nearest).Volume)
            throw new IOException("请选择与当前桌面同盘的独立收纳文件夹");
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any() &&
            !History().Any(batch => SamePath(batch.StorageRoot, root)))
            throw new IOException("首次收纳请选择新文件夹或空文件夹");
        return root;
    }

    public ArchivePlanItem[] PreviewStorage(string root, IReadOnlyList<ArchiveNameRule>? rules, CancellationToken token,
        string[]? subset = null, string? targetCategory = null)
    {
        root = ValidateStorageRoot(root);
        if (targetCategory != null && !DesktopArchivePlanner.StorageCategories.Contains(targetCategory))
            throw new ArgumentException("无效的收纳分类");
        var existing = History().Where(batch => SamePath(batch.StorageRoot, root)).ToArray();
        var destinations = DesktopArchivePlanner.StorageCategories.ToDictionary(category => category,
            category => Path.Combine(root, category));
        var paths = subset == null ? Directory.EnumerateFileSystemEntries(desktop) :
            subset.Where(Path.IsPathFullyQualified).Select(Path.GetFullPath).Where(IsDesktopChild).Distinct(StringComparer.OrdinalIgnoreCase);
        var sources = paths.Select(path =>
        {
            token.ThrowIfCancellationRequested();
            var source = _files.InspectStorage(path, token);
            if (source.Kind != ArchiveItemKind.Shortcut || source.SkipReason != null) return source;
            var shortcut = ShellApartment.Run(() => ShellLinkReader.ReadPath(path, requireAbsolute: true));
            return shortcut == null || ContainsPath(desktop, shortcut.Target, includeEqual: false) ||
                (shortcut.WorkingDirectory.Length != 0 && ContainsPath(desktop, shortcut.WorkingDirectory, includeEqual: false))
                ? source with { SkipReason = "快捷方式依赖桌面中的目标，已保留在原位" } : source;
        });
        return DesktopArchivePlanner.Plan(sources, destinations, DesktopArchiveFileSystem.Exists, rules, targetCategory)
            .Select(item =>
            {
                if (item.Destination == null) return item;
                try { ValidateCategory(root, item.Destination, existing); return item; }
                catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error))
                {
                    return item with { Selected = false, Destination = null, SkipReason = error.Message };
                }
            }).ToArray();
    }

    public ArchiveBatch ApplyStorage(string root, ArchivePlanItem[] plan, CancellationToken token) => Run(() =>
    {
        root = ValidateStorageRoot(root);
        var previous = History().Where(batch => SamePath(batch.StorageRoot, root)).ToArray();
        foreach (var item in plan.Where(item => item.Selected && item.Destination != null && item.SkipReason == null))
            ValidateCategory(root, item.Destination!, previous);
        return ApplyCore(plan, token, root, DesktopArchiveFileSystem.DirectoryIdentity(desktop).Id);
    });

    public StorageFolder[] StorageFolders()
    {
        var results = new Dictionary<string, StorageFolder>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in History().Where(batch => batch.StorageRoot != null))
        {
            foreach (var entry in batch.Entries)
            {
                if (entry.StorageFolderIdentity == null || entry.Status is not (ArchiveStatus.Moved or ArchiveStatus.Restored or ArchiveStatus.Review)) continue;
                var folder = Path.GetDirectoryName(entry.Destination)!;
                if (results.ContainsKey(folder) || !IsCategoryPath(batch.StorageRoot!, entry.Destination)) continue;
                try
                {
                    DesktopArchiveFileSystem.ValidateLocalPath(folder, allowMissing: false);
                    if (DesktopArchiveFileSystem.DirectoryIdentity(folder).Id == entry.StorageFolderIdentity &&
                        Directory.EnumerateFileSystemEntries(folder).Any())
                        results.Add(folder, new(Path.GetFileName(folder), folder));
                }
                catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error)) { }
            }
        }
        return [.. results.Values];
    }

    public void RecoverStorage() => Run(() =>
    {
        foreach (var batch in History().Where(batch => batch.StorageRoot != null))
        {
            var updated = false;
            for (var index = 0; index < batch.Entries.Length; index++)
            {
                var entry = batch.Entries[index];
                if (entry.Status != ArchiveStatus.Pending) continue;
                batch.Entries[index] = Observe(entry, "已核对中断后的收纳状态", storage: true);
                updated = true;
            }
            if (updated) Save(batch);
        }
        return true;
    });

    public StorageRestoreItem[] PreviewStorageRestore(string? folder, CancellationToken token)
    {
        var rows = new List<StorageRestoreItem>();
        foreach (var batch in History().Where(batch => batch.StorageRoot != null))
        {
            for (var index = batch.Entries.Length - 1; index >= 0; index--)
            {
                token.ThrowIfCancellationRequested();
                var entry = batch.Entries[index];
                if (entry.Status is not (ArchiveStatus.Moved or ArchiveStatus.Review)) continue;
                if (folder != null && !SamePath(folder, Path.GetDirectoryName(entry.Destination))) continue;
                string? reason = null;
                try
                {
                    ValidateStorageBatch(batch, entry);
                    if (entry.Status == ArchiveStatus.Review) throw new IOException(entry.Detail ?? "请核对原位置和收纳位置");
                    if (DesktopArchiveFileSystem.Exists(entry.Source.Path)) throw new IOException("原位置已被占用");
                    if (_files.InspectStorage(entry.Destination, token, entry.Source.Kind, restoring: true).Identity != entry.DestinationIdentity ||
                        entry.DestinationIdentity == null) throw new IOException("收纳项目失效或已变化");
                }
                catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error)) { reason = error.Message; }
                rows.Add(new(batch.Id, index, entry.Destination, entry.Source.Path, reason));
            }
        }
        return [.. rows];
    }

    public ArchiveEntry[] RestoreStorage(StorageRestoreItem[] selected, CancellationToken token) => Run<ArchiveEntry[]>(() =>
    {
        var results = new List<ArchiveEntry>();
        foreach (var group in selected.Where(item => item.SkipReason == null).GroupBy(item => item.BatchId))
        {
            var batch = Read(group.Key);
            if (batch.StorageRoot == null) throw new IOException("记录不属于桌面收纳");
            foreach (var item in group.DistinctBy(item => item.Index).OrderByDescending(item => item.Index))
            {
                if (token.IsCancellationRequested) return [.. results];
                if ((uint)item.Index >= (uint)batch.Entries.Length) continue;
                var entry = batch.Entries[item.Index];
                if (entry.Status != ArchiveStatus.Moved || !SamePath(entry.Destination, item.Source) ||
                    !SamePath(entry.Source.Path, item.Destination)) continue;
                Transfer(batch, item.Index, restore: true, token);
                results.Add(batch.Entries[item.Index]);
            }
        }
        return [.. results];
    });

    private ulong ValidateStorageBatch(ArchiveBatch batch, ArchiveEntry entry)
    {
        DesktopArchiveFileSystem.ValidateLocalPath(desktop, allowMissing: false);
        var desktopId = DesktopArchiveFileSystem.DirectoryIdentity(desktop);
        if (batch.DesktopIdentity != desktopId.Id || !IsDesktopChild(entry.Source.Path))
            throw new IOException("桌面目录已变化，请核对原路径");
        if (!IsCategoryPath(batch.StorageRoot!, entry.Destination))
            throw new IOException("收纳记录的目标目录无效");
        if (entry.StorageFolderIdentity != null)
        {
            var folder = Path.GetDirectoryName(entry.Destination)!;
            DesktopArchiveFileSystem.ValidateLocalPath(folder, allowMissing: false);
            if (DesktopArchiveFileSystem.DirectoryIdentity(folder).Id != entry.StorageFolderIdentity)
                throw new IOException("收纳目录已被替换，请核对原位置");
        }
        return desktopId.Volume;
    }

    private void ValidateCategory(string root, string path, ArchiveBatch[] previous)
    {
        if (!IsCategoryPath(root, path)) throw new IOException("收纳分类路径无效");
        var folder = Path.GetDirectoryName(path)!;
        DesktopArchiveFileSystem.ValidateLocalPath(folder, allowMissing: true);
        if (File.Exists(folder)) throw new IOException("收纳分类目录已被文件占用");
        if (!Directory.Exists(folder)) return;
        var id = DesktopArchiveFileSystem.DirectoryIdentity(folder).Id;
        var registered = previous.SelectMany(batch => batch.Entries)
            .Where(entry => SamePath(folder, Path.GetDirectoryName(entry.Destination)) && entry.StorageFolderIdentity != null)
            .Select(entry => entry.StorageFolderIdentity).ToArray();
        if (registered.Contains(id, StringComparer.Ordinal)) return;
        if (registered.Length != 0 || Directory.EnumerateFileSystemEntries(folder).Any())
            throw new IOException("收纳分类目录已被占用或替换，请选择新收纳位置");
    }

    private static bool IsCategoryPath(string root, string path) =>
        Path.GetDirectoryName(path) is { } folder && SamePath(Path.GetDirectoryName(folder), root) &&
        DesktopArchivePlanner.StorageCategories.Contains(Path.GetFileName(folder));

    private bool IsDesktopChild(string path) => SamePath(Path.GetDirectoryName(path),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(desktop)));

    private static bool SamePath(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool ContainsPath(string parent, string path, bool includeEqual = true)
    {
        parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return (includeEqual && SamePath(path, parent)) ||
            path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }
}
