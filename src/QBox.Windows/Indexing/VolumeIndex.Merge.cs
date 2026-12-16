using QBox.Windows.Ntfs;

namespace QBox.Windows.Indexing;

public sealed partial class VolumeIndex
{
    // 两遍归并：第一遍确定节点新编号，第二遍重映射父引用。只展开变更过的文件。
    public static VolumeIndex Merge(LiveVolumeIndex view, CancellationToken token = default)
    {
        var saved = view.Base;
        using var lease = saved.Text.Pin();
        var delta = view.Changes.Where(c => c.Value != null).Select(c => c.Value!)
            .OrderBy(f => f.File.Low).ToArray();
        var replaced = view.Changes.Select(c => c.File.RecordNumber).ToHashSet();
        var oldToNew = new int[saved.FileCount];
        var changedIds = new Dictionary<ulong,int>(delta.Length);
        var count = 0;
        var nameCount = 0;
        var next = 0;
        void AddChanged()
        {
            var f = delta[next++];
            changedIds.Add(f.File.Low, count++);
            nameCount = checked(nameCount + f.Names.Count);
        }
        for (var i = 0; i < saved.FileCount; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var old = saved.Nodes[i];
            while (next < delta.Length && delta[next].File.Low < old.File) AddChanged();
            if (replaced.Contains(new FileReference(old.File).RecordNumber)) { oldToNew[i] = -1; continue; }
            oldToNew[i] = count++;
            nameCount = checked(nameCount + old.NameCount);
        }
        while (next < delta.Length) AddChanged();

        int Parent(ulong file)
        {
            if (changedIds.TryGetValue(file, out var id)) return id;
            var lo = 0;
            var hi = saved.FileCount - 1;
            while (lo <= hi)
            {
                var mid = lo + (hi - lo) / 2;
                var key = saved.Nodes[mid].File;
                if (key == file && oldToNew[mid] >= 0) return oldToNew[mid];
                if (key < file) lo = mid + 1;
                else hi = mid - 1;
            }
            // 父目录删除或编号复用后可能仍有孤儿硬链接，交给完整父链修复流程。
            throw new InvalidDataException("合并需要修复父目录");
        }

        var nodes = new IndexNode[count];
        var names = new IndexName[nameCount];
        var pool = new NameTextPool(Math.Min(nameCount, 65536));
        var used = 0;
        var pos = 0;
        next = 0;
        for (var i = 0; i < count; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var first = used;
            if (next < delta.Length && changedIds[delta[next].File.Low] == i)
            {
                var f = delta[next++];
                foreach (var n in f.Names.OrderBy(n => n.Namespace == 2).ThenBy(n => n.Parent.Low)
                             .ThenBy(n => n.Name, StringComparer.Ordinal).DistinctBy(n => (n.Parent, n.Name)))
                    names[used++] = new(Parent(n.Parent.Low), pool.Add(n.Name.AsMemory(), true), n.Name.Length, n.Namespace, n.Attributes);
                nodes[i] = new(f.File.Low, first, used - first, f.IsDirectory, f.LastUsn, f.LinkCount);
                continue;
            }
            while (oldToNew[pos] < 0) pos++;
            var node = saved.Nodes[pos++];
            for (var j = 0; j < node.NameCount; j++)
            {
                var n = saved.Names[node.FirstName + j];
                var parent = oldToNew[n.Parent];
                if (parent < 0) parent = Parent(saved.Nodes[n.Parent].File);
                var offset = pool.Add(saved.Text.Slice(n.Offset, n.Length), true);
                names[used++] = new(parent, offset, n.Length, n.Namespace, n.Attributes);
            }
            nodes[i] = new(node.File, first, node.NameCount, node.IsDirectory, node.LastUsn, node.LinkCount);
        }
        if (used != names.Length) Array.Resize(ref names, used);
        return new(saved.Geometry, view.Checkpoint, DateTimeOffset.UtcNow, new IndexNodeTable(nodes),
            new IndexNameTable(names), pool.ToString().AsMemory(), token, pool.Shared ? 2 : 1);
    }
}
