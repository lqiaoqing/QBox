using System.Runtime.Versioning;
using System.Text.Json;
using QBox.Core.Organization;

namespace QBox.Windows;

[SupportedOSPlatform("windows")]
public sealed partial class DesktopArchiveService(string desktop, string stateDirectory)
{
    private readonly DesktopArchiveFileSystem _files = new();
    private readonly string _history = Path.Combine(stateDirectory, "archive");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private int _busy;

    public ArchivePlanItem[] Preview(IReadOnlyDictionary<string, string> destinations, IReadOnlyList<ArchiveNameRule>? rules = null)
    {
        DesktopArchiveFileSystem.ValidateLocalPath(desktop, allowMissing: false);
        foreach (var folder in destinations.Values)
        {
            DesktopArchiveFileSystem.ValidateLocalPath(folder, allowMissing: true);
            if (File.Exists(folder)) throw new IOException("归档目标必须是文件夹");
        }
        return DesktopArchivePlanner.Plan(Directory.EnumerateFileSystemEntries(desktop).Select(_files.Inspect),
            destinations, DesktopArchiveFileSystem.Exists, rules);
    }

    public ArchiveBatch[] History()
    {
        if (!Directory.Exists(_history)) return [];
        return Directory.EnumerateFiles(_history, "*.json").Select(path =>
            JsonSerializer.Deserialize<ArchiveBatch>(File.ReadAllBytes(path), Json)
                ?? throw new InvalidDataException("归档记录无法读取"))
            .OrderByDescending(batch => batch.Created).ToArray();
    }

    public ArchiveBatch Apply(IEnumerable<ArchivePlanItem> plan, CancellationToken token) =>
        Run(() => ApplyCore(plan, token));

    private ArchiveBatch ApplyCore(IEnumerable<ArchivePlanItem> plan, CancellationToken token,
        string? storageRoot = null, string? desktopIdentity = null)
    {
        var entries = plan.Where(item => item is { Selected: true, Destination: not null, SkipReason: null })
            .Select(item =>
            {
                if (item.Source.Identity == null || !IsDesktopChild(item.Source.Path) ||
                    (storageRoot == null && item.Source.Kind != ArchiveItemKind.File))
                    throw new IOException("源文件不在当前桌面的直接子项中");
                return new ArchiveEntry(item.Source, item.Destination!, ArchiveStatus.Pending);
            }).ToArray();
        if (entries.Length == 0) throw new InvalidOperationException("请先勾选要归档的文件");
        var batch = new ArchiveBatch(Guid.NewGuid(), DateTimeOffset.Now, entries, storageRoot, desktopIdentity);
        Save(batch);
        for (var index = 0; index < entries.Length; index++)
        {
            if (token.IsCancellationRequested)
            {
                for (; index < entries.Length; index++)
                    entries[index] = entries[index] with { Status = ArchiveStatus.Skipped, Detail = "已取消" };
                Save(batch);
                break;
            }
            Transfer(batch, index, restore: false, token);
        }
        return batch;
    }

    public ArchiveBatch Undo(Guid id, CancellationToken token) => Run(() =>
    {
        var batch = Read(id);
        if (batch.StorageRoot != null) throw new InvalidOperationException("请通过「恢复桌面」预览并恢复收纳项目");
        for (var index = batch.Entries.Length - 1; index >= 0 && !token.IsCancellationRequested; index--)
            if (batch.Entries[index].Status == ArchiveStatus.Moved)
                Transfer(batch, index, restore: true, token);
        return batch;
    });

    public ArchiveBatch Reconcile(Guid id) => Run(() =>
    {
        var batch = Read(id);
        for (var index = 0; index < batch.Entries.Length; index++)
        {
            var entry = batch.Entries[index];
            if (entry.Status is not (ArchiveStatus.Pending or ArchiveStatus.Copied or ArchiveStatus.Review or ArchiveStatus.RetainedBoth)) continue;
            batch.Entries[index] = Observe(entry, "已核对中断后的文件状态", batch.StorageRoot != null);
        }
        Save(batch);
        return batch;
    });

    private void Transfer(ArchiveBatch batch, int index, bool restore, CancellationToken token)
    {
        var original = batch.Entries[index];
        var source = restore ? original.Destination : original.Source.Path;
        var destination = restore ? original.Source.Path : original.Destination;
        var identity = restore ? original.DestinationIdentity! : original.Source.Identity!;
        var entry = original with { Status = ArchiveStatus.Pending, Restoring = restore, Detail = null };
        batch.Entries[index] = entry;
        Save(batch);
        try
        {
            void Checkpoint(ArchiveTransfer progress)
            {
                entry = entry with
                {
                    StagingPath = progress.StagingPath,
                    DestinationIdentity = restore ? entry.DestinationIdentity : progress.Identity,
                    RestoreIdentity = restore ? progress.Identity : null,
                    StorageFolderIdentity = batch.StorageRoot != null && !restore
                        ? DesktopArchiveFileSystem.DirectoryIdentity(Path.GetDirectoryName(destination)!).Id
                        : entry.StorageFolderIdentity,
                    Status = progress.Published ? ArchiveStatus.Copied : ArchiveStatus.Pending
                };
                batch.Entries[index] = entry;
                Save(batch);
            }
            ArchiveIdentity moved;
            if (batch.StorageRoot != null)
            {
                var volume = ValidateStorageBatch(batch, original);
                moved = _files.MoveStorage(source, original.Source.Kind, identity, destination, Checkpoint, restore, volume, token);
            }
            else moved = _files.Move(source, identity, destination, Checkpoint, token);
            batch.Entries[index] = entry with
            {
                Status = restore ? ArchiveStatus.Restored : ArchiveStatus.Moved,
                DestinationIdentity = restore ? original.DestinationIdentity : moved,
                RestoreIdentity = restore ? moved : null,
                StagingPath = null
            };
        }
        catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error) ||
                                      error is OperationCanceledException or System.Runtime.InteropServices.COMException)
        {
            batch.Entries[index] = Observe(entry, error is OperationCanceledException ? "已取消" : error.Message, batch.StorageRoot != null);
        }
        Save(batch);
    }

    private ArchiveEntry Observe(ArchiveEntry entry, string detail, bool storage)
    {
        var from = entry.Restoring ? entry.Destination : entry.Source.Path;
        var to = entry.Restoring ? entry.Source.Path : entry.Destination;
        var fromIdentity = entry.Restoring ? entry.DestinationIdentity : entry.Source.Identity;
        var toIdentity = entry.Restoring ? entry.RestoreIdentity : entry.DestinationIdentity;
        var source = storage ? _files.InspectStorage(from, CancellationToken.None, entry.Source.Kind, restoring: true) : _files.Inspect(from);
        var destination = storage ? _files.InspectStorage(to, CancellationToken.None, entry.Source.Kind, restoring: true) : _files.Inspect(to);
        if (entry.StagingPath != null && toIdentity != null && fromIdentity != null && source.Identity == fromIdentity &&
            string.Equals(Path.GetDirectoryName(entry.StagingPath), Path.GetDirectoryName(to), StringComparison.OrdinalIgnoreCase))
            DesktopArchiveFileSystem.DiscardStaging(entry.StagingPath, toIdentity.Id);

        if (toIdentity != null && destination.Identity == toIdentity)
        {
            if (IsMissing(from)) return entry with { Status = entry.Restoring ? ArchiveStatus.Restored : ArchiveStatus.Moved, Detail = detail };
            if (source.Identity == fromIdentity)
                return entry with { Status = ArchiveStatus.RetainedBoth, Detail = "源文件和目标副本均已保留" };
        }
        if (source.Identity != null && source.Identity == fromIdentity)
            return entry with { Status = entry.Restoring ? ArchiveStatus.Moved : ArchiveStatus.Skipped, Detail = detail };
        return entry with { Status = ArchiveStatus.Review, Detail = detail + "。请核对源文件和目标文件" };
    }

    private static bool IsMissing(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error)) { return false; }
    }

    private T Run<T>(Func<T> action)
    {
        if (Interlocked.Exchange(ref _busy, 1) != 0) throw new InvalidOperationException("已有归档任务正在运行");
        try { return action(); }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private ArchiveBatch Read(Guid id) =>
        JsonSerializer.Deserialize<ArchiveBatch>(File.ReadAllBytes(RecordPath(id)), Json)
            ?? throw new InvalidDataException("归档记录无法读取");

    private string RecordPath(Guid id) => Path.Combine(_history, id.ToString("N") + ".json");

    private void Save(ArchiveBatch batch)
    {
        Directory.CreateDirectory(_history);
        var path = RecordPath(batch.Id);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, batch, Json);
                stream.Flush(flushToDisk: true);
            }
            // 安全软件短暂占用记录时保留已刷盘的临时文件，有限重试原子发布。
            for (var retry = 0; ; retry++)
            {
                try { File.Move(temp, path, overwrite: true); break; }
                catch (Exception error) when (retry < 4 && error is IOException or UnauthorizedAccessException &&
                                              (error.HResult & 0xffff) is 5 or 32 or 33)
                {
                    Thread.Sleep(30 * (retry + 1));
                }
            }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
