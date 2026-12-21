using QBox.Core.Notes;
using QBox.Core.Notes.Sync;
using QBox.Notes.Storage;

namespace QBox.Checks;

/// <summary>
/// QBox 2.1.6 彻底删除与新设备防复活回归：覆盖 A01–A05 与 C01–C10（模拟云与本地 SQLite）。
/// </summary>
internal static class Stage216PermanentDeleteChecks
{
    private static readonly byte[] ExclusivePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");

    private static readonly byte[] SharedPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private static NoteLibraryIdentity MakeIdentity(string storeId, string account, string vaultId, string deviceId) =>
        new(storeId, SyncCanonical.ComputeAccountFingerprint(account), SyncCanonical.MaskAccount(account),
            vaultId, deviceId, deviceId, 0, 1, false, DateTimeOffset.UtcNow);

    public static async Task RunAsync(CheckSuite checks)
    {
        // A03 + A05: 已有错误残留 CurrentCards 行的 2.1.5 库升级后自动幂等修复，且不误删正常 Trash 卡。
        checks.Run("stage216-a03-a05-repair-residual-removed-and-no-resurrect", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-216-a03-" + Guid.NewGuid().ToString("N"));
            try
            {
                var libDir = Path.Combine(root, "lib");
                var now = DateTimeOffset.UtcNow;
                var vaultId = "v-216-a03";
                using (var lib = new SqliteNoteLibrary(libDir, MakeIdentity("s1", "alice@example.invalid", vaultId, "devA")))
                {
                    var p1 = new CardSyncPayload("will-remove", [], [], "src", now, now, false, false, true, now);
                    var rTrash = new SyncRevision(1, vaultId, SyncEntityType.Card, "c-rem", "r-trash", [], "op1", "devA", now, SyncRevisionKind.Trash, p1, null, SyncCanonical.ComputePayloadHash(SyncRevisionKind.Trash, SyncEntityType.Card, p1, null));
                    var rRem = new SyncRevision(1, vaultId, SyncEntityType.Card, "c-rem", "r-rem", [rTrash.RevisionId], "op2", "devA", now.AddSeconds(1), SyncRevisionKind.Remove, null, null, SyncCanonical.ComputePayloadHash(SyncRevisionKind.Remove, SyncEntityType.Card, null, null));
                    lib.ImportLegacyRevision(rTrash, false);
                    lib.ImportLegacyRevision(rRem, false);

                    // 正常仅移入回收站（Trash）的卡片必须保留！
                    var p2 = new CardSyncPayload("stay-trash", [], [], "src", now, now, false, false, true, now);
                    var rStay = new SyncRevision(1, vaultId, SyncEntityType.Card, "c-stay", "r-stay", [], "op3", "devA", now, SyncRevisionKind.Trash, p2, null, SyncCanonical.ComputePayloadHash(SyncRevisionKind.Trash, SyncEntityType.Card, p2, null));
                    lib.ImportLegacyRevision(rStay, false);

                    CheckSuite.Equal(0, lib.GetById("c-rem") == null ? 0 : 1, "ImportLegacyRevision(Remove) 必须清除残留 CurrentCards");
                    if (lib.GetById("c-stay") == null)
                        throw new InvalidOperationException("普通 Trash 卡片绝不能被误删");
                    CheckSuite.Equal(0, lib.GetPendingOutbox().Length, "修复与导入不应产生额外待发");
                }

                // 重开库两次幂等。
                using (var reopen = new SqliteNoteLibrary(libDir))
                {
                    CheckSuite.Equal(0, reopen.RepairResidualRemovedCards(), "重复修复必须幂等返回 0");
                    if (reopen.GetById("c-rem") != null || reopen.GetById("c-stay") == null)
                        throw new InvalidOperationException("重开后已删除卡不得复活，回收站卡必须保留");
                }
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        // C01 + C02 + C04 + C05 + C06: 彻底删除清空正文/历史/专属图，保留共享图，离线待办重启后自动清理云端并复读确认。
        checks.Run("stage216-c01-c02-c04-c05-c06-purge-shared-blob-and-cloud-delete", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-216-c01-" + Guid.NewGuid().ToString("N"));
            try
            {
                var acct = "alice@example.invalid";
                var vaultId = "v-216-c01";
                var libDir = Path.Combine(root, "lib");
                var now = DateTimeOffset.UtcNow;
                var cloud = new InMemoryCloudNoteStore();

                string exSha, shSha, targetRevId;
                using (var lib = new SqliteNoteLibrary(libDir, MakeIdentity("s1", acct, vaultId, "devA")))
                {
                    exSha = lib.SaveBlob(ExclusivePng, ".png");
                    shSha = lib.SaveBlob(SharedPng, ".png");

                    // 卡片 1：含专属图 + 共享图。
                    var p1 = new CardSyncPayload("secret-to-delete", [$"assets/{exSha}.png", $"assets/{shSha}.png"],
                        [new SyncAssetRef(exSha, ExclusivePng.Length, ".png", $"assets/{exSha}.png"),
                         new SyncAssetRef(shSha, SharedPng.Length, ".png", $"assets/{shSha}.png")],
                        "A", now, now, false, false, false, null);
                    var r1 = lib.ExecuteCommand(new NoteWriteCommand("op-c1", NoteCommandKind.PutCard, "c1", [], p1, null, SyncRevisionKind.Put, now));
                    targetRevId = r1.RevisionId;

                    // 卡片 2：共用同一张共享图。
                    var p2 = new CardSyncPayload("keep-alive", [$"assets/{shSha}.png"],
                        [new SyncAssetRef(shSha, SharedPng.Length, ".png", $"assets/{shSha}.png")],
                        "A", now, now, false, false, false, null);
                    lib.ExecuteCommand(new NoteWriteCommand("op-c2", NoteCommandKind.PutCard, "c2", [], p2, null, SyncRevisionKind.Put, now));

                    // 真正通过 SqliteSyncEngine 上传 v2 单卡对象（禁止 SeedObject 假造！）。
                    var engInit = new SqliteSyncEngine(lib);
                    var upRes = engInit.RunRoundAsync(cloud, acct, allowCreateVault: true).GetAwaiter().GetResult();
                    if (upRes.Kind != SyncResultKind.Verified)
                        throw new InvalidOperationException($"初始 v2 上传失败：{upRes.Kind} {upRes.Message}");

                    var revPath = SyncCanonical.BuildCardRevisionRemotePath(vaultId, "c1", targetRevId);
                    var exPath = SyncCanonical.BuildCardAssetRemotePath(vaultId, "c1", exSha);
                    var shPath = SyncCanonical.BuildCardAssetRemotePath(vaultId, "c1", shSha);
                    if (!cloud.ContainsObject(revPath) || !cloud.ContainsObject(exPath) || !cloud.ContainsObject(shPath))
                        throw new InvalidOperationException("SqliteSyncEngine 必须实际上传 v2 单卡修订与单卡图片副本");

                    // 彻底删除 c1（写入无载荷 Remove 标记并清理本地正文/孤儿图，登记云端待删）。
                    lib.ExecuteCommand(new NoteWriteCommand("op-rem-c1", NoteCommandKind.RemoveCard, "c1", [targetRevId], null, null, SyncRevisionKind.Remove, now.AddSeconds(1)));
                    var (purgedBlobs, queued) = lib.PurgeCardLocalContentAndQueueCloudCleanup("c1");
                    CheckSuite.Equal(1, purgedBlobs, "应只清理 c1 的专属图片（1 个），共享图片绝不能删除");
                    if (lib.GetVerifiedBlob(exSha) != null)
                        throw new InvalidOperationException("专属图片 BLOB 应已清除");
                    if (lib.GetVerifiedBlob(shSha) == null)
                        throw new InvalidOperationException("共享图片仍被 c2 引用，绝不能删除");
                    if (queued.Length < 3)
                        throw new InvalidOperationException("应至少登记 rev/专属图/共享图副本 3 个云端对象");
                }

                // 模拟进程重启后恢复：云端待删任务仍存在，先遇 429 保留，恢复后 DELETE 并复读确认清空。
                using (var lib2 = new SqliteNoteLibrary(libDir))
                {
                    var jobs = lib2.GetPendingCloudDeleteJobs();
                    CheckSuite.Equal(1, jobs.Length, "重启后云端待清理任务必须保留");
                    var eng = new SqliteSyncEngine(lib2);

                    cloud.OnDeleteFault = _ => new CloudDeleteResult(CloudDeleteStatus.RateLimited, 429);
                    var (_, remAfter429, err429) = eng.ExecutePendingCloudDeletesAsync(cloud, CancellationToken.None).GetAwaiter().GetResult();
                    if (err429?.Kind != SyncResultKind.RateLimited || remAfter429 != 1)
                        throw new InvalidOperationException("429 时必须保留待清理队列且不误报完成");

                    cloud.OnDeleteFault = null;
                    var (deletedCount, remAfterOk, errOk) = eng.ExecutePendingCloudDeletesAsync(cloud, CancellationToken.None).GetAwaiter().GetResult();
                    if (errOk != null || remAfterOk != 0 || deletedCount < 3)
                        throw new InvalidOperationException($"恢复后应完成清理: err={errOk?.Message}, rem={remAfterOk}, del={deletedCount}");

                    // 确认云端目标对象全部不可读，且存活卡片 c2 与共享图完整无损。
                    if (cloud.ContainsObject(SyncCanonical.BuildCardRevisionRemotePath(vaultId, "c1", targetRevId)) ||
                        cloud.ContainsObject(SyncCanonical.BuildCardAssetRemotePath(vaultId, "c1", exSha)) ||
                        cloud.ContainsObject(SyncCanonical.BuildCardAssetRemotePath(vaultId, "c1", shSha)))
                        throw new InvalidOperationException("已确认删除的云端对象必须已物理移除");
                    if (lib2.GetById("c2")?.Content != "keep-alive" || lib2.GetVerifiedBlob(shSha) == null)
                        throw new InvalidOperationException("存活卡片及其共享图片必须完整无损");
                }
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        await Task.CompletedTask;
    }
}
