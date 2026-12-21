namespace QBox.Core.Notes.Sync;

/// <summary>
/// 速记云端不可变对象存储契约（WebDAV 坚果云实现与确定性模拟实现共用）。
/// </summary>
public interface ICloudNoteStore
{
    /// <summary>当前使用的原子只创建模式。</summary>
    SyncCreateMode CreateMode { get; }

    /// <summary>只读检查根路径访问权限与存在状态。</summary>
    Task<CloudGetResult> ProbeRootAsync(CancellationToken cancellationToken);

    /// <summary>只读探测固定白名单中的祖先集合是否存在且为目录（Depth 0，禁止越界）。</summary>
    Task<CloudCollectionProbeResult> ProbeCollectionAsync(string remoteRelativePath, CancellationToken cancellationToken) =>
        Task.FromResult(new CloudCollectionProbeResult(CloudCollectionProbeStatus.ExistsCollection, 207));

    /// <summary>确保远端前缀目录存在（仅在用户确认启用后调用）。</summary>
    Task<CloudPutResult> EnsureCollectionAsync(string remoteRelativePath, CancellationToken cancellationToken);

    /// <summary>原子只创建不可变对象：已存在且同字节返回 AlreadyExistedMatch，不同字节返回 ConflictDifferent。</summary>
    Task<CloudPutResult> PutImmutableAsync(string remoteRelativePath, byte[] bytes, string contentType, CancellationToken cancellationToken);

    /// <summary>读取指定确定地址的对象字节。</summary>
    Task<CloudGetResult> GetAsync(string remoteRelativePath, CancellationToken cancellationToken);

    /// <summary>列举目录直接子项（仅用于异常探测与截断检查，严禁作为删除依据）。</summary>
    Task<CloudListResult> ListDirectoryAsync(string remoteRelativePath, CancellationToken cancellationToken);

    /// <summary>物理删除单个已确认归属的云端文件对象（禁止目录、通配符或任意 URL）。</summary>
    Task<CloudDeleteResult> DeleteAsync(string remoteRelativePath, CancellationToken cancellationToken) =>
        Task.FromResult(new CloudDeleteResult(CloudDeleteStatus.ServerError, 501, ErrorMessage: "当前存储实现未启用单对象删除"));
}

/// <summary>
/// 远端单对象物理删除状态。
/// </summary>
public enum CloudDeleteStatus
{
    Deleted,
    NotFound,
    AuthError,
    RateLimited,
    NetworkError,
    ConflictOrError,
    ServerError
}

public sealed record CloudDeleteResult(
    CloudDeleteStatus Status,
    int HttpStatusCode,
    DateTimeOffset? RetryAfter = null,
    string? ErrorMessage = null);
