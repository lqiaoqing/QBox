using QBox.Core.Notes;
using QBox.Core.Notes.Sync;
using QBox.Notes.Storage;

namespace QBox.Checks;

/// <summary>
/// QBox 2.1.8 自动处理同步冲突与旧库升级回归：覆盖 U01、U02、D02、D03、E01。
/// </summary>
internal static class Stage218AutoResolveChecks
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");

    private static NoteLibraryIdentity MakeIdentity(string storeId, string account, string vaultId, string deviceId) =>
        new(storeId, SyncCanonical.ComputeAccountFingerprint(account), SyncCanonical.MaskAccount(account),
            vaultId, deviceId, deviceId, 0, 1, false, DateTimeOffset.UtcNow);

    public static async Task RunAsync(CheckSuite checks)
    {
        // U01 核心验收：2.1.7 已有 1 条冲突、0 待发、云端没有新提交 → 升级 2.1.8 无需重绑，自动解决并恢复双向同步！
        checks.Run("stage218-u01-legacy-conflict-zero-outbox-no-new-commits", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-218-u01-" + Guid.NewGuid().ToString("N"));
            try
            {
                var acct = "u01@example.invalid";
                var vaultId = "v-218-u01";
                var cloud = new InMemoryCloudNoteStore();
                var dirA = Path.Combine(root, "a");
                var dirB = Path.Combine(root, "b");
                var now = DateTimeOffset.UtcNow;

                // 先用 A/B 建立正常同步云库，并在 A 中构造 2.1.7 遗留冲突（ConflictSets=1, Outbox=0, 云端无新提交）。
                using (var libA = new SqliteNoteLibrary(dirA, MakeIdentity("sA", acct, vaultId, "devA")))
                {
                    var engA = new SqliteSyncEngine(libA);
                    var pBase = new CardSyncPayload("base-v1", [], [], "src", now, now, false, false, false, null);
                    var rBase = libA.ExecuteCommand(new NoteWriteCommand("op-base", NoteCommandKind.PutCard, "c1", [], pBase, null, SyncRevisionKind.Put, now));
                    CheckSuite.Equal(SyncResultKind.Verified, engA.RunRoundAsync(cloud, acct, allowCreateVault: true).GetAwaiter().GetResult().Kind, "初始化云库应成功");

                    // 模拟一个与 rBase 并发且已触发 ConflictSets 的旧记录（例如云端 Remove vs 本地编辑），并清空 Outbox（0 待发）。
                    var pEdit = pBase with { Content = "local-valuable-edit", UpdatedAt = now.AddMinutes(-10) }; // 故意设更早时间验证不看时钟！
                    var rEdit = new SyncRevision(1, vaultId, SyncEntityType.Card, "c1", "r-local-edit", [rBase.RevisionId], "op-edit", "devA", now.AddMinutes(-10), SyncRevisionKind.Put, pEdit, null, SyncCanonical.ComputePayloadHash(SyncRevisionKind.Put, SyncEntityType.Card, pEdit, null));
                    var rRem = new SyncRevision(1, vaultId, SyncEntityType.Card, "c1", "r-remote-rem", [rBase.RevisionId], "op-rem", "devB", now.AddMinutes(1), SyncRevisionKind.Remove, null, null, SyncCanonical.ComputePayloadHash(SyncRevisionKind.Remove, SyncEntityType.Card, null, null));

                    var fakeCommit = new SyncCommit(1, vaultId, 99, "dummy", "b-u01", [], "d-u01", now);
                    libA.ApplyRemoteBatch(vaultId, libA.Identity.AccountFingerprint, fakeCommit, [rEdit], new Dictionary<string, byte[]>());
                    libA.ApplyRemoteBatch(vaultId, libA.Identity.AccountFingerprint, fakeCommit with { Seq = 100 }, [rRem], new Dictionary<string, byte[]>());

                    // 强制确认 2.1.7 前置条件真实存在：1 条冲突、0 待发！
                    CheckSuite.Equal(1, libA.GetOpenConflicts().Length, "前置条件：必须存在 1 条旧冲突");
                    CheckSuite.Equal(0, libA.GetPendingOutbox().Length, "前置条件：待发队列必须为 0");
                }

                // 模拟升级 2.1.8 直接重启并运行同步（云端没有任何新提交！）。
                using (var libA2 = new SqliteNoteLibrary(dirA))
                {
                    var auto = libA2.AutoResolveConflicts();
                    CheckSuite.Equal(1, auto.ResolvedCount, "必须自动解决 1 条旧冲突");
                    CheckSuite.Equal(0, libA2.GetOpenConflicts().Length, "解决后开放冲突必须为 0");
                    if (libA2.GetById("c1") != null)
                        throw new InvalidOperationException("原卡 c1 已被 Remove，绝不能复活");
                    if (!libA2.GetCurrentCards().Any(c => c.Content == "local-valuable-edit"))
                        throw new InvalidOperationException("有效编辑必须作为新卡保留");

                    // 再次重启并重复执行，绝不能重复生成第二份副本或再出冲突！
                    var countAfterFirst = libA2.GetCurrentCards().Length;
                    var auto2 = libA2.AutoResolveConflicts();
                    CheckSuite.Equal(0, auto2.ResolvedCount, "重复执行不得再有待解决冲突");
                    CheckSuite.Equal(countAfterFirst, libA2.GetCurrentCards().Length, "重复执行不得产生第二份副本");
                }

                // 验证处理完成后可以继续正常双向同步。
                using (var libB = new SqliteNoteLibrary(dirB, MakeIdentity("sB", acct, vaultId, "devB")))
                {
                    var engB = new SqliteSyncEngine(libB);
                    var bRes = engB.RunRoundAsync(cloud, acct).GetAwaiter().GetResult();
                    CheckSuite.Equal(SyncResultKind.Verified, bRes.Kind, "B 同步应成功");
                    libB.ExecuteCommand(new NoteWriteCommand("op-b-new", NoteCommandKind.PutCard, "c-after", [],
                        new CardSyncPayload("after-heal-sync", [], [], "B", now, now, false, false, false, null), null, SyncRevisionKind.Put, now));
                    CheckSuite.Equal(SyncResultKind.Verified, engB.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "B 新增后上传应成功");
                }
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        // D02 + E01: 双删合并（Remove > Trash）、同内容去重、PinTag 确定性胜出。
        checks.Run("stage218-d02-e01-same-content-dual-delete-and-pintag", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-218-e01-" + Guid.NewGuid().ToString("N"));
            try
            {
                var acct = "e01@example.invalid";
                var vaultId = "v-218-e01";
                var now = DateTimeOffset.UtcNow;
                using var lib = new SqliteNoteLibrary(Path.Combine(root, "lib"), MakeIdentity("s1", acct, vaultId, "devA"));
                var fp = lib.Identity.AccountFingerprint;

                // 同内容并发编辑 → 合并为 1 份，零多余副本！
                var sha = lib.SaveBlob(OnePixelPng, ".png");
                var pSame = new CardSyncPayload("same-text", [$"assets/{sha}.png"], [new SyncAssetRef(sha, OnePixelPng.Length, ".png", $"assets/{sha}.png")], "src", now, now, false, false, false, null);
                var rBase = lib.ExecuteCommand(new NoteWriteCommand("op-0", NoteCommandKind.PutCard, "same1", [], pSame with { Content = "init" }, null, SyncRevisionKind.Put, now));
                var rA = new SyncRevision(1, vaultId, SyncEntityType.Card, "same1", "r-same-a", [rBase.RevisionId], "op-a", "devA", now.AddMinutes(1), SyncRevisionKind.Put, pSame, null, SyncCanonical.ComputePayloadHash(SyncRevisionKind.Put, SyncEntityType.Card, pSame, null));
                var rB = new SyncRevision(1, vaultId, SyncEntityType.Card, "same1", "r-same-b", [rBase.RevisionId], "op-b", "devB", now.AddMinutes(5), SyncRevisionKind.Put, pSame with { UpdatedAt = now.AddMinutes(5) }, null, SyncCanonical.ComputePayloadHash(SyncRevisionKind.Put, SyncEntityType.Card, pSame with { UpdatedAt = now.AddMinutes(5) }, null));
                var blobs = new Dictionary<string, byte[]> { [sha] = OnePixelPng };
                lib.ApplyRemoteBatch(vaultId, fp, new SyncCommit(1, vaultId, 1, "", "b1", [], "d1", now), [rA], blobs);
                lib.ApplyRemoteBatch(vaultId, fp, new SyncCommit(1, vaultId, 2, "", "b2", [], "d2", now), [rB], blobs);

                // Trash + Remove 并发 → Remove 胜出，0 残留，0 副本！
                var rTrash = new SyncRevision(1, vaultId, SyncEntityType.Card, "del1", "r-del-trash", [], "op-t", "devA", now, SyncRevisionKind.Trash, pSame with { IsDeleted = true, DeletedAt = now }, null, SyncCanonical.ComputePayloadHash(SyncRevisionKind.Trash, SyncEntityType.Card, pSame with { IsDeleted = true, DeletedAt = now }, null));
                var rRem = new SyncRevision(1, vaultId, SyncEntityType.Card, "del1", "r-del-rem", [], "op-r", "devB", now.AddMinutes(-1), SyncRevisionKind.Remove, null, null, SyncCanonical.ComputePayloadHash(SyncRevisionKind.Remove, SyncEntityType.Card, null, null));
                lib.ApplyRemoteBatch(vaultId, fp, new SyncCommit(1, vaultId, 3, "", "b3", [], "d3", now), [rTrash], blobs);
                lib.ApplyRemoteBatch(vaultId, fp, new SyncCommit(1, vaultId, 4, "", "b4", [], "d4", now), [rRem], blobs);

                // PinTag 并发 → 按修订 ID 稳定胜出，不产生卡片。
                var pPin1 = new PinTagPayload("work", true);
                var pPin2 = new PinTagPayload("work", false);
                var rp1 = new SyncRevision(1, vaultId, SyncEntityType.PinTag, "work", "r-pin-a", [], "op-p1", "devA", now, SyncRevisionKind.PinTag, null, pPin1, SyncCanonical.ComputePayloadHash(SyncRevisionKind.PinTag, SyncEntityType.PinTag, null, pPin1));
                var rp2 = new SyncRevision(1, vaultId, SyncEntityType.PinTag, "work", "r-pin-b", [], "op-p2", "devB", now.AddMinutes(2), SyncRevisionKind.PinTag, null, pPin2, SyncCanonical.ComputePayloadHash(SyncRevisionKind.PinTag, SyncEntityType.PinTag, null, pPin2));
                lib.ApplyRemoteBatch(vaultId, fp, new SyncCommit(1, vaultId, 5, "", "b5", [], "d5", now), [rp1], new Dictionary<string, byte[]>());
                lib.ApplyRemoteBatch(vaultId, fp, new SyncCommit(1, vaultId, 6, "", "b6", [], "d6", now), [rp2], new Dictionary<string, byte[]>());

                var res = lib.AutoResolveConflicts();
                CheckSuite.Equal(0, res.RemainingConflicts, "全部冲突必须自动清零");
                CheckSuite.Equal(0, res.CreatedCopiesCount, "同内容编辑、双删和标签冲突均不应创建任何副本");
                CheckSuite.Equal("same-text", lib.GetById("same1")?.Content, "同内容编辑保留唯一卡片");
                if (lib.GetById("del1") != null)
                    throw new InvalidOperationException("Trash 与 Remove 并发必须以 Remove 胜出且无残留");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        // 2.1.8 复验回归：跨设备不重复生成副本 + 新设备 C 在并发彻底删除后完整同步（不报 IntegrityBlocked）。
        checks.Run("stage218-abc-no-duplicate-copy-and-fresh-device-after-delete-conflicts", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-218-abc-" + Guid.NewGuid().ToString("N"));
            try
            {
                var acct = "abc@example.invalid";
                var now = DateTimeOffset.UtcNow;

                // 场景 1: A 离线彻删，B 修改并先同步 → A 上线 → B 再同步 → C 全新接入。
                // 断言：A/B/C 三端均 Verified、原卡消失、“edited-by-B” 恰好 1 份！
                {
                    var cloud = new InMemoryCloudNoteStore();
                    var vid = "v-abc-1";
                    using var a = new SqliteNoteLibrary(Path.Combine(root, "s1a"), MakeIdentity("s1a", acct, vid, "devA"));
                    using var b = new SqliteNoteLibrary(Path.Combine(root, "s1b"), MakeIdentity("s1b", acct, vid, "devB"));
                    using var c = new SqliteNoteLibrary(Path.Combine(root, "s1c"), MakeIdentity("s1c", acct, vid, "devC"));
                    var ea = new SqliteSyncEngine(a);
                    var eb = new SqliteSyncEngine(b);
                    var ec = new SqliteSyncEngine(c);

                    var p0 = new CardSyncPayload("base", [], [], "src", now, now, false, false, false, null);
                    var r0 = a.ExecuteCommand(new NoteWriteCommand("op0", NoteCommandKind.PutCard, "c1", [], p0, null, SyncRevisionKind.Put, now));
                    CheckSuite.Equal(SyncResultKind.Verified, ea.RunRoundAsync(cloud, acct, allowCreateVault: true).GetAwaiter().GetResult().Kind, "s1 A init");
                    CheckSuite.Equal(SyncResultKind.Verified, eb.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "s1 B init");

                    // A 离线彻删并清理 v2 正文；B 修改并先推。
                    a.ExecuteCommand(new NoteWriteCommand("op-a-rem", NoteCommandKind.RemoveCard, "c1", [r0.RevisionId], null, null, SyncRevisionKind.Remove, now.AddSeconds(1)));
                    a.PurgeCardLocalContentAndQueueCloudCleanup("c1");
                    b.ExecuteCommand(new NoteWriteCommand("op-b-edit", NoteCommandKind.PutCard, "c1", [r0.RevisionId], p0 with { Content = "edited-by-B", UpdatedAt = now.AddSeconds(2) }, null, SyncRevisionKind.Put, now.AddSeconds(2)));
                    CheckSuite.Equal(SyncResultKind.Verified, eb.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "s1 B push edit");

                    CheckSuite.Equal(SyncResultKind.Verified, ea.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "s1 A sync after B");
                    CheckSuite.Equal(SyncResultKind.Verified, eb.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "s1 B resync");
                    CheckSuite.Equal(SyncResultKind.Verified, ea.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "s1 A resync");
                    CheckSuite.Equal(SyncResultKind.Verified, ec.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "s1 C fresh sync");

                    CheckSuite.Equal(1, a.GetCurrentCards().Count(x => x.Content == "edited-by-B"), "A 端独立修改必须恰好 1 份");
                    CheckSuite.Equal(1, b.GetCurrentCards().Count(x => x.Content == "edited-by-B"), "B 端独立修改必须恰好 1 份");
                    CheckSuite.Equal(1, c.GetCurrentCards().Count(x => x.Content == "edited-by-B"), "C 端独立修改必须恰好 1 份");
                    if (a.GetById("c1") != null || b.GetById("c1") != null || c.GetById("c1") != null)
                        throw new InvalidOperationException("原卡 c1 已被彻删，A/B/C 均不得出现");
                }

                // 场景 2: 两台电脑同时彻底删除 → C 全新接入必须 Verified 且 0 卡 0 冲突！
                {
                    var cloud = new InMemoryCloudNoteStore();
                    var vid = "v-abc-2";
                    using var a = new SqliteNoteLibrary(Path.Combine(root, "s2a"), MakeIdentity("s2a", acct, vid, "devA"));
                    using var b = new SqliteNoteLibrary(Path.Combine(root, "s2b"), MakeIdentity("s2b", acct, vid, "devB"));
                    using var c = new SqliteNoteLibrary(Path.Combine(root, "s2c"), MakeIdentity("s2c", acct, vid, "devC"));
                    var ea = new SqliteSyncEngine(a);
                    var eb = new SqliteSyncEngine(b);
                    var ec = new SqliteSyncEngine(c);

                    var p0 = new CardSyncPayload("both-del", [], [], "src", now, now, false, false, false, null);
                    var r0 = a.ExecuteCommand(new NoteWriteCommand("op0", NoteCommandKind.PutCard, "c2", [], p0, null, SyncRevisionKind.Put, now));
                    ea.RunRoundAsync(cloud, acct, allowCreateVault: true).GetAwaiter().GetResult();
                    eb.RunRoundAsync(cloud, acct).GetAwaiter().GetResult();

                    a.ExecuteCommand(new NoteWriteCommand("op-a-del", NoteCommandKind.RemoveCard, "c2", [r0.RevisionId], null, null, SyncRevisionKind.Remove, now.AddSeconds(1)));
                    a.PurgeCardLocalContentAndQueueCloudCleanup("c2");
                    b.ExecuteCommand(new NoteWriteCommand("op-b-del", NoteCommandKind.RemoveCard, "c2", [r0.RevisionId], null, null, SyncRevisionKind.Remove, now.AddSeconds(2)));
                    b.PurgeCardLocalContentAndQueueCloudCleanup("c2");

                    CheckSuite.Equal(SyncResultKind.Verified, ea.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "s2 A del");
                    CheckSuite.Equal(SyncResultKind.Verified, eb.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "s2 B del");
                    CheckSuite.Equal(SyncResultKind.Verified, ec.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "s2 C fresh sync");
                    CheckSuite.Equal(0, c.GetCurrentCards().Length, "s2 C 必须为 0 卡");
                    CheckSuite.Equal(0, c.GetOpenConflicts().Length, "s2 C 必须为 0 冲突");
                }
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        // 2.1.8-delete-fix D01: T 后立即 R（两步间不跑同步），B 未作任何修改 → A/B/C 均不得复活原文 base！
        checks.Run("stage218-d01-trash-then-immediate-remove-no-zombie-copy", () =>
        {
            for (var run = 0; run < 5; run++)
            {
                var root = Path.Combine(Path.GetTempPath(), $"qbox-218-d01-{run}-" + Guid.NewGuid().ToString("N"));
                try
                {
                    var acct = "d01@example.invalid";
                    var vid = $"v-d01-{run}";
                    var now = DateTimeOffset.UtcNow;
                    var cloud = new InMemoryCloudNoteStore();

                    using var a = new SqliteNoteLibrary(Path.Combine(root, "a"), MakeIdentity("sA", acct, vid, "devA"));
                    using var b = new SqliteNoteLibrary(Path.Combine(root, "b"), MakeIdentity("sB", acct, vid, "devB"));
                    using var c = new SqliteNoteLibrary(Path.Combine(root, "c"), MakeIdentity("sC", acct, vid, "devC"));
                    var ea = new SqliteSyncEngine(a);
                    var eb = new SqliteSyncEngine(b);
                    var ec = new SqliteSyncEngine(c);

                    // 1. A 创建 P("base") → 上传 → B 拉取。
                    var p = new CardSyncPayload("base", [], [], "src", now, now, false, false, false, null);
                    var rP = a.ExecuteCommand(new NoteWriteCommand("op-p", NoteCommandKind.PutCard, "c1", [], p, null, SyncRevisionKind.Put, now));
                    CheckSuite.Equal(SyncResultKind.Verified, ea.RunRoundAsync(cloud, acct, allowCreateVault: true).GetAwaiter().GetResult().Kind, "d01 A init");
                    CheckSuite.Equal(SyncResultKind.Verified, eb.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "d01 B init");
                    CheckSuite.Equal("base", b.GetById("c1")?.Content, "d01 B baseline");

                    // 2. A 执行移入回收站 T，立即执行彻底删除 R（中间不跑同步！）。
                    var rT = a.ExecuteCommand(new NoteWriteCommand("op-t", NoteCommandKind.TrashCard, "c1", [rP.RevisionId], p with { IsDeleted = true, DeletedAt = now.AddSeconds(1) }, null, SyncRevisionKind.Trash, now.AddSeconds(1)));
                    var publishedTips = a.GetLastPublishedTipIds("c1");
                    var rR = a.ExecuteCommand(new NoteWriteCommand("op-r", NoteCommandKind.RemoveCard, "c1", publishedTips, null, null, SyncRevisionKind.Remove, now.AddSeconds(2)));
                    a.PurgeCardLocalContentAndQueueCloudCleanup("c1");

                    // 断言 A 在联网前仅有一个有效 Remove 头，待发中不含 T，且 R 直接指向 P。
                    var aTipsBeforeSync = a.GetCurrentTipIds("c1");
                    CheckSuite.Equal(1, aTipsBeforeSync.Length, $"d01[{run}] A 联网前应仅 1 个有效头，实际={string.Join(",", aTipsBeforeSync)} (T={rT.RevisionId}, R={rR.RevisionId})");
                    CheckSuite.Equal(rR.RevisionId, aTipsBeforeSync[0], $"d01[{run}] A 唯一头应为 R");
                    if (a.GetPendingOutbox().Any(x => x.RevisionId == rT.RevisionId))
                        throw new InvalidOperationException($"d01[{run}] A 待发中不应包含已折叠的 T");

                    // 3. A → B → A → B → A 依次同步，C 首次接入。
                    CheckSuite.Equal(SyncResultKind.Verified, ea.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "d01 A1");
                    CheckSuite.Equal(SyncResultKind.Verified, eb.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "d01 B1");
                    CheckSuite.Equal(SyncResultKind.Verified, ea.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "d01 A2");
                    CheckSuite.Equal(SyncResultKind.Verified, eb.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "d01 B2");
                    CheckSuite.Equal(SyncResultKind.Verified, ea.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "d01 A3");
                    CheckSuite.Equal(SyncResultKind.Verified, ec.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "d01 C1");

                    CheckSuite.Equal(0, a.GetCurrentCards().Length, $"d01[{run}] A 必须为 0 卡");
                    CheckSuite.Equal(0, b.GetCurrentCards().Length, $"d01[{run}] B 必须为 0 卡");
                    CheckSuite.Equal(0, c.GetCurrentCards().Length, $"d01[{run}] C 必须为 0 卡");
                }
                finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            }
        });

        // D04: A 连续彻底删除，B 仅置顶或归档（未改正文与图片）→ 不生成任何副本！
        checks.Run("stage218-d04-pin-or-archive-vs-delete-no-copy", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-218-d04-" + Guid.NewGuid().ToString("N"));
            try
            {
                var acct = "d04@example.invalid";
                var vid = "v-d04";
                var now = DateTimeOffset.UtcNow;
                var cloud = new InMemoryCloudNoteStore();

                using var a = new SqliteNoteLibrary(Path.Combine(root, "a"), MakeIdentity("sA", acct, vid, "devA"));
                using var b = new SqliteNoteLibrary(Path.Combine(root, "b"), MakeIdentity("sB", acct, vid, "devB"));
                var ea = new SqliteSyncEngine(a);
                var eb = new SqliteSyncEngine(b);

                var p = new CardSyncPayload("pin-only-base", [], [], "src", now, now, false, false, false, null);
                var rP = a.ExecuteCommand(new NoteWriteCommand("op-p", NoteCommandKind.PutCard, "c1", [], p, null, SyncRevisionKind.Put, now));
                CheckSuite.Equal(SyncResultKind.Verified, ea.RunRoundAsync(cloud, acct, allowCreateVault: true).GetAwaiter().GetResult().Kind, "d04 A init");
                CheckSuite.Equal(SyncResultKind.Verified, eb.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "d04 B init");

                // A 离线 T 后立即 R（并先上传 R）；B 离线仅置顶（正文/来源/附件完全不变）。
                a.ExecuteCommand(new NoteWriteCommand("op-t", NoteCommandKind.TrashCard, "c1", [rP.RevisionId], p with { IsDeleted = true, DeletedAt = now.AddSeconds(1) }, null, SyncRevisionKind.Trash, now.AddSeconds(1)));
                a.ExecuteCommand(new NoteWriteCommand("op-r", NoteCommandKind.RemoveCard, "c1", a.GetLastPublishedTipIds("c1"), null, null, SyncRevisionKind.Remove, now.AddSeconds(2)));
                a.PurgeCardLocalContentAndQueueCloudCleanup("c1");
                CheckSuite.Equal(SyncResultKind.Verified, ea.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "d04 A push delete");

                b.ExecuteCommand(new NoteWriteCommand("op-pin", NoteCommandKind.PutCard, "c1", [rP.RevisionId], p with { IsPinned = true, UpdatedAt = now.AddSeconds(3) }, null, SyncRevisionKind.Put, now.AddSeconds(3)));
                CheckSuite.Equal(SyncResultKind.Verified, eb.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "d04 B sync");
                CheckSuite.Equal(0, b.GetCurrentCards().Length, "d04 B 仅置顶遇到删除不得生成副本");
                CheckSuite.Equal(0, b.GetOpenConflicts().Length, "d04 B 不应残留开放冲突");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        // 2.5.6: 远端永久删除经 AutoResolveConflicts 胜出后清理原卡本地历史，保留冲突副本与对照卡历史。
        checks.Run("stage218-remote-remove-cleans-local-history-and-keeps-conflict-copy", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-256-rr-" + Guid.NewGuid().ToString("N"));
            try
            {
                var acct = "rr256@example.invalid";
                var vid = "v-rr-256";
                var now = DateTimeOffset.UtcNow;
                var cloud = new InMemoryCloudNoteStore();
                var dirA = Path.Combine(root, "a");
                var dirB = Path.Combine(root, "b");

                using var a = new SqliteNoteLibrary(dirA, MakeIdentity("sA", acct, vid, "devA"));
                using var b = new SqliteNoteLibrary(dirB, MakeIdentity("sB", acct, vid, "devB"));
                var ea = new SqliteSyncEngine(a);
                var eb = new SqliteSyncEngine(b);

                var p1 = new CardSyncPayload("orig-c1", [], [], "src", now, now, false, false, false, null);
                var pKeep = new CardSyncPayload("orig-keep", [], [], "src", now, now, false, false, false, null);
                var r1 = a.ExecuteCommand(new NoteWriteCommand("op-c1", NoteCommandKind.PutCard, "c1", [], p1, null, SyncRevisionKind.Put, now));
                a.ExecuteCommand(new NoteWriteCommand("op-keep", NoteCommandKind.PutCard, "cKeep", [], pKeep, null, SyncRevisionKind.Put, now));
                CheckSuite.Equal(SyncResultKind.Verified, ea.RunRoundAsync(cloud, acct, allowCreateVault: true).GetAwaiter().GetResult().Kind, "rr256 A init");
                CheckSuite.Equal(SyncResultKind.Verified, eb.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "rr256 B init");

                // 在 B 目录写入 c1 与 cKeep 的本地历史文件，先确认存在。
                var historyB = new LocalNoteHistoryStore(dirB);
                historyB.RecordIfChanged(b.GetById("c1")!, now);
                historyB.RecordIfChanged(b.GetById("cKeep")!, now);
                var c1HistoryPath = Path.Combine(dirB, "local-history", "c1.json");
                var keepHistoryPath = Path.Combine(dirB, "local-history", "cKeep.json");
                if (!File.Exists(c1HistoryPath) || !File.Exists(keepHistoryPath))
                    throw new InvalidOperationException("前置条件：B 端本地历史文件未创建");
                var keepHistoryBefore = File.ReadAllText(keepHistoryPath);

                // A 离线彻底删除 c1 并上传；B 离线修改 c1 正文制造并发冲突。
                a.ExecuteCommand(new NoteWriteCommand("op-a-rem", NoteCommandKind.RemoveCard, "c1", [r1.RevisionId], null, null, SyncRevisionKind.Remove, now.AddSeconds(1)));
                a.PurgeCardLocalContentAndQueueCloudCleanup("c1");
                CheckSuite.Equal(SyncResultKind.Verified, ea.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "rr256 A push remove");

                b.ExecuteCommand(new NoteWriteCommand("op-b-edit", NoteCommandKind.PutCard, "c1", [r1.RevisionId], p1 with { Content = "b-conflict-edit", UpdatedAt = now.AddSeconds(2) }, null, SyncRevisionKind.Put, now.AddSeconds(2)));
                CheckSuite.Equal(SyncResultKind.Verified, eb.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "rr256 B sync conflict");

                if (b.GetById("c1") != null)
                    throw new InvalidOperationException("原卡 c1 已被 Remove 胜出，不得残留");
                if (File.Exists(c1HistoryPath))
                    throw new InvalidOperationException("AutoResolveConflicts 裁决 Remove 胜出后，原卡 c1 本地历史文件应已清理");
                if (!b.GetCurrentCards().Any(c => c.Content == "b-conflict-edit"))
                    throw new InvalidOperationException("B 端并发编辑冲突副本必须保留");
                CheckSuite.Equal("orig-keep", b.GetById("cKeep")?.Content, "对照卡 cKeep 必须保留");
                if (!File.Exists(keepHistoryPath) || File.ReadAllText(keepHistoryPath) != keepHistoryBefore)
                    throw new InvalidOperationException("对照卡 cKeep 的本地历史文件不得被误删或修改");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        await Task.CompletedTask;
    }
}
