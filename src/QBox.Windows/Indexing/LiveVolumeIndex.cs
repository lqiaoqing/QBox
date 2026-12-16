using QBox.Core.History;
using QBox.Core.Search;
using QBox.Windows.Ntfs;

namespace QBox.Windows.Indexing;

public sealed record IndexChange(FileReference File, IndexedFile? Value);
public sealed record IndexChangeSet(JournalCheckpoint Checkpoint, IndexChange[] Changes);

// 基础索引保持不可变，查询只叠加发生过变化的记录；目录改名时子项按新父链生成路径。
public sealed class LiveVolumeIndex
{
    // 物理编号分片，旧视图与新视图共享未写入的字典。后台读取日志无需建立搜索表。
    private const int Parts = 32;
    private static int Part(ulong file) => (int)(file & (Parts - 1));
    private readonly Dictionary<ulong, IndexChange>[] _changes;
    private readonly VolumeIndex?[] _overlays;
    private readonly bool _changedDirectories;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, string> _paths = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, bool> _reachable = new();
    public VolumeIndex Base { get; }
    public JournalCheckpoint Checkpoint { get; }
    public int ChangedRecords { get; }
    internal int PathCacheCount => _paths.Count;
    public IEnumerable<IndexChange> Changes => _changes.SelectMany(part => part.Values);

    // 纯检查点推进共享同一不可变变更集合，不能仅因日志游标变化重算查询。
    public bool HasSameSearchContent(LiveVolumeIndex other) => ReferenceEquals(Base, other.Base) && ReferenceEquals(_changes, other._changes);

    public bool HasShortcutChangesFrom(LiveVolumeIndex previous, IReadOnlyList<string>? normalizedShortcutRoots = null)
    {
        for (var i = 0; i < Parts; i++)
        {
            if (ReferenceEquals(_changes[i], previous._changes[i])) continue;
            foreach (var pair in _changes[i])
            {
                if (previous._changes[i].TryGetValue(pair.Key, out var old) && ReferenceEquals(old, pair.Value)) continue;
                var before = previous.FindByRecordNumber(pair.Value.File);
                if (HasShortcutInRoots(pair.Value.Value, normalizedShortcutRoots) ||
                    previous.HasShortcutInRoots(before, normalizedShortcutRoots)) return true;
            }
        }
        return false;
    }

    private bool HasShortcutInRoots(IndexedFile? file, IReadOnlyList<string>? normalizedRoots)
    {
        if (file == null) return false;
        foreach (var name in file.Names)
        {
            if (!name.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) continue;
            if (normalizedRoots == null) return true;
            var parentPath = DirectoryPath(name.Parent, []);
            if (parentPath == null) continue;
            var folder = Path.TrimEndingDirectorySeparator(parentPath) + Path.DirectorySeparatorChar;
            if (normalizedRoots.Any(root => folder.StartsWith(root, StringComparison.OrdinalIgnoreCase))) return true;
        }
        return false;
    }

    public LiveVolumeIndex(VolumeIndex index)
    {
        Base = index;
        Checkpoint = index.Checkpoint;
        _changes = Enumerable.Range(0, Parts).Select(_ => new Dictionary<ulong, IndexChange>()).ToArray();
        _overlays = new VolumeIndex?[Parts];
    }

    private LiveVolumeIndex(LiveVolumeIndex saved, JournalCheckpoint checkpoint,
        Dictionary<ulong, IndexChange>[]? changes, bool directoryChange)
    {
        Base = saved.Base;
        Checkpoint = checkpoint;
        _changes = changes ?? saved._changes;
        ChangedRecords = changes?.Sum(part => part.Count) ?? saved.ChangedRecords;
        _changedDirectories = saved._changedDirectories || directoryChange;
        _overlays = changes == null ? saved._overlays : new VolumeIndex?[Parts];
        // 目录移动会改变其他分片的父链；普通文件改名不影响目录可达性。
        if (!directoryChange)
        {
            _paths = saved._paths;
            _reachable = saved._reachable;
            if (changes != null)
                for (var i = 0; i < Parts; i++)
                    if (ReferenceEquals(changes[i], saved._changes[i]))
                        _overlays[i] = Volatile.Read(ref saved._overlays[i]);
        }
    }

    private IEnumerable<(int Part, VolumeIndex Index)> Overlays(CancellationToken token)
    {
        for (var i = 0; i < Parts; i++)
        {
            token.ThrowIfCancellationRequested();
            if (_changes[i].Count == 0) continue;
            var overlay = Volatile.Read(ref _overlays[i]);
            if (overlay == null)
            {
                overlay = BuildOverlay(_changes[i], token);
                if (overlay == null) continue;
                overlay = Interlocked.CompareExchange(ref _overlays[i], overlay, null) ?? overlay;
            }
            yield return (i, overlay);
        }
    }

    private VolumeIndex? BuildOverlay(Dictionary<ulong, IndexChange> changes, CancellationToken token)
    {
        var files = new Dictionary<FileReference, IndexedFile>();
        void Include(IndexedFile file, int depth = 0)
        {
            if (depth >= 1024) throw new InvalidDataException("增量目录层级超过安全范围");
            if (!files.TryAdd(file.File, file)) return;
            foreach (var name in file.Names)
                if (FindFile(name.Parent) is { IsDirectory: true } parent) Include(parent, depth + 1);
        }
        foreach (var change in changes.Values)
            if (change.Value is { } file) Include(file);
        // 删除或复用的父记录不能留下伪路径，其他仍有效的硬链接继续参与搜索。
        foreach (var file in files.Values.ToArray())
        {
            var names = file.Names.Where(n => DirectoryReachable(n.Parent, [])).ToArray();
            if (names.Length == 0) files.Remove(file.File);
            else if (names.Length != file.Names.Count) files[file.File] = file with { Names = names };
        }
        // 短命覆盖层顺序写文本，避免每次 USN 应用建去重表；基础合并时再共享重复名称。
        return files.Count == 0 ? null : VolumeIndex.Create(Base.Geometry, Checkpoint, files.Values, token, false);
    }

    internal IndexedFile? FindByRecordNumber(FileReference hint)
    {
        if (_changes[Part(hint.Low)].TryGetValue(hint.RecordNumber, out var change)) return change.Value;
        return Base.FindFile(hint) ?? Base.FindByRecordNumber(hint.RecordNumber);
    }

    public IndexedFile? FindFile(FileReference id)
    {
        if (_changes[Part(id.Low)].TryGetValue(id.RecordNumber, out var change)) return change.File == id ? change.Value : null;
        return Base.FindFile(id);
    }

    public LiveVolumeIndex Apply(IEnumerable<IndexChangeSet> batches)
    {
        Dictionary<ulong, IndexChange>[]? changes = null;
        var directoryChange = false;
        var checkpoint = Checkpoint;
        foreach (var batch in batches)
        {
            if (batch == null || batch.Changes == null) throw new InvalidDataException("增量日志缺少变更集合");
            if (batch.Checkpoint.JournalId != checkpoint.JournalId || batch.Checkpoint.NextUsn < checkpoint.NextUsn)
                throw new InvalidDataException("增量日志的检查点发生回退");
            foreach (var change in batch.Changes)
            {
                changes ??= (Dictionary<ulong, IndexChange>[])_changes.Clone();
                if (change == null || change.File.High != 0 || change.File.RecordNumber == 5 && change.Value?.IsDirectory != true ||
                    change.Value is { } value && (value.File != change.File || value.Names == null || value.Names.Count == 0 || value.Names.Any(n =>
                        n == null || n.Parent.High != 0 || n.Namespace > 3 || string.IsNullOrEmpty(n.Name) || n.Name.AsSpan().ContainsAny('\\', '/', '\0') || n.Name == "..")))
                    throw new InvalidDataException("增量记录或名称无效");
                var part = Part(change.File.Low);
                if (ReferenceEquals(changes[part], _changes[part])) changes[part] = new(_changes[part]);
                directoryChange = directoryChange || change.Value?.IsDirectory == true ||
                    FindByRecordNumber(change.File)?.IsDirectory == true;
                changes[part][change.File.RecordNumber] = change;
            }
            checkpoint = batch.Checkpoint;
        }
        return new(this, checkpoint, changes, directoryChange);
    }

    internal bool IncludesBase(ulong file) => !_changes[Part(file)].ContainsKey(file & 0x0000ffffffffffffUL);
    internal bool IncludesOverlay(ulong file, int part) => Part(file) == part && _changes[part].TryGetValue(file & 0x0000ffffffffffffUL, out var change) && change.Value != null && change.File.Low == file;

    internal bool HasPath(VolumeIndex index, int nameIndex)
    {
        var id = new FileReference(index.Nodes[index.Names[nameIndex].Parent].File);
        if (id.Low == Base.Nodes[Base.RootNode].File) return true;
        return _reachable.TryGetValue(id.Low, out var cached) ? cached : DirectoryReachable(id, []);
    }

    private bool DirectoryReachable(FileReference id, HashSet<FileReference> visited)
    {
        if (id.Low == Base.Nodes[Base.RootNode].File) return true;
        if (_reachable.TryGetValue(id.Low, out var cached)) return cached;
        if (visited.Count >= 1024 || !visited.Add(id)) throw new InvalidDataException("增量目录关系存在循环或超过安全范围");
        var valid = FindFile(id) is { IsDirectory: true } file &&
            file.Names.OrderBy(name => name.Namespace == 2).Any(name => DirectoryReachable(name.Parent, visited));
        visited.Remove(id);
        // 大范围查询只记录目录是否可达，不为每个目录保留重复的完整路径字符串。
        _reachable.TryAdd(id.Low, valid);
        return valid;
    }

    internal string? PathFor(VolumeIndex index, int nameIndex)
    {
        using var textLease = index.Text.Pin();
        var name = index.Names[nameIndex];
        var parent = DirectoryPath(new(index.Nodes[name.Parent].File), []);
        return parent == null ? null : Path.Combine(parent, index.Text.Slice(name.Offset, name.Length).ToString());
    }

    private string? DirectoryPath(FileReference id, HashSet<FileReference> visited)
    {
        if (id.Low == Base.Nodes[Base.RootNode].File) return Base.Geometry.Root;
        if (_paths.TryGetValue(id.Low, out var cached)) return cached.Length == 0 ? null : cached;
        if (visited.Count >= 1024) throw new InvalidDataException("增量目录层级超过安全范围");
        if (!visited.Add(id)) throw new InvalidDataException("增量目录关系存在循环");
        string? path = null;
        if (FindFile(id) is { IsDirectory: true } file)
        {
            foreach (var name in file.Names.OrderBy(n => n.Namespace == 2))
            {
                var parent = DirectoryPath(name.Parent, visited);
                if (parent != null) { path = Path.Combine(parent, name.Name); break; }
            }
        }
        visited.Remove(id);
        if (_paths.Count < 8192) _paths.TryAdd(id.Low, path ?? "");
        return path;
    }

    public void ReleaseIdleCaches()
    {
        _paths.Clear();
        _reachable.Clear();
    }

    private const int WarmPathLimit = 256;

    public void PrefetchSearchHotPath(CancellationToken cancellationToken = default)
    {
        Base.PrefetchSearchHotPath(cancellationToken);
        foreach (var overlay in _overlays) overlay?.PrefetchSearchHotPath(cancellationToken);
        if (ChangedRecords == 0) return;
        var warmed = 0;
        foreach (var change in Changes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileReference directory;
            if (change.Value is { IsDirectory: true } file) directory = file.File;
            else if (change.Value is { Names.Count: > 0 } changed) directory = changed.Names[0].Parent;
            else continue;
            if (directory.Low == 0 || directory.Low == Base.Nodes[Base.RootNode].File) continue;
            DirectoryReachable(directory, []);
            DirectoryPath(directory, []);
            if (++warmed >= WarmPathLimit) break;
        }
    }

    public void SearchInto(SearchCollector collector, HistoryView history, CancellationToken cancellationToken = default,
        ISet<string>? replacedShortcutIds = null, IReadOnlySet<string>? representedExecutables = null)
    {
        Base.SearchInto(collector, history, cancellationToken, replacedShortcutIds, representedExecutables,
            this, false, _changedDirectories);
        foreach (var (part, overlay) in Overlays(cancellationToken))
            overlay.SearchInto(collector, history, cancellationToken, replacedShortcutIds, representedExecutables,
                this, true, true, part);
    }

    internal IEnumerable<SearchCandidate> ShortcutCandidates(CancellationToken cancellationToken) =>
        Base.ShortcutCandidates(cancellationToken, this, false, _changedDirectories)
            .Concat(Overlays(cancellationToken).SelectMany(item =>
                item.Index.ShortcutCandidates(cancellationToken, this, true, true, item.Part)));
}
