using System.Text.Json;
using QBox.Core.Notes.Sync;

namespace QBox.Notes.Storage;

/// <summary>
/// QBox 2.1.4 第三阶段：基于 SqliteNoteLibrary 与 ICloudNoteStore 的最小可靠双向同步执行器。
/// 严格复用 SyncCanonical 既有坚果云协议路径与提交摘要格式；不依赖 NotesStore 或旧 JSON 队列。
/// </summary>
public sealed partial class SqliteSyncEngine
{
    private readonly SqliteNoteLibrary _library;
    public bool RequireUpgradeConfirmation { get; set; }
    public const string UpgradeNotice = "升级前请先同步其他电脑的修改，并将各端更新到 2.1.7 或更高版本。升级会临时占用额外云空间，验证新副本后清理旧文件和已彻底删除的内容。升级后旧版不能继续同步。";
    private readonly SemaphoreSlim _roundGate = new(1, 1);

    public SqliteSyncEngine(SqliteNoteLibrary library)
    {
        _library = library ?? throw new ArgumentNullException(nameof(library));
    }

    private static string VaultManifestPath => SyncProtocolConstants.RemoteRootPrefix + SyncProtocolConstants.VaultManifestFileName;
    private string CommitBucketDir(string vaultId, long seq)
    {
        var bucket = (seq - 1) / SyncProtocolConstants.CommitsPerBucket;
        return $"{SyncProtocolConstants.RemoteRootPrefix}{vaultId}/{(_layout != null && seq > _layout.LegacyTail ? "v2/" : "")}commits/{bucket:D6}/";
    }
    private string CommitPath(string vaultId, long seq) => _layout!.CommitPath(seq);
    private static string PackPath(string vaultId, string sha) => SyncCanonical.BuildPackRemotePath(vaultId, sha);
    private static string BlobPath(string vaultId, string sha) => SyncCanonical.BuildAssetRemotePath(vaultId, sha);
    private static string CardRevPath(string vaultId, string cardId, string revId) => SyncCanonical.BuildCardRevisionRemotePath(vaultId, cardId, revId);
    private static string CardAssetPath(string vaultId, string cardId, string sha) => SyncCanonical.BuildCardAssetRemotePath(vaultId, cardId, sha);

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

            // 1. 只读核对根、vault.json 与布局唯一性，严格区分新库、401/403/409 及双布局并存。
            var (vaultErr, vaultHash) = await EnsureOrVerifyVaultAsync(cloud, identity.VaultId, allowCreateVault, cancellationToken);
            if (vaultErr != null) return vaultErr;

            try
            {
                if (!await EnsureLayoutAsync(cloud, identity.VaultId, vaultHash, cancellationToken))
                    return new(SyncResultKind.Paused, UpgradeNotice, ErrorCode: "UPGRADE_REQUIRED");
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                return new(SyncResultKind.IntegrityBlocked, $"同步库升级校验未通过：{ex.Message}");
            }
            catch (IOException ex) { return new(SyncResultKind.Pending, ex.Message, ErrorCode: "UPGRADE_RETRY", PendingCount: _library.GetPendingOutbox().Length); }

            // 2. 先拉取并连续校验远端提交链（缺号、缺包、缺图、摘要篡改一律阻断并冻结成功时间）。
            var pullResult = await PullAndVerifyAsync(cloud, identity, vaultHash, cancellationToken);
            if (pullResult != null) return pullResult;

            // 3. 若当前存在未解决冲突或完整性问题，绝不发布覆盖，直接返回对应状态。
            var openIssues = _library.GetOpenIntegrityIssues();
            if (openIssues.Length > 0)
                return new(SyncResultKind.IntegrityBlocked, $"存在 {openIssues.Length} 项完整性异常，已暂停上传", _library.GetCheckpoint().VerifiedCursorSeq, _library.GetPendingOutbox().Length, _library.GetOpenConflicts().Length, "INTEGRITY_OPEN");

            var openConflicts = _library.GetOpenConflicts();
            if (openConflicts.Length > 0)
                return new(SyncResultKind.NeedsReview, $"存在 {openConflicts.Length} 处并发冲突待确认，未发布覆盖", _library.GetCheckpoint().VerifiedCursorSeq, _library.GetPendingOutbox().Length, openConflicts.Length);

            // 4. 推送本机待发队列（先图 → 后 4 MiB 分包 → 最后条件只创建提交；竞争失败时先拉再重试）。
            var pushResult = await PushPendingWithRetryAsync(cloud, identity, vaultHash, maxPushRetries, cancellationToken);
            if (pushResult != null) return pushResult;

            // 5. 执行已登记的云端单对象物理清理（仅限已确认归属的卡片对象，逐个 DELETE 后复读确认不存在）。
            var (deletedObjects, remainingJobs, deleteErr) = await ExecutePendingCloudDeletesAsync(cloud, cancellationToken);
            if (deleteErr != null)
                return deleteErr;

            // 6. 最终复核 Verified 门禁：队列空 + 无冲突 + 无开放完整性问题 + 无待清理任务。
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
            if (remainingJobs > 0)
                return new(SyncResultKind.Pending, $"速记已同步，仍有 {remainingJobs} 张卡片待清理", cp.VerifiedCursorSeq, remainingJobs, finalConflicts);

            _library.TouchVerifiedTimestamp();
            var okMsg = deletedObjects > 0 ? $"本轮同步已完整核验（已清理 {deletedObjects} 个云端对象）" : "本轮同步已完整核验";
            return new(SyncResultKind.Verified, okMsg, cp.VerifiedCursorSeq, 0, 0);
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

    private async Task<(SyncResult? Error, string VaultHash)> EnsureOrVerifyVaultAsync(ICloudNoteStore cloud, string vaultId, bool allowCreateVault, CancellationToken ct)
    {
        var probe = await cloud.ProbeRootAsync(ct);
        if (probe.Status == CloudGetStatus.AuthError)
            return (new(SyncResultKind.Unauthorized, "云端授权失败（401/403），请重新授权", ErrorCode: $"HTTP_{probe.HttpStatusCode}"), "");
        if (probe.Status == CloudGetStatus.RateLimited)
            return (new(SyncResultKind.RateLimited, "云端限流，已保留待发队列", RetryAt: probe.RetryAfter), "");
        if (probe.Status == CloudGetStatus.NetworkError)
            return (new(SyncResultKind.Offline, "网络不可达，仅保存在本机"), "");
        if (probe.Status is CloudGetStatus.InvalidResponse or CloudGetStatus.ServerError)
            return (new(SyncResultKind.Failed, $"云端探测异常（HTTP {probe.HttpStatusCode}），未视为空库", ErrorCode: $"HTTP_{probe.HttpStatusCode}"), "");

        var manifestGet = await cloud.GetAsync(VaultManifestPath, ct);
        if (manifestGet.Status == CloudGetStatus.AuthError)
            return (new(SyncResultKind.Unauthorized, "读取 vault.json 授权失败", ErrorCode: $"HTTP_{manifestGet.HttpStatusCode}"), "");
        if (manifestGet.Status == CloudGetStatus.RateLimited)
            return (new(SyncResultKind.RateLimited, "读取 vault.json 被限流", RetryAt: manifestGet.RetryAfter), "");
        if (manifestGet.Status == CloudGetStatus.NetworkError)
            return (new(SyncResultKind.Offline, "网络不可达，无法核对云库"), "");
        if (manifestGet.Status is CloudGetStatus.InvalidResponse or CloudGetStatus.ServerError)
            return (new(SyncResultKind.Failed, $"读取 vault.json 异常（HTTP {manifestGet.HttpStatusCode}）", ErrorCode: $"HTTP_{manifestGet.HttpStatusCode}"), "");

        // 检测无 vaultId 旧错位布局并存风险，避免双布局并存静默写错目录。
        var legacyFlatCheck = await cloud.ListDirectoryAsync(SyncProtocolConstants.RemoteRootPrefix + "commits/", ct);
        if (legacyFlatCheck.Success && legacyFlatCheck.RelativeNames.Length > 0)
            return (new(SyncResultKind.IntegrityBlocked, "检测到不兼容的无 vaultId 云端目录布局，已停止写入", ErrorCode: "LAYOUT_CONFLICT"), "");

        if (manifestGet.Status == CloudGetStatus.NotFound)
        {
            if (!allowCreateVault)
                return (new(SyncResultKind.Detached, "云端尚未创建同步库，未自动上传", ErrorCode: "VAULT_MISSING"), "");

            await cloud.EnsureCollectionAsync(SyncProtocolConstants.RemoteRootPrefix, ct);
            await cloud.EnsureCollectionAsync($"{SyncProtocolConstants.RemoteRootPrefix}{vaultId}/", ct);
            await cloud.EnsureCollectionAsync($"{SyncProtocolConstants.RemoteRootPrefix}{vaultId}/commits/", ct);
            await cloud.EnsureCollectionAsync($"{SyncProtocolConstants.RemoteRootPrefix}{vaultId}/packs/", ct);
            await cloud.EnsureCollectionAsync($"{SyncProtocolConstants.RemoteRootPrefix}{vaultId}/assets/", ct);

            var manifest = new VaultManifest(SyncProtocolConstants.SchemaVersion, vaultId, cloud.CreateMode, DateTimeOffset.UtcNow);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, SyncCanonical.JsonOptions);
            var put = await cloud.PutImmutableAsync(VaultManifestPath, bytes, "application/json", ct);
            if (put.Status == CloudPutStatus.AuthError)
                return (new(SyncResultKind.Unauthorized, "创建 vault.json 授权失败"), "");
            if (put.Status == CloudPutStatus.RateLimited)
                return (new(SyncResultKind.RateLimited, "创建 vault.json 被限流", RetryAt: put.RetryAfter), "");
            if (put.Status == CloudPutStatus.ConflictDifferent)
                return (new(SyncResultKind.IntegrityBlocked, "远端已存在不同 vault.json，已阻止覆盖", ErrorCode: "VAULT_CONFLICT"), "");
            if (put.Status is not (CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch))
                return (new(SyncResultKind.Failed, $"创建 vault.json 失败（{put.Status}）", ErrorCode: $"HTTP_{put.HttpStatusCode}"), "");
            return (null, SyncCanonical.ComputeSha256Hex(bytes));
        }

        var remoteManifest = JsonSerializer.Deserialize<VaultManifest>(manifestGet.Content!, SyncCanonical.JsonOptions);
        if (remoteManifest == null || !string.Equals(remoteManifest.VaultId, vaultId, StringComparison.Ordinal))
            return (new(SyncResultKind.IntegrityBlocked, "云端 vault.json 标识不匹配，已阻止读写", ErrorCode: "VAULT_MISMATCH"), "");
        return (null, SyncCanonical.ComputeSha256Hex(manifestGet.Content!));
    }

    private async Task<SyncResult?> PullAndVerifyAsync(ICloudNoteStore cloud, NoteLibraryIdentity identity, string vaultHash, CancellationToken ct)
    {
        var cp = _library.GetCheckpoint();
        var nextSeq = cp.VerifiedCursorSeq + 1;
        var prevHash = cp.VerifiedCursorSeq == 0 ? vaultHash : cp.VerifiedLastHash;

        // 1. 尾部锚点哈希复核（先确认云端尾部提交本身存在且未篡改；引用依赖在预读新提交确认 Remove 集合后再校验）。
        byte[]? tailCommitBytes = null;
        if (cp.VerifiedCursorSeq > 0)
        {
            var tailGet = await cloud.GetAsync(CommitPath(identity.VaultId, cp.VerifiedCursorSeq), ct);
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
            tailCommitBytes = tailGet.Content;
        }

        // 2. 预读连续提交链以确定已确认终态 Remove 的卡片 ID，避免拉取已物理删除的 v2 正文/图片。
        var pendingCommits = new List<(SyncCommit Commit, byte[] RawBytes, SyncRevision[] Revisions)>();
        while (true)
        {
            var get = await CloudLayout.ReadOptionalAsync(cloud, CommitPath(identity.VaultId, nextSeq), ct);
            if (get.Status == CloudGetStatus.NotFound)
            {
                if (nextSeq <= _layout!.LegacyTail)
                    return new(SyncResultKind.IntegrityBlocked, "已迁移的旧提交缺失，已停止同步");
                var gapErr = await CheckForSequenceGapAsync(cloud, identity.VaultId, nextSeq, ct);
                if (gapErr != null) return gapErr;
                break; // 已确认到达当前连续尾部。
            }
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

            var commitRevs = new List<SyncRevision>();
            foreach (var pRef in commit.Packs.Select(_layout!.Resolve))
            {
                var pGet = await cloud.GetAsync(PackPath(identity.VaultId, pRef.Sha256), ct);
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
                    commitRevs.Add(rev);
                }
            }

            pendingCommits.Add((commit, get.Content, [.. commitRevs]));
            prevHash = SyncCanonical.ComputeSha256Hex(get.Content);
            nextSeq++;
        }

        var confirmedRemovedCardIds = TerminalRemovals(pendingCommits.SelectMany(c => c.Revisions));

        // 2.5 复核旧尾部提交的依赖完整性（跳过已被本轮或本地确认终态 Remove 的卡片 v2 对象）。
        if (tailCommitBytes != null)
        {
            var tailDepErr = await VerifyCommitDependenciesAsync(cloud, identity.VaultId, cp.VerifiedCursorSeq, tailCommitBytes, confirmedRemovedCardIds, ct);
            if (tailDepErr != null) return tailDepErr;
        }

        // 3. 按序解析并校验每个提交（v2 指针读单卡路径，v1 内联修订保持向后兼容；已彻底删除卡片跳过正文/图片读取）。
        foreach (var (commit, _, rawRevs) in pendingCommits)
        {
            var hydratedRevs = new List<SyncRevision>();
            var verifiedBlobs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

            foreach (var rawRev in rawRevs)
            {
                var isV2Pointer = rawRev.EntityType == SyncEntityType.Card && rawRev.Kind != SyncRevisionKind.Remove && rawRev.Card == null;
                if (isV2Pointer)
                {
                    if (confirmedRemovedCardIds.Contains(rawRev.EntityId) || _library.IsCardRemoved(rawRev.EntityId))
                    {
                        // 已确认终态 Remove 的卡片允许其 v2 正文与图片已物理删除，仅保留最小元数据指针。
                        hydratedRevs.Add(rawRev);
                        continue;
                    }

                    var revGet = await cloud.GetAsync(CardRevPath(identity.VaultId, rawRev.EntityId, rawRev.RevisionId), ct);
                    if (revGet.Status != CloudGetStatus.Found || revGet.Content == null)
                    {
                        _library.RecordIntegrityIssue(new($"rev-bad-{commit.Seq}-{rawRev.RevisionId[..Math.Min(8, rawRev.RevisionId.Length)]}", DateTimeOffset.UtcNow, "card-rev-missing", $"提交 #{commit.Seq} 引用的单卡修订缺失", commit.Seq, false));
                        return new(SyncResultKind.IntegrityBlocked, $"提交 #{commit.Seq} 单卡修订缺失", _library.GetCheckpoint().VerifiedCursorSeq, ErrorCode: "CARD_REV_MISSING");
                    }
                    SyncRevision? fullRev;
                    try { fullRev = JsonSerializer.Deserialize<SyncRevision>(revGet.Content, SyncCanonical.JsonOptions); }
                    catch { fullRev = null; }
                    if (fullRev?.Card == null || !CloudLayout.MatchesPointer(rawRev, fullRev))
                    {
                        _library.RecordIntegrityIssue(new($"rev-corrupt-{commit.Seq}-{rawRev.RevisionId[..Math.Min(8, rawRev.RevisionId.Length)]}", DateTimeOffset.UtcNow, "card-rev-corrupt", $"提交 #{commit.Seq} 单卡修订校验失败", commit.Seq, false));
                        return new(SyncResultKind.IntegrityBlocked, $"提交 #{commit.Seq} 单卡修订校验失败", _library.GetCheckpoint().VerifiedCursorSeq, ErrorCode: "CARD_REV_CORRUPT");
                    }
                    foreach (var a in fullRev.Card.AssetRefs)
                    {
                        var sha = a.Sha256.ToLowerInvariant();
                        if (verifiedBlobs.ContainsKey(sha)) continue;
                        var aGet = await cloud.GetAsync(CardAssetPath(identity.VaultId, fullRev.EntityId, sha), ct);
                        if (aGet.Status != CloudGetStatus.Found || aGet.Content == null || aGet.Content.Length != a.ByteLength || !SyncCanonical.VerifySha256(aGet.Content, sha))
                        {
                            _library.RecordIntegrityIssue(new($"blob-bad-{commit.Seq}-{sha[..8]}", DateTimeOffset.UtcNow, "blob-missing-or-corrupt", $"提交 #{commit.Seq} 引用的图片缺失或损坏", commit.Seq, false));
                            return new(SyncResultKind.IntegrityBlocked, $"提交 #{commit.Seq} 图片缺失或校验失败", _library.GetCheckpoint().VerifiedCursorSeq, ErrorCode: "BLOB_INVALID");
                        }
                        verifiedBlobs[sha] = aGet.Content;
                    }
                    hydratedRevs.Add(fullRev);
                }
                else
                {
                    // 兼容旧版 v1 内联卡片载荷。
                    if (rawRev.Card?.AssetRefs != null && !(confirmedRemovedCardIds.Contains(rawRev.EntityId) || _library.IsCardRemoved(rawRev.EntityId)))
                    {
                        foreach (var a in rawRev.Card.AssetRefs)
                        {
                            var sha = a.Sha256.ToLowerInvariant();
                            if (verifiedBlobs.ContainsKey(sha)) continue;
                            var aGet = await cloud.GetAsync(BlobPath(identity.VaultId, sha), ct);
                            if (aGet.Status != CloudGetStatus.Found || aGet.Content == null || aGet.Content.Length != a.ByteLength || !SyncCanonical.VerifySha256(aGet.Content, sha))
                            {
                                _library.RecordIntegrityIssue(new($"blob-bad-{commit.Seq}-{sha[..8]}", DateTimeOffset.UtcNow, "blob-missing-or-corrupt", $"提交 #{commit.Seq} 引用的图片缺失或损坏", commit.Seq, false));
                                return new(SyncResultKind.IntegrityBlocked, $"提交 #{commit.Seq} 图片缺失或校验失败", _library.GetCheckpoint().VerifiedCursorSeq, ErrorCode: "BLOB_INVALID");
                            }
                            verifiedBlobs[sha] = aGet.Content;
                        }
                    }
                    hydratedRevs.Add(rawRev);
                }
            }

            _library.ApplyRemoteBatch(identity.VaultId, identity.AccountFingerprint, commit, hydratedRevs, verifiedBlobs);
        }

        return null;
    }

    private async Task<SyncResult?> VerifyCommitDependenciesAsync(ICloudNoteStore cloud, string vaultId, long seq, byte[] commitBytes, HashSet<string> confirmedRemovedCardIds, CancellationToken ct)
    {
        SyncCommit? commit;
        try { commit = JsonSerializer.Deserialize<SyncCommit>(commitBytes, SyncCanonical.JsonOptions); }
        catch { commit = null; }
        if (commit == null || commit.Seq != seq || !string.Equals(commit.VaultId, vaultId, StringComparison.Ordinal))
        {
            _library.RecordIntegrityIssue(new($"tail-parse-{seq}", DateTimeOffset.UtcNow, "tail-commit-invalid", $"尾部提交 #{seq} 无法解析", seq, false));
            return new(SyncResultKind.IntegrityBlocked, $"尾部提交 #{seq} 内容无效", seq, ErrorCode: "TAIL_INVALID");
        }

        foreach (var pRef in commit.Packs.Select(_layout!.Resolve))
        {
            var pGet = await cloud.GetAsync(PackPath(vaultId, pRef.Sha256), ct);
            if (pGet.Status != CloudGetStatus.Found || pGet.Content == null || pGet.Content.Length != pRef.ByteLength || !SyncCanonical.VerifySha256(pGet.Content, pRef.Sha256))
            {
                _library.RecordIntegrityIssue(new($"tail-pack-bad-{seq}-{pRef.Sha256[..8]}", DateTimeOffset.UtcNow, "tail-pack-missing-or-corrupt", $"尾部提交 #{seq} 引用的修订包缺失或损坏", seq, false));
                return new(SyncResultKind.IntegrityBlocked, $"云端尾部提交 #{seq} 的修订包缺失或损坏，已暂停上传", seq, ErrorCode: "TAIL_PACK_INVALID");
            }
            SyncPack? pack;
            try { pack = JsonSerializer.Deserialize<SyncPack>(pGet.Content, SyncCanonical.JsonOptions); }
            catch { pack = null; }
            if (pack == null)
            {
                _library.RecordIntegrityIssue(new($"tail-pack-parse-{seq}", DateTimeOffset.UtcNow, "tail-pack-invalid", $"尾部提交 #{seq} 修订包无法解析", seq, false));
                return new(SyncResultKind.IntegrityBlocked, $"云端尾部提交 #{seq} 修订包损坏", seq, ErrorCode: "TAIL_PACK_INVALID");
            }

            foreach (var rev in pack.Revisions)
            {
                if (rev.EntityType == SyncEntityType.Card && rev.Kind != SyncRevisionKind.Remove &&
                    (confirmedRemovedCardIds.Contains(rev.EntityId) || _library.IsCardRemoved(rev.EntityId)))
                    continue;

                if (rev.EntityType == SyncEntityType.Card && rev.Kind != SyncRevisionKind.Remove && rev.Card == null)
                {
                    var revGet = await cloud.GetAsync(CardRevPath(vaultId, rev.EntityId, rev.RevisionId), ct);
                    if (revGet.Status != CloudGetStatus.Found || revGet.Content == null)
                    {
                        _library.RecordIntegrityIssue(new($"tail-rev-bad-{seq}-{rev.RevisionId[..Math.Min(8, rev.RevisionId.Length)]}", DateTimeOffset.UtcNow, "tail-rev-missing", $"尾部提交 #{seq} 的单卡修订缺失", seq, false));
                        return new(SyncResultKind.IntegrityBlocked, $"云端尾部提交 #{seq} 的单卡修订缺失，已暂停上传", seq, ErrorCode: "TAIL_REV_INVALID");
                    }
                    SyncRevision? fullRev;
                    try { fullRev = JsonSerializer.Deserialize<SyncRevision>(revGet.Content, SyncCanonical.JsonOptions); }
                    catch { fullRev = null; }
                    if (fullRev?.Card == null || !CloudLayout.MatchesPointer(rev, fullRev))
                    {
                        _library.RecordIntegrityIssue(new($"tail-rev-parse-{seq}", DateTimeOffset.UtcNow, "tail-rev-invalid", $"尾部提交 #{seq} 单卡修订损坏", seq, false));
                        return new(SyncResultKind.IntegrityBlocked, $"云端尾部提交 #{seq} 单卡修订损坏", seq, ErrorCode: "TAIL_REV_INVALID");
                    }
                    foreach (var a in fullRev.Card.AssetRefs)
                    {
                        var sha = a.Sha256.ToLowerInvariant();
                        var aGet = await cloud.GetAsync(CardAssetPath(vaultId, fullRev.EntityId, sha), ct);
                        if (aGet.Status != CloudGetStatus.Found || aGet.Content == null || aGet.Content.Length != a.ByteLength || !SyncCanonical.VerifySha256(aGet.Content, sha))
                        {
                            _library.RecordIntegrityIssue(new($"tail-blob-bad-{seq}-{sha[..8]}", DateTimeOffset.UtcNow, "tail-blob-missing-or-corrupt", $"尾部提交 #{seq} 引用的图片缺失或损坏", seq, false));
                            return new(SyncResultKind.IntegrityBlocked, $"云端尾部提交 #{seq} 的图片缺失或损坏，已暂停上传", seq, ErrorCode: "TAIL_BLOB_INVALID");
                        }
                    }
                    continue;
                }

                if (rev.Card?.AssetRefs == null) continue;
                foreach (var a in rev.Card.AssetRefs)
                {
                    var sha = a.Sha256.ToLowerInvariant();
                    var aGet = await cloud.GetAsync(BlobPath(vaultId, sha), ct);
                    if (aGet.Status != CloudGetStatus.Found || aGet.Content == null || aGet.Content.Length != a.ByteLength || !SyncCanonical.VerifySha256(aGet.Content, sha))
                    {
                        _library.RecordIntegrityIssue(new($"tail-blob-bad-{seq}-{sha[..8]}", DateTimeOffset.UtcNow, "tail-blob-missing-or-corrupt", $"尾部提交 #{seq} 引用的图片缺失或损坏", seq, false));
                        return new(SyncResultKind.IntegrityBlocked, $"云端尾部提交 #{seq} 的图片缺失或损坏，已暂停上传", seq, ErrorCode: "TAIL_BLOB_INVALID");
                    }
                }
            }
        }
        return null;
    }

    private async Task<SyncResult?> CheckForSequenceGapAsync(ICloudNoteStore cloud, string vaultId, long missingSeq, CancellationToken ct)
    {
        var list = await cloud.ListDirectoryAsync(CommitBucketDir(vaultId, missingSeq), ct);
        if (!list.Success)
            return null;

        foreach (var rawName in list.RelativeNames)
        {
            var fileName = Path.GetFileNameWithoutExtension(rawName.TrimEnd('/'));
            if (long.TryParse(fileName, out var foundSeq) && foundSeq > missingSeq)
            {
                _library.RecordIntegrityIssue(new($"commit-gap-{missingSeq}", DateTimeOffset.UtcNow, "commit-seq-gap", $"检测到提交缺号：缺少 #{missingSeq}，但远端已存在 #{foundSeq}", missingSeq, false));
                return new(SyncResultKind.IntegrityBlocked, $"检测到云端提交缺号（缺少 #{missingSeq}，存在 #{foundSeq}），已停止推进", _library.GetCheckpoint().VerifiedCursorSeq, ErrorCode: "COMMIT_GAP");
            }
        }
        return null;
    }

    private async Task<SyncResult?> PushPendingWithRetryAsync(ICloudNoteStore cloud, NoteLibraryIdentity identity, string vaultHash, int maxRetries, CancellationToken ct)
    {
        for (var attempt = 0; attempt < Math.Max(1, maxRetries); attempt++)
        {
            var batch = _library.ReadPendingBatch();
            if (batch.Revisions.Length == 0) return null;

            // 1. 统一使用 v2 单卡独立布局上传（图片与单卡修订按卡存放，提交包仅存无正文指针，支持单卡独立物理 DELETE）。
            var packEntries = new List<SyncRevision>(batch.Revisions.Length);
            foreach (var rev in batch.Revisions)
            {
                if (rev.EntityType == SyncEntityType.Card && rev.Kind != SyncRevisionKind.Remove && rev.Card != null)
                {
                    foreach (var a in rev.Card.AssetRefs)
                    {
                        var sha = a.Sha256.ToLowerInvariant();
                        var bytes = batch.RequiredBlobs[sha];
                        var putAsset = await cloud.PutImmutableAsync(CardAssetPath(identity.VaultId, rev.EntityId, sha), bytes, "application/octet-stream", ct);
                        var assetErr = CheckPutError(putAsset, "单卡图片");
                        if (assetErr != null) return assetErr;
                    }
                    var revBytes = JsonSerializer.SerializeToUtf8Bytes(rev, SyncCanonical.JsonOptions);
                    var putRev = await cloud.PutImmutableAsync(CardRevPath(identity.VaultId, rev.EntityId, rev.RevisionId), revBytes, "application/json", ct);
                    var revErr = CheckPutError(putRev, "单卡修订");
                    if (revErr != null) return revErr;

                    // 协议包内仅保留无正文/无标题/无附件清单的最小指针。
                    packEntries.Add(rev with { Card = null });
                }
                else
                {
                    packEntries.Add(rev);
                }
            }

            // 2. 将无正文指针/标记修订按 4 MiB 分包并上传。
            var packRefs = new List<SyncPackRef>();
            var chunk = new List<SyncRevision>();
            foreach (var rev in packEntries)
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
            var prevHash = cp.VerifiedCursorSeq == 0 ? vaultHash : cp.VerifiedLastHash;
            var batchDigest = SyncCanonical.ComputeBatchDigest(packRefs);
            var commit = new SyncCommit(SyncProtocolConstants.SchemaVersion, identity.VaultId, targetSeq, prevHash, batch.BatchId, [.. packRefs], batchDigest, DateTimeOffset.UtcNow);
            var commitBytes = JsonSerializer.SerializeToUtf8Bytes(commit, SyncCanonical.JsonOptions);
            var commitHash = SyncCanonical.ComputeSha256Hex(commitBytes);
            var commitPath = CommitPath(identity.VaultId, targetSeq);
            var revIds = batch.Revisions.Select(r => r.RevisionId).ToArray();

            _library.MarkOutboxInFlight(batch.BatchId, revIds, "publishing");
            var putCommit = await cloud.PutImmutableAsync(commitPath, commitBytes, "application/json", ct);

            // 响应丢失/超时/未知结果：先核查原槽位！
            if (putCommit.Status == CloudPutStatus.NetworkError)
            {
                var check = await cloud.GetAsync(commitPath, ct);
                if (check.Status == CloudGetStatus.Found && check.Content != null && SyncCanonical.VerifySha256(check.Content, commitHash))
                {
                    _library.AcknowledgePublished(batch.LocalStoreId, batch.BatchId, targetSeq, commitHash, prevHash, revIds, markVerifiedTime: false);
                    continue;
                }
                return new(SyncResultKind.Offline, "上传结果不明（网络中断），已保留待发队列供下次核查", cp.VerifiedCursorSeq, _library.GetPendingOutbox().Length);
            }

            // 竞争失败（另一台设备已抢先写入该槽位）：先拉取胜者并合并，再重试下一槽位！
            if (putCommit.Status == CloudPutStatus.ConflictDifferent)
            {
                var pullErr = await PullAndVerifyAsync(cloud, identity, vaultHash, ct);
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

            _library.AcknowledgePublished(batch.LocalStoreId, batch.BatchId, targetSeq, commitHash, prevHash, revIds, markVerifiedTime: false);
        }

        var left = _library.GetPendingOutbox().Length;
        return left == 0 ? null : new(SyncResultKind.Pending, $"本轮重试结束，尚有 {left} 条待上传", _library.GetCheckpoint().VerifiedCursorSeq, left);
    }

    private async Task<SyncResult?> UploadPackAsync(ICloudNoteStore cloud, string vaultId, string batchId, List<SyncRevision> chunk, List<SyncPackRef> packRefs, CancellationToken ct)
    {
        var packBytes = JsonSerializer.SerializeToUtf8Bytes(new SyncPack(SyncProtocolConstants.SchemaVersion, vaultId, batchId, [.. chunk]), SyncCanonical.JsonOptions);
        var sha = SyncCanonical.ComputeSha256Hex(packBytes);
        var put = await cloud.PutImmutableAsync(PackPath(vaultId, sha), packBytes, "application/json", ct);
        var err = CheckPutError(put, "修订包");
        if (err != null) return err;
        packRefs.Add(new SyncPackRef(sha, packBytes.Length, chunk.Count));
        return null;
    }

    /// <summary>
    /// 执行全部持久化的云端单对象物理清理任务：DELETE 后必须复读确认 NotFound 才移出待办。
    /// 遇 401/403/429/409/网络错误立即停止并保留剩余待办供下次续做，绝不误报完成。
    /// </summary>
    public async Task<(int DeletedCount, int RemainingJobs, SyncResult? BlockingError)> ExecutePendingCloudDeletesAsync(ICloudNoteStore cloud, CancellationToken ct)
    {
        var jobs = _library.GetPendingCloudDeleteJobs();
        if (jobs.Length == 0) return (0, 0, null);

        var deletedCount = 0;
        var cp = _library.GetCheckpoint();
        foreach (var job in jobs)
        {
            var remaining = new List<string>();
            for (var i = 0; i < job.RemainingPaths.Length; i++)
            {
                var path = job.RemainingPaths[i];
                var del = await cloud.DeleteAsync(path, ct);
                if (del.Status == CloudDeleteStatus.AuthError)
                {
                    remaining.AddRange(job.RemainingPaths[i..]);
                    _library.UpdatePendingCloudDeleteRemaining(job.JobId, [.. remaining]);
                    return (deletedCount, _library.GetPendingCloudDeleteJobs().Length, new(SyncResultKind.Unauthorized, "云端清理授权失败，请重新授权", cp.VerifiedCursorSeq));
                }
                if (del.Status == CloudDeleteStatus.RateLimited)
                {
                    remaining.AddRange(job.RemainingPaths[i..]);
                    _library.UpdatePendingCloudDeleteRemaining(job.JobId, [.. remaining]);
                    return (deletedCount, _library.GetPendingCloudDeleteJobs().Length, new(SyncResultKind.RateLimited, "云端清理被限流，已保留待清理队列", cp.VerifiedCursorSeq, RetryAt: del.RetryAfter));
                }
                if (del.Status == CloudDeleteStatus.NetworkError)
                {
                    remaining.AddRange(job.RemainingPaths[i..]);
                    _library.UpdatePendingCloudDeleteRemaining(job.JobId, [.. remaining]);
                    return (deletedCount, _library.GetPendingCloudDeleteJobs().Length, new(SyncResultKind.Offline, "云端清理中断（网络不可达），已保留待清理队列", cp.VerifiedCursorSeq));
                }
                if (del.Status is CloudDeleteStatus.ConflictOrError or CloudDeleteStatus.ServerError)
                {
                    remaining.AddRange(job.RemainingPaths[i..]);
                    _library.UpdatePendingCloudDeleteRemaining(job.JobId, [.. remaining]);
                    return (deletedCount, _library.GetPendingCloudDeleteJobs().Length, new(SyncResultKind.Pending, $"云端清理未完成（HTTP {del.HttpStatusCode}），点击重试", cp.VerifiedCursorSeq));
                }

                // Deleted 或 NotFound：复读确认对象确已不存在。
                var verify = await cloud.GetAsync(path, ct);
                if (verify.Status == CloudGetStatus.NotFound)
                {
                    deletedCount++;
                }
                else
                {
                    remaining.Add(path);
                }
            }
            _library.UpdatePendingCloudDeleteRemaining(job.JobId, [.. remaining]);
        }
        return (deletedCount, _library.GetPendingCloudDeleteJobs().Length, null);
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
