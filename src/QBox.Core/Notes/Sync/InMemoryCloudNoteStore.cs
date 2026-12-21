using System.Collections.Concurrent;

namespace QBox.Core.Notes.Sync;

/// <summary>
/// 确定性内存云存储模拟器：支持并发竞争、丢响应、缺号、限流、207 异常、HTML 登录页与截断列表故障注入。
/// </summary>
public sealed class InMemoryCloudNoteStore : ICloudNoteStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, byte[]> _objects = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collections = new(StringComparer.Ordinal);

    public InMemoryCloudNoteStore(SyncCreateMode createMode = SyncCreateMode.IfNoneMatchStar)
    {
        CreateMode = createMode;
    }

    public SyncCreateMode CreateMode { get; set; }

    /// <summary>注入单次故障钩子：返回非空结果则直接短路返回。</summary>
    public Func<string, string, byte[]?, CloudPutResult?>? OnPutFault { get; set; }
    public Func<string, CloudGetResult?>? OnGetFault { get; set; }
    public Func<string, CloudListResult?>? OnListFault { get; set; }
    public Func<string, CloudCollectionProbeResult?>? OnProbeCollectionFault { get; set; }
    public Func<string, CloudDeleteResult?>? OnDeleteFault { get; set; }

    /// <summary>模拟“服务端已写入成功但客户端收到超时/断网”的窗口。</summary>
    public Func<string, bool>? LoseResponseAfterPut { get; set; }

    /// <summary>模拟单次目录枚举最大返回项（如坚果云 750 项截断）。</summary>
    public int MaxListEntries { get; set; } = 750;

    public int TotalRequests { get; private set; }
    public int PutRequests { get; private set; }
    public int GetRequests { get; private set; }
    public int ListRequests { get; private set; }
    public int DeleteRequests { get; private set; }
    public List<string> DeletedPaths { get; } = [];

    public bool ContainsObject(string path)
    {
        lock (_gate) return _objects.ContainsKey(Normalize(path));
    }

    public byte[]? PeekObject(string path)
    {
        lock (_gate) return _objects.TryGetValue(Normalize(path), out var bytes) ? [.. bytes] : null;
    }

    public void SeedObject(string path, byte[] bytes)
    {
        lock (_gate) _objects[Normalize(path)] = [.. bytes];
    }

    public void DeleteObjectForFaultTest(string path)
    {
        lock (_gate) _objects.Remove(Normalize(path));
    }

    public IReadOnlyList<string> AllObjectPaths()
    {
        lock (_gate) return [.. _objects.Keys.OrderBy(x => x, StringComparer.Ordinal)];
    }

    public Task<CloudGetResult> ProbeRootAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) TotalRequests++;
        var fault = OnGetFault?.Invoke(SyncProtocolConstants.RemoteRootPrefix);
        if (fault != null) return Task.FromResult(fault);
        lock (_gate)
        {
            return Task.FromResult(_collections.Contains(Normalize(SyncProtocolConstants.RemoteRootPrefix)) || _objects.Keys.Any(k => k.StartsWith(SyncProtocolConstants.RemoteRootPrefix, StringComparison.Ordinal))
                ? new CloudGetResult(CloudGetStatus.Found, 207, [])
                : new CloudGetResult(CloudGetStatus.NotFound, 404));
        }
    }

    public Task<CloudCollectionProbeResult> ProbeCollectionAsync(string remoteRelativePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = Normalize(remoteRelativePath);
        if (key.Length > 0 && !key.EndsWith('/')) key += "/";
        lock (_gate) TotalRequests++;
        var fault = OnProbeCollectionFault?.Invoke(key);
        if (fault != null) return Task.FromResult(fault);

        lock (_gate)
        {
            if (key.Length == 0)
                return Task.FromResult(new CloudCollectionProbeResult(CloudCollectionProbeStatus.ExistsCollection, 207));
            var exists = _collections.Contains(key) || _objects.Keys.Any(k => k.StartsWith(key, StringComparison.Ordinal));
            return Task.FromResult(exists
                ? new CloudCollectionProbeResult(CloudCollectionProbeStatus.ExistsCollection, 207)
                : new CloudCollectionProbeResult(CloudCollectionProbeStatus.NotFound, 404));
        }
    }

    public Task<CloudPutResult> EnsureCollectionAsync(string remoteRelativePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = Normalize(remoteRelativePath);
        lock (_gate)
        {
            TotalRequests++;
            _collections.Add(key);
        }
        return Task.FromResult(new CloudPutResult(CloudPutStatus.Created, 201));
    }

    public Task<CloudPutResult> PutImmutableAsync(string remoteRelativePath, byte[] bytes, string contentType, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = Normalize(remoteRelativePath);
        lock (_gate) { TotalRequests++; PutRequests++; }

        var fault = OnPutFault?.Invoke("PUT", key, bytes);
        if (fault != null) return Task.FromResult(fault);

        CloudPutResult result;
        lock (_gate)
        {
            if (_objects.TryGetValue(key, out var existing))
            {
                if (existing.AsSpan().SequenceEqual(bytes))
                    result = new CloudPutResult(CloudPutStatus.AlreadyExistedMatch, 412, SyncCanonical.ComputeSha256Hex(existing));
                else
                    result = new CloudPutResult(CloudPutStatus.ConflictDifferent, 412, SyncCanonical.ComputeSha256Hex(existing), ErrorMessage: "目标对象已存在且字节不同");
            }
            else
            {
                _objects[key] = [.. bytes];
                result = new CloudPutResult(CloudPutStatus.Created, 201, SyncCanonical.ComputeSha256Hex(bytes));
            }
        }

        if (result.Status == CloudPutStatus.Created && LoseResponseAfterPut?.Invoke(key) == true)
            return Task.FromResult(new CloudPutResult(CloudPutStatus.NetworkError, 0, ErrorMessage: "模拟提交成功后响应丢失"));

        return Task.FromResult(result);
    }

    public Task<CloudGetResult> GetAsync(string remoteRelativePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = Normalize(remoteRelativePath);
        lock (_gate) { TotalRequests++; GetRequests++; }

        var fault = OnGetFault?.Invoke(key);
        if (fault != null) return Task.FromResult(fault);

        lock (_gate)
        {
            if (!_objects.TryGetValue(key, out var data))
                return Task.FromResult(new CloudGetResult(CloudGetStatus.NotFound, 404));
            return Task.FromResult(new CloudGetResult(CloudGetStatus.Found, 200, [.. data], SyncCanonical.ComputeSha256Hex(data)));
        }
    }

    public Task<CloudListResult> ListDirectoryAsync(string remoteRelativePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var prefix = Normalize(remoteRelativePath);
        if (!prefix.EndsWith('/')) prefix += "/";
        lock (_gate) { TotalRequests++; ListRequests++; }

        var fault = OnListFault?.Invoke(prefix);
        if (fault != null) return Task.FromResult(fault);

        lock (_gate)
        {
            var children = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var key in _objects.Keys)
            {
                if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var rest = key[prefix.Length..];
                var slash = rest.IndexOf('/');
                children.Add(slash >= 0 ? rest[..slash] : rest);
            }
            var list = children.Take(MaxListEntries).ToArray();
            var truncated = children.Count > MaxListEntries;
            return Task.FromResult(new CloudListResult(true, 207, list, truncated));
        }
    }

    public Task<CloudDeleteResult> DeleteAsync(string remoteRelativePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = Normalize(remoteRelativePath);
        if (string.IsNullOrWhiteSpace(key) || key.EndsWith('/') || key.Contains('*') || key.Contains(".."))
            return Task.FromResult(new CloudDeleteResult(CloudDeleteStatus.ConflictOrError, 400, ErrorMessage: "拒绝删除目录或非法路径"));

        lock (_gate) { TotalRequests++; DeleteRequests++; }
        var fault = OnDeleteFault?.Invoke(key);
        if (fault != null) return Task.FromResult(fault);

        lock (_gate)
        {
            if (!_objects.Remove(key))
                return Task.FromResult(new CloudDeleteResult(CloudDeleteStatus.NotFound, 404));
            DeletedPaths.Add(key);
            return Task.FromResult(new CloudDeleteResult(CloudDeleteStatus.Deleted, 204));
        }
    }

    private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');
}
