using System.Text.Json;

namespace QBox.Core.Notes.Sync;

/// <summary>旧提交字节及其序号保持不变，只替换含正文的包引用。新提交从同一序号继续。</summary>
public sealed record CloudLayout(string VaultId, long LegacyTail, string TailHash,
    Dictionary<string, SyncPackRef> Replacements, string[] LegacyAssets)
{
    public string CommitPath(long seq)
    {
        var path = SyncCanonical.BuildCommitRemotePath(VaultId, seq);
        return seq <= LegacyTail ? path : path.Replace("/commits/", "/v2/commits/", StringComparison.Ordinal);
    }

    public SyncPackRef Resolve(SyncPackRef original) => Replacements.GetValueOrDefault(original.Sha256, original);
    public string BarrierPath => SyncCanonical.BuildCommitRemotePath(VaultId, LegacyTail + 1);
    public string ReadyPath => SyncCanonical.BuildV2ReadyRemotePath(VaultId);
    public string CleanPath => $"{SyncProtocolConstants.RemoteRootPrefix}{VaultId}/v2/clean.json";

    // 切换记录占据旧客户端下一个提交槽。缺少 Seq，旧客户端不能把它当作正常提交继续写。
    public static bool IsBarrier(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.TryGetProperty("legacyTail", out _);
    }

    // 坚果云在父目录未建立时可能返回 409。仅在父目录明确不存在时按缺失处理。
    public static async Task<CloudGetResult> ReadOptionalAsync(ICloudNoteStore cloud, string path, CancellationToken ct)
    {
        var get = await cloud.GetAsync(path, ct).ConfigureAwait(false);
        if (get.HttpStatusCode == 409)
        {
            var parent = await cloud.ListDirectoryAsync(path[..(path.LastIndexOf('/') + 1)], ct).ConfigureAwait(false);
            if (parent.HttpStatusCode == 404) return new CloudGetResult(CloudGetStatus.NotFound, 404);
        }
        return get;
    }

    public static async Task<CloudLayout?> ReadAsync(ICloudNoteStore cloud, string vaultId, CancellationToken ct)
    {
        var ready = await ReadOptionalAsync(cloud, SyncCanonical.BuildV2ReadyRemotePath(vaultId), ct).ConfigureAwait(false);
        if (ready.Status == CloudGetStatus.NotFound) return null;
        if (ready.Status != CloudGetStatus.Found || ready.Content == null)
            throw new IOException($"无法读取云库布局（{ready.Status}）");
        var layout = JsonSerializer.Deserialize<CloudLayout>(ready.Content, SyncCanonical.JsonOptions);
        if (layout == null || layout.VaultId != vaultId || layout.LegacyTail < 0 ||
            layout.Replacements == null || layout.LegacyAssets == null)
            throw new InvalidDataException("云库切换记录不完整或归属不符");
        var barrier = await cloud.GetAsync(layout.BarrierPath, ct).ConfigureAwait(false);
        if (barrier.Status != CloudGetStatus.Found || barrier.Content == null ||
            !ready.Content.AsSpan().SequenceEqual(barrier.Content))
            throw new InvalidDataException("云库切换记录与旧提交槽不一致");
        return layout;
    }

    // 旧版 Remove 携带整卡，迁移时本地和云端必须计算同一个无正文标记摘要。
    public static SyncRevision NormalizeRemoval(SyncRevision rev) =>
        rev is { EntityType: SyncEntityType.Card, Kind: SyncRevisionKind.Remove, Card: not null }
            ? rev with { Card = null, PayloadHash = SyncCanonical.ComputePayloadHash(rev.Kind, rev.EntityType, null, null) }
            : rev;

    public static bool MatchesPointer(SyncRevision pointer, SyncRevision? full) =>
        full?.Card != null && full.VaultId == pointer.VaultId && full.EntityId == pointer.EntityId &&
        full.RevisionId == pointer.RevisionId && full.Kind == pointer.Kind && full.EntityType == pointer.EntityType &&
        full.PayloadHash == pointer.PayloadHash &&
        SyncCanonical.ComputePayloadHash(full.Kind, full.EntityType, full.Card, full.PinTag) == pointer.PayloadHash;
}
