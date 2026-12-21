using System.Text.Json;
using QBox.Core.Notes.Sync;

namespace QBox.Notes.Storage;

public sealed partial class SqliteSyncEngine
{
    private CloudLayout? _layout;

    // 切换只有一次。条件创建和逐件读回使中断后的重试可以复用已写入的对象。
    private async Task<bool> EnsureLayoutAsync(ICloudNoteStore cloud, string vault, string genesis, CancellationToken ct)
    {
        if (_layout != null) return true;
        var layout = await CloudLayout.ReadAsync(cloud, vault, ct);
        if (layout == null && RequireUpgradeConfirmation) return false;
        layout ??= await ConvertLegacyAsync(cloud, vault, genesis, ct);
        if (layout.Replacements.Count != 0)
        {
            var done = await cloud.GetAsync(layout.CleanPath, ct);
            var stamp = System.Text.Encoding.UTF8.GetBytes(layout.TailHash);
            if (done.Status == CloudGetStatus.NotFound)
            {
                // 清理只取已核验映射中的旧包和旧图，不能对目录做差集删除。
                foreach (var hash in layout.Replacements.Keys)
                    await DeleteVerifiedAsync(cloud, PackPath(vault, hash), ct);
                foreach (var hash in layout.LegacyAssets)
                    await DeleteVerifiedAsync(cloud, BlobPath(vault, hash), ct);
                await WriteCheckedAsync(cloud, layout.CleanPath, stamp, ct);
            }
            else if (done.Status != CloudGetStatus.Found || !stamp.AsSpan().SequenceEqual(done.Content))
                throw new IOException("无法核实旧库清理状态，请重试");
        }
        _layout = layout;
        return true;
    }

    private async Task<CloudLayout> ConvertLegacyAsync(ICloudNoteStore cloud, string vault, string genesis, CancellationToken ct)
    {
        var packs = new Dictionary<string, SyncPack>();
        var previous = genesis;
        long seq = 1;
        var checkpoint = _library.GetCheckpoint();
        for (;; seq++)
        {
            var get = await CloudLayout.ReadOptionalAsync(cloud, SyncCanonical.BuildCommitRemotePath(vault, seq), ct);
            if (get.Status == CloudGetStatus.NotFound)
            {
                var gap = await CheckForSequenceGapAsync(cloud, vault, seq, ct);
                if (gap != null) throw new InvalidDataException(gap.Message);
                break;
            }
            if (get.Status != CloudGetStatus.Found || get.Content == null)
                throw new IOException($"无法读取旧提交 #{seq}（{get.Status}）");
            if (CloudLayout.IsBarrier(get.Content)) break;
            var commit = JsonSerializer.Deserialize<SyncCommit>(get.Content, SyncCanonical.JsonOptions);
            if (commit == null || commit.Seq != seq || commit.VaultId != vault || commit.PrevCommitHash != previous ||
                SyncCanonical.ComputeBatchDigest(commit.Packs) != commit.BatchDigest)
                throw new InvalidDataException($"旧提交 #{seq} 链校验失败，未删除原文件");
            previous = SyncCanonical.ComputeSha256Hex(get.Content);
            if (seq == checkpoint.VerifiedCursorSeq && previous != checkpoint.VerifiedLastHash)
                throw new InvalidDataException("旧云库与本机已核验的提交不一致");
            foreach (var reference in commit.Packs)
            {
                if (packs.ContainsKey(reference.Sha256)) continue;
                var data = await ReadCheckedAsync(cloud, PackPath(vault, reference.Sha256), reference.Sha256, reference.ByteLength, ct);
                var pack = JsonSerializer.Deserialize<SyncPack>(data, SyncCanonical.JsonOptions);
                if (pack == null || pack.VaultId != vault || pack.Revisions.Length != reference.RevisionCount ||
                    pack.Revisions.Any(r => r.VaultId != vault))
                    throw new InvalidDataException("旧修订包归属或条数异常，未删除原文件");
                packs.Add(reference.Sha256, pack);
            }
        }
        if (checkpoint.VerifiedCursorSeq >= seq)
            throw new InvalidDataException("旧云库末尾提交缺失，已停止迁移");

        // 仅整条历史明确以 Remove 结束时跳过正文。普通回收站和并发分支仍保留原图。
        var removed = TerminalRemovals(packs.Values.SelectMany(p => p.Revisions));
        var replacements = new Dictionary<string, SyncPackRef>();
        var assets = new HashSet<string>();
        var copied = new HashSet<string>();
        foreach (var (hash, pack) in packs)
        {
            if (!pack.Revisions.Any(r => r.Card != null)) continue;
            var entries = new List<SyncRevision>();
            foreach (var rev in pack.Revisions)
            {
                if (rev.Card == null) { entries.Add(rev); continue; }
                if (rev.EntityType != SyncEntityType.Card ||
                    SyncCanonical.ComputePayloadHash(rev.Kind, rev.EntityType, rev.Card, rev.PinTag) != rev.PayloadHash)
                    throw new InvalidDataException("旧卡片内容校验失败，保留原件");
                var keep = rev.Kind != SyncRevisionKind.Remove && !removed.Contains(rev.EntityId);
                foreach (var a in rev.Card.AssetRefs)
                {
                    var sha = a.Sha256.ToLowerInvariant();
                    assets.Add(sha);
                    var target = CardAssetPath(vault, rev.EntityId, sha);
                    if (!keep || !copied.Add(target)) continue;
                    var bytes = await ReadCheckedAsync(cloud, BlobPath(vault, sha), sha, a.ByteLength, ct);
                    await WriteCheckedAsync(cloud, target, bytes, ct, "application/octet-stream");
                }
                if (keep)
                    await WriteCheckedAsync(cloud, CardRevPath(vault, rev.EntityId, rev.RevisionId),
                        JsonSerializer.SerializeToUtf8Bytes(rev, SyncCanonical.JsonOptions), ct);
                entries.Add(CloudLayout.NormalizeRemoval(rev) with { Card = null });
            }
            var bytesV2 = JsonSerializer.SerializeToUtf8Bytes(pack with { Revisions = [.. entries] }, SyncCanonical.JsonOptions);
            var shaV2 = SyncCanonical.ComputeSha256Hex(bytesV2);
            await WriteCheckedAsync(cloud, PackPath(vault, shaV2), bytesV2, ct);
            replacements.Add(hash, new(shaV2, bytesV2.Length, entries.Count));
        }

        // 若期间有旧客户端抢先提交，槽位冲突会中止本次切换，下一轮从新尾部重算。
        var layout = new CloudLayout(vault, seq - 1, previous, replacements, [.. assets.Order(StringComparer.Ordinal)]);
        var marker = JsonSerializer.SerializeToUtf8Bytes(layout, SyncCanonical.JsonOptions);
        await WriteCheckedAsync(cloud, layout.BarrierPath, marker, ct);
        await WriteCheckedAsync(cloud, layout.ReadyPath, marker, ct);
        return layout;
    }

    private static HashSet<string> TerminalRemovals(IEnumerable<SyncRevision> revisions)
    {
        var result = new HashSet<string>();
        foreach (var group in revisions.Where(r => r.EntityType == SyncEntityType.Card).GroupBy(r => r.EntityId))
        {
            var parents = group.SelectMany(r => r.ParentIds).ToHashSet();
            var heads = group.Where(r => !parents.Contains(r.RevisionId)).DistinctBy(r => r.RevisionId).ToArray();
            if (heads.Length == 1 && heads[0].Kind == SyncRevisionKind.Remove) result.Add(group.Key);
        }
        return result;
    }

    private static async Task<byte[]> ReadCheckedAsync(ICloudNoteStore cloud, string path, string hash, long length, CancellationToken ct)
    {
        var get = await cloud.GetAsync(path, ct);
        if (get.Status != CloudGetStatus.Found || get.Content == null || get.Content.Length != length ||
            !SyncCanonical.VerifySha256(get.Content, hash))
            throw new InvalidDataException($"迁移文件缺失或校验失败（{get.Status}），未完成切换");
        return get.Content;
    }

    private static async Task WriteCheckedAsync(ICloudNoteStore cloud, string path, byte[] bytes, CancellationToken ct,
        string type = "application/json")
    {
        // 中断重试时已有的同字节对象无需再次上传或重复创建父目录。
        var existing = await CloudLayout.ReadOptionalAsync(cloud, path, ct);
        if (existing.Status == CloudGetStatus.Found && bytes.AsSpan().SequenceEqual(existing.Content)) return;
        if (existing.Status != CloudGetStatus.NotFound && existing.HttpStatusCode != 409)
            throw new IOException($"迁移目标已有不同内容或暂不可读（{existing.Status}），保留原件");
        var put = await cloud.PutImmutableAsync(path, bytes, type, ct);
        if (put.Status is not (CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch or CloudPutStatus.NetworkError))
            throw new IOException($"迁移写入未完成（{put.Status}），请稍后重试");
        await ReadCheckedAsync(cloud, path, SyncCanonical.ComputeSha256Hex(bytes), bytes.Length, ct);
    }

    private static async Task DeleteVerifiedAsync(ICloudNoteStore cloud, string path, CancellationToken ct)
    {
        var result = await cloud.DeleteAsync(path, ct);
        if (result.Status is not (CloudDeleteStatus.Deleted or CloudDeleteStatus.NotFound) ||
            (await cloud.GetAsync(path, ct)).Status != CloudGetStatus.NotFound)
            throw new IOException("已切换到新版，旧文件待清理，请重试同步");
    }
}
