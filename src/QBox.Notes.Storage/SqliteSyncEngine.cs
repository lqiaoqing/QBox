using System.Text.Json;
using QBox.Core.Notes.Sync;

namespace QBox.Notes.Storage;

/// <summary>
/// QBox 2.1.4 第三阶段：基于 SqliteNoteLibrary 与 ICloudNoteStore 的最小可靠双向同步执行器。
/// 不依赖 NotesStore 或旧 JSON 队列；统一返回结构化 SyncResult，仅 Verified 推进最后成功时间。
/// </summary>
public sealed class SqliteSyncEngine
{
    private readonly SqliteNoteLibrary _library;
    private readonly SemaphoreSlim _roundGate = new(1, 1);

    public SqliteSyncEngine(SqliteNoteLibrary library)
    {
        _library = library ?? throw new ArgumentNullException(nameof(library));
    }

    private static string VaultManifestPath => SyncProtocolConstants.RemoteRootPrefix + SyncProtocolConstants.VaultManifestFileName;
    private static string CommitPath(long seq) => $"{SyncProtocolConstants.RemoteRootPrefix}commits/{(seq - 1) / SyncProtocolConstants.CommitsPerBucket:D6}/{seq:D6}.json";
    private static string PackPath(string sha) => $"{SyncProtocolConstants.RemoteRootPrefix}packs/{sha[..2]}/{sha[2..4]}/{sha}.json";
    private static string BlobPath(string sha, string ext)
    {
        var cleanExt = string.IsNullOrWhiteSpace(ext) ? ".png" : (ext.StartsWith('.') ? ext.ToLowerInvariant() : "." + ext.ToLowerInvariant());
        return $"{SyncProtocolConstants.RemoteRootPrefix}assets/{sha[..2]}/{sha[2..4]}/{sha}{cleanExt}";
    }

    /// <summary>
    /// 执行一轮“先核验 → 先拉后推 → 尾部复核”双向同步；同一库同一时刻只允许一轮执行。
    /// </summary>
    public async Task<SyncResult> RunRoundAsync(
        ICloudNoteStore cloud,
        string account,
        bool allowCreateVault = false,
        int maxPushRetries = 3,
        CancellationToken cancellationToken = default)
    {
        if (!await _roundGate.WaitAsync(0, cancellationToken))
            return new(SyncResultKind.Checking, "同步正在进行中，已合并本次请求");

        try
        {
            var identity = _library.Identity;
            var expectedFp = SyncCanonical.ComputeAccountFingerprint(account);
            if (!string.Equals(identity.AccountFingerprint, expectedFp, StringComparison.Ordinal))
                return new(SyncResultKind.Unauthorized, "当前账号与本地资料库归属不匹配，已阻止同步", ErrorCode: "ACCOUNT_MISMATCH");

            // 1. 只读核对根与 vault.json，严格区分新库、401/403/409 及其他异常。
            var vaultCheck = await EnsureOrVerifyVaultAsync(cloud, identity.VaultId, allowCreateVault, cancellationToken);
            if (vaultCheck != null) return vaultCheck;

            // 2. 先拉取并连续校验远端提交链（缺号、回滚、缺包、缺图、摘要篡改一律阻断并冻结成功时间）。
            var pullResult = await PullAndVerifyAsync(cloud, identity, cancellationToken);
            if (pullResult != null) return pullResult;

            // 3. 若当前存在未解决冲突或完整性问题，绝不发布覆盖，直接返回对应状态。
            var openIssues = _library.GetOpenIntegrityIssues();
            if (openIssues.Length > 0)
                return new(SyncResultKind.IntegrityBlocked, $"存在 {openIssues.Length} 项完整性异常，已暂停上传", _library.GetCheckpoint().VerifiedCursorSeq, _library.GetPendingOutbox().Length, _library.GetOpenConflicts().Length, "INTEGRITY_OPEN");

            var openConflicts = _library.GetOpenConflicts();
            if (openConflicts.Length > 0)
                return new(SyncResultKind.NeedsReview, $"存在 {openConflicts.Length} 处并发冲突待确认，未发布覆盖", _library.GetCheckpoint().VerifiedCursorSeq, _library.GetPendingOutbox().Length, openConflicts.Length);

            // 4. 推送本机待发队列（先图 → 后 4 MiB 分包 → 最后条件只创建提交；竞争失败时先拉再重试）。
            var pushResult = await PushPendingWithRetryAsync(cloud, identity, maxPushRetries, cancellationToken);
            if (pushResult != null) return pushResult;

            // 5. 最终复核 Verified 门禁：队列空 + 无冲突 + 无开放完整性问题。
            var finalOutbox = _library.GetPendingOutbox().Length;
            var finalConflicts = _library.GetOpenConflicts().Length;
            var finalIssues = _library.GetOpenIntegrityIssues().Length;
            var cp = _library.GetCheckpoint();
            if (finalIssues > 0)
                return new(SyncResultKind.IntegrityBlocked, "复核发现完整性异常，未更新同步成功时间", cp.VerifiedCursorSeq, finalOutbox, finalConflicts);
            if (finalConflicts > 0)
                return new(SyncResultKind.NeedsReview, $"存在 {finalConflicts} 处冲突待确认", cp.VerifiedCursorSeq, finalOutbox, finalConflicts);
            if (finalOutbox > 0)
                return new(SyncResultKind.Pending, $"尚有 {finalOutbox} 条待上传", cp.VerifiedCursorSeq, finalOutbox, finalConflicts);

            _library.TouchVerifiedTimestamp();
            return new(SyncResultKind.Verified, "本轮同步已完整核验", cp.VerifiedCursorSeq, 0, 0);
        }
        catch (OperationCanceledException)
        {
            return new(SyncResultKind.Paused, "同步已取消，本机数据与待发队列已保留", _library.GetCheckpoint().VerifiedCursorSeq, _library.GetPendingOutbox().Length);
        }
        finally
        {
            _roundGate.Release();
        }
    }

    private async Task<SyncResult?> EnsureOrVerifyVaultAsync(ICloudNoteStore cloud, string vaultId, bool allowCreateVault, CancellationToken ct)
    {
        var probe = await cloud.ProbeRootAsync(ct);
        if (probe.Status == CloudGetStatus.AuthError)
            return new(SyncResultKind.Unauthorized, "云端授权失败（401/403），请重新授权", ErrorCode: $"HTTP_{probe.HttpStatusCode}");
        if (probe.Status == CloudGetStatus.RateLimited)
            return new(SyncResultKind.RateLimited, "云端限流，已保留待发队列", RetryAt: probe.RetryAfter);
        if (probe.Status == CloudGetStatus.NetworkError)
            return new(SyncResultKind.Offline, "网络不可达，仅保存在本机");
        if (probe.Status is CloudGetStatus.InvalidResponse or CloudGetStatus.ServerError)
            return new(SyncResultKind.Failed, $"云端探测异常（HTTP {probe.HttpStatusCode}），未视为空库", ErrorCode: $"HTTP_{probe.HttpStatusCode}");

        var manifestGet = await cloud.GetAsync(VaultManifestPath, ct);
        if (manifestGet.Status == CloudGetStatus.AuthError)
            return new(SyncResultKind.Unauthorized, "读取 vault.json 授权失败", ErrorCode: $"HTTP_{manifestGet.HttpStatusCode}");
        if (manifestGet.Status == CloudGetStatus.RateLimited)
            return new(SyncResultKind.RateLimited, "读取 vault.json 被限流", RetryAt: manifestGet.RetryAfter);
        if (manifestGet.Status == CloudGetStatus.NetworkError)
            return new(SyncResultKind.Offline, "网络不可达，无法核对云库");
        if (manifestGet.Status is CloudGetStatus.InvalidResponse or CloudGetStatus.ServerError)
            return new(SyncResultKind.Failed, $"读取 vault.json 异常（HTTP {manifestGet.HttpStatusCode}）", ErrorCode: $"HTTP_{manifestGet.HttpStatusCode}");

        if (manifestGet.Status == CloudGetStatus.NotFound)
        {
            if (!allowCreateVault)
                return new(SyncResultKind.Detached, "云端尚未创建同步库，未自动上传", ErrorCode: "VAULT_MISSING");

            await cloud.EnsureCollectionAsync(SyncProtocolConstants.RemoteRootPrefix, ct);
            await cloud.EnsureCollectionAsync(SyncProtocolConstants.RemoteRootPrefix + "commits/", ct);
            await cloud.EnsureCollectionAsync(SyncProtocolConstants.RemoteRootPrefix + "packs/", ct);
            await cloud.EnsureCollectionAsync(SyncProtocolConstants.RemoteRootPrefix + "assets/", ct);

            var manifest = new VaultManifest(SyncProtocolConstants.SchemaVersion, vaultId, cloud.CreateMode, DateTimeOffset.UtcNow);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, SyncCanonical.JsonOptions);
            var put = await cloud.PutImmutableAsync(VaultManifestPath, bytes, "application/json", ct);
            if (put.Status == CloudPutStatus.AuthError)
                return new(SyncResultKind.Unauthorized, "创建 vault.json 授权失败");
            if (put.Status == CloudPutStatus.RateLimited)
                return new(SyncResultKind.RateLimited, "创建 vault.json 被限流", RetryAt: put.RetryAfter);
            if (put.Status == CloudPutStatus.ConflictDifferent)
                return new(SyncResultKind.IntegrityBlocked, "远端已存在不同 vault.json，已阻止覆盖", ErrorCode: "VAULT_CONFLICT");
            if (put.Status is not (CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch))
                return new(SyncResultKind.Failed, $"创建 vault.json 失败（{put.Status}）", ErrorCode: $"HTTP_{put.HttpStatusCode}");
            return null;
        }

        var remoteManifest = JsonSerializer.Deserialize<VaultManifest>(manifestGet.Content!, SyncCanonical.JsonOptions);
        if (remoteManifest == null || !string.Equals(remoteManifest.VaultId, vaultId, StringComparison.Ordinal))
            return new(SyncResultKind.IntegrityBlocked, "云端 vault.json 标识不匹配，已阻止读写", ErrorCode: "VAULT_MISMATCH");
        return null;
    }

    private async Task<SyncResult?> PullAndVerifyAsync(ICloudNoteStore cloud, NoteLibraryIdentity identity, CancellationToken ct)
    {
        var cp = _library.GetCheckpoint();
        var nextSeq = cp.VerifiedCursorSeq + 1;
        var prevHash = cp.VerifiedLastHash;

        // 尾部锚点复核：确认上次已认可的尾部提交仍在云端且摘要未变。
        if (cp.VerifiedCursorSeq > 0)
        {
            var tailGet = await cloud.GetAsync(CommitPath(cp.VerifiedCursorSeq), ct);
            if (tailGet.Status == CloudGetStatus.NotFound)
            {
                _library.RecordIntegrityIssue(new($"tail-missing-{cp.VerifiedCursorSeq}", DateTimeOffset.UtcNow, "tail-commit-missing", $"远端尾部提交 {cp.VerifiedCursorSeq} 缺失", cp.VerifiedCursorSeq, false));
                return new(SyncResultKind.IntegrityBlocked, $"云端尾部提交 #{cp.VerifiedCursorSeq} 缺失，已暂停上传", cp.VerifiedCursorSeq, ErrorCode: "TAIL_MISSING");
            }
            if (tailGet.Status == CloudGetStatus.NetworkError)
                return new(SyncResultKind.Offline, "网络不可达，保留待发队列", cp.VerifiedCursorSeq);
            if (tailGet.Status == CloudGetStatus.RateLimited)
                return new(SyncResultKind.RateLimited, "云端限流", cp.VerifiedCursorSeq, RetryAt: tailGet.RetryAfter);
            if (tailGet.Status == CloudGetStatus.AuthError)
                return new(SyncResultKind.Unauthorized, "云端授权失效", cp.VerifiedCursorSeq);
            if (tailGet.Status != CloudGetStatus.Found || tailGet.Content == null)
                return new(SyncResultKind.Failed, $"尾部提交校验异常（HTTP {tailGet.HttpStatusCode}）", cp.VerifiedCursorSeq);
            if (!SyncCanonical.VerifySha256(tailGet.Content, prevHash))
            {
                _library.RecordIntegrityIssue(new($"tail-tampered-{cp.VerifiedCursorSeq}", DateTimeOffset.UtcNow, "tail-commit-tampered", $"远端尾部提交 {cp.VerifiedCursorSeq} 摘要不符", cp.VerifiedCursorSeq, false));
                return new(SyncResultKind.IntegrityBlocked, $"云端尾部提交 #{cp.VerifiedCursorSeq} 摘要被篡改", cp.VerifiedCursorSeq, ErrorCode: "TAIL_TAMPERED");
            }
        }

        // 连续拉取新提交。
        while (true)
        {
            var get = await cloud.GetAsync(CommitPath(nextSeq), ct);
            if (get.Status == CloudGetStatus.NotFound)
                break; // 已到达当前可见尾部。
            if (get.Status == CloudGetStatus.NetworkError)
                return new(SyncResultKind.Offline, "拉取中断（网络不可达）", _library.GetCheckpoint().VerifiedCursorSeq);
            if (get.Status == CloudGetStatus.RateLimited)
                return new(SyncResultKind.RateLimited, "拉取被限流", _library.GetCheckpoint().VerifiedCursorSeq, RetryAt: get.RetryAfter);
            if (get.Status == CloudGetStatus.AuthError)
                return new(SyncResultKind.Unauthorized, "拉取授权失效", _library.GetCheckpoint().VerifiedCursorSeq);
            if (get.Status != CloudGetStatus.Found || get.Content == null)
                return new(SyncResultKind.Failed, $"读取提交 #{nextSeq} 失败（HTTP {get.HttpStatusCode}）", _library.GetCheckpoint().VerifiedCursorSeq);

            SyncCommit? commit;
            try { commit = JsonSerializer.Deserialize<SyncCommit>(get.Content, SyncCanonical.JsonOptions); }
            catch { commit = null; }
            if (commit == null || commit.Seq != nextSeq || !string.Equals(commit.VaultId, identity.VaultId, StringComparison.Ordinal))
            {
                _library.RecordIntegrityIssue(new($"commit-bad-{nextSeq}", DateTimeOffset.UtcNow, "commit-invalid", $"提交 #{nextSeq} 格式或 vaultId 无效", nextSeq, false));
                return new(SyncResultKind.IntegrityBlocked, $"提交 #{nextSeq} 内容无效", _library.GetCheckpoint().VerifiedCursorSeq, ErrorCode: "COMMIT_INVALID");
            }
            if (!string.Equals(commit.PrevCommitHash, prevHash, StringComparison.OrdinalIgnoreCase))
            {
                _library.RecordIntegrityIssue(new($"chain-break-{nextSeq}", DateTimeOffset.UtcNow, "commit-chain-broken", $"提交 #{nextSeq} 前驱哈希断链", nextSeq, false));
                return new(SyncResultKind.IntegrityBlocked, $"提交 #{nextSeq} 哈希链断裂", _library.GetCheckpoint().VerifiedCursorSeq, ErrorCode: "CHAIN_BROKEN");
            }

            // 下载并逐包校验 revisions + 引用的图片 BLOB。
            var allRevs = new List<SyncRevision>();
            var verifiedBlobs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var pRef in commit.Packs)
            {
                var pGet = await cloud.GetAsync(PackPath(pRef.Sha256), ct);
                if (pGet.Status != CloudGetStatus.Found || pGet.Content == null || pGet.Content.Length != pRef.ByteLength || !SyncCanonical.VerifySha256(pGet.Content, pRef.Sha256))
                {
                    _library.RecordIntegrityIssue(new($"pack-bad-{nextSeq}-{pRef.Sha256[..8]}", DateTimeOffset.UtcNow, "pack-missing-or-corrupt", $"提交 #{nextSeq} 引用的修订包缺失或损坏", nextSeq, false));
                    return new(SyncResultKind.IntegrityBlocked, $"提交 #{nextSeq} 修订包缺失或校验失败", _library.GetCheckpoint().VerifiedCursorSeq, ErrorCode: "PACK_INVALID");
                }
                var pack = JsonSerializer.Deserialize<SyncPack>(pGet.Content, SyncCanonical.JsonOptions);
                if (pack == null || !string.Equals(pack.VaultId, identity.VaultId, StringComparison.Ordinal))
                {
                    _library.RecordIntegrityIssue(new($"pack-parse-{nextSeq}", DateTimeOffset.UtcNow, "pack-invalid", $"提交 #{nextSeq} 修订包无法解析或归属不符", nextSeq, false));
                    return new(SyncResultKind.IntegrityBlocked, $"提交 #{nextSeq} 修订包归属不符", _library.GetCheckpoint().VerifiedCursorSeq, ErrorCode: "PACK_MISMATCH");
                }

                foreach (var rev in pack.Revisions)
                {
                    if (rev.Card?.AssetRefs != null)
                    {
                        foreach (var a in rev.Card.AssetRefs)
                        {
                            var sha = a.Sha256.ToLowerInvariant();
                            if (verifiedBlobs.ContainsKey(sha)) continue;
                            var local = _library.GetVerifiedBlob(sha);
                            if (local != null && local.Length == a.ByteLength)
                            {
                                verifiedBlobs[sha] = local;
                                continue;
                            }
                            var aGet = await cloud.GetAsync(BlobPath(sha, a.Extension), ct);
                            if (aGet.Status != CloudGetStatus.Found || aGet.Content == null || aGet.Content.Length != a.ByteLength || !SyncCanonical.VerifySha256(aGet.Content, sha))
                            {
                                _library.RecordIntegrityIssue(new($"blob-bad-{nextSeq}-{sha[..8]}", DateTimeOffset.UtcNow, "blob-missing-or-corrupt", $"提交 #{nextSeq} 引用的图片缺失或损坏", nextSeq, false));
                                return new(SyncResultKind.IntegrityBlocked, $"提交 #{nextSeq} 图片缺失或校验失败", _library.GetCheckpoint().VerifiedCursorSeq, ErrorCode: "BLOB_INVALID");
                            }
                            verifiedBlobs[sha] = aGet.Content;
                        }
                    }
                    allRevs.Add(rev);
                }
            }

            _library.ApplyRemoteBatch(identity.VaultId, identity.AccountFingerprint, commit, allRevs, verifiedBlobs);
            prevHash = SyncCanonical.ComputeSha256Hex(get.Content);
            nextSeq++;
        }

        return null;
    }

    private async Task<SyncResult?> PushPendingWithRetryAsync(ICloudNoteStore cloud, NoteLibraryIdentity identity, int maxRetries, CancellationToken ct)
    {
        for (var attempt = 0; attempt < Math.Max(1, maxRetries); attempt++)
        {
            var batch = _library.ReadPendingBatch();
            if (batch.Revisions.Length == 0) return null;

            // 1. 先上传全部未去重的图片 BLOB。
            foreach (var rev in batch.Revisions)
            {
                if (rev.Card?.AssetRefs == null) continue;
                foreach (var a in rev.Card.AssetRefs)
                {
                    var sha = a.Sha256.ToLowerInvariant();
                    var bytes = batch.RequiredBlobs[sha];
                    var put = await cloud.PutImmutableAsync(BlobPath(sha, a.Extension), bytes, "application/octet-stream", ct);
                    var err = CheckPutError(put, "图片");
                    if (err != null) return err;
                }
            }

            // 2. 将待发修订按 4 MiB 分包并上传。
            var packRefs = new List<SyncPackRef>();
            var chunk = new List<SyncRevision>();
            foreach (var rev in batch.Revisions)
            {
                chunk.Add(rev);
                var testBytes = JsonSerializer.SerializeToUtf8Bytes(new SyncPack(SyncProtocolConstants.SchemaVersion, identity.VaultId, batch.BatchId, [.. chunk]), SyncCanonical.JsonOptions);
                if (testBytes.Length > SyncProtocolConstants.MaxPackBytes && chunk.Count > 1)
                {
                    var last = chunk[^1];
                    chunk.RemoveAt(chunk.Count - 1);
                    var pErr = await UploadPackAsync(cloud, identity.VaultId, batch.BatchId, chunk, packRefs, ct);
                    if (pErr != null) return pErr;
                    chunk.Clear();
                    chunk.Add(last);
                }
            }
            if (chunk.Count > 0)
            {
                var pErr = await UploadPackAsync(cloud, identity.VaultId, batch.BatchId, chunk, packRefs, ct);
                if (pErr != null) return pErr;
            }

            // 3. 构造提交并标记 in-flight 后条件只创建。
            var cp = _library.GetCheckpoint();
            var targetSeq = cp.VerifiedCursorSeq + 1;
            var batchDigest = SyncCanonical.ComputeSha256Hex(string.Join('|', packRefs.Select(p => p.Sha256)));
            var commit = new SyncCommit(SyncProtocolConstants.SchemaVersion, identity.VaultId, targetSeq, cp.VerifiedLastHash, batch.BatchId, [.. packRefs], batchDigest, DateTimeOffset.UtcNow);
            var commitBytes = JsonSerializer.SerializeToUtf8Bytes(commit, SyncCanonical.JsonOptions);
            var commitHash = SyncCanonical.ComputeSha256Hex(commitBytes);
            var commitPath = CommitPath(targetSeq);
            var revIds = batch.Revisions.Select(r => r.RevisionId).ToArray();

            _library.MarkOutboxInFlight(batch.BatchId, revIds, "publishing");
            var putCommit = await cloud.PutImmutableAsync(commitPath, commitBytes, "application/json", ct);

            // 响应丢失/超时/未知结果：先核查原槽位！
            if (putCommit.Status == CloudPutStatus.NetworkError)
            {
                var check = await cloud.GetAsync(commitPath, ct);
                if (check.Status == CloudGetStatus.Found && check.Content != null && SyncCanonical.VerifySha256(check.Content, commitHash))
                {
                    _library.AcknowledgePublished(batch.LocalStoreId, batch.BatchId, targetSeq, commitHash, cp.VerifiedLastHash, revIds, markVerifiedTime: false);
                    continue;
                }
                return new(SyncResultKind.Offline, "上传结果不明（网络中断），已保留待发队列供下次核查", cp.VerifiedCursorSeq, _library.GetPendingOutbox().Length);
            }

            // 竞争失败（另一台设备已抢先写入该槽位）：先拉取胜者并合并，再重试下一槽位！
            if (putCommit.Status == CloudPutStatus.ConflictDifferent)
            {
                var pullErr = await PullAndVerifyAsync(cloud, identity, ct);
                if (pullErr != null) return pullErr;
                if (_library.GetOpenConflicts().Length > 0)
                    return new(SyncResultKind.NeedsReview, "竞争合并发现冲突，已保留两份版本等待确认", _library.GetCheckpoint().VerifiedCursorSeq, _library.GetPendingOutbox().Length, _library.GetOpenConflicts().Length);
                continue;
            }

            var cErr = CheckPutError(putCommit, "提交");
            if (cErr != null) return cErr;

            // 回读确认提交字节后才出队！
            var verifyGet = await cloud.GetAsync(commitPath, ct);
            if (verifyGet.Status != CloudGetStatus.Found || verifyGet.Content == null || !SyncCanonical.VerifySha256(verifyGet.Content, commitHash))
                return new(SyncResultKind.IntegrityBlocked, "远端提交回读校验失败，未清空待发队列", cp.VerifiedCursorSeq, _library.GetPendingOutbox().Length, ErrorCode: "COMMIT_VERIFY_FAILED");

            _library.AcknowledgePublished(batch.LocalStoreId, batch.BatchId, targetSeq, commitHash, cp.VerifiedLastHash, revIds, markVerifiedTime: false);
        }

        var left = _library.GetPendingOutbox().Length;
        return left == 0 ? null : new(SyncResultKind.Pending, $"本轮重试结束，尚有 {left} 条待上传", _library.GetCheckpoint().VerifiedCursorSeq, left);
    }

    private async Task<SyncResult?> UploadPackAsync(ICloudNoteStore cloud, string vaultId, string batchId, List<SyncRevision> chunk, List<SyncPackRef> packRefs, CancellationToken ct)
    {
        var packBytes = JsonSerializer.SerializeToUtf8Bytes(new SyncPack(SyncProtocolConstants.SchemaVersion, vaultId, batchId, [.. chunk]), SyncCanonical.JsonOptions);
        var sha = SyncCanonical.ComputeSha256Hex(packBytes);
        var put = await cloud.PutImmutableAsync(PackPath(sha), packBytes, "application/json", ct);
        var err = CheckPutError(put, "修订包");
        if (err != null) return err;
        packRefs.Add(new SyncPackRef(sha, packBytes.Length, chunk.Count));
        return null;
    }

    private SyncResult? CheckPutError(CloudPutResult put, string label) => put.Status switch
    {
        CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch => null,
        CloudPutStatus.AuthError => new(SyncResultKind.Unauthorized, $"上传{label}授权失败", _library.GetCheckpoint().VerifiedCursorSeq),
        CloudPutStatus.RateLimited => new(SyncResultKind.RateLimited, $"上传{label}被限流，已保留待发队列", _library.GetCheckpoint().VerifiedCursorSeq, _library.GetPendingOutbox().Length, RetryAt: put.RetryAfter),
        CloudPutStatus.NetworkError => new(SyncResultKind.Offline, $"上传{label}网络中断，已保留待发队列", _library.GetCheckpoint().VerifiedCursorSeq, _library.GetPendingOutbox().Length),
        _ => new(SyncResultKind.Failed, $"上传{label}失败（{put.Status} / HTTP {put.HttpStatusCode}）", _library.GetCheckpoint().VerifiedCursorSeq, _library.GetPendingOutbox().Length)
    };
}
