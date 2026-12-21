using QBox.Core.Notes;
using QBox.Core.Notes.Sync;
using QBox.Notes.Storage;

namespace QBox.Checks;

/// <summary>
/// QBox 2.1.4 第三阶段模拟云与故障注入回归：覆盖 3-01～3-08（真机双机项另在验收表中如实标记待测）。
/// </summary>
internal static class Stage3BidirectionalSyncChecks
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");

    private static NoteLibraryIdentity MakeIdentity(string storeId, string account, string vaultId, string deviceId) =>
        new(storeId, SyncCanonical.ComputeAccountFingerprint(account), SyncCanonical.MaskAccount(account),
            vaultId, deviceId, deviceId, 0, 1, false, DateTimeOffset.UtcNow);

    public static async Task RunAsync(CheckSuite checks)
    {
        // 3-01 + 3-08: 冷启动、401/403/409/缺 vault.json、跨账号拒同步且零上传。
        checks.Run("stage3-301-308-vault-probe-auth-and-account-guard", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-s3-301-" + Guid.NewGuid().ToString("N"));
            try
            {
                var alice = "alice@example.invalid";
                var bob = "bob@example.invalid";
                using var libA = new SqliteNoteLibrary(Path.Combine(root, "a"), MakeIdentity("sA", alice, "v1", "devA"));
                var engine = new SqliteSyncEngine(libA);
                var cloud = new InMemoryCloudNoteStore();

                // 未允许创建时，缺失 vault.json 不得自动上传。
                var detached = engine.RunRoundAsync(cloud, alice, allowCreateVault: false).GetAwaiter().GetResult();
                CheckSuite.Equal(SyncResultKind.Detached, detached.Kind, "未确认建库不得自动上传");
                CheckSuite.Equal(0, cloud.PutRequests, "Detached 状态必须零 PUT");

                // 跨账号拒同步。
                var mismatch = engine.RunRoundAsync(cloud, bob, allowCreateVault: true).GetAwaiter().GetResult();
                CheckSuite.Equal(SyncResultKind.Unauthorized, mismatch.Kind, "账号不匹配必须拒绝同步");
                CheckSuite.Equal(0, cloud.PutRequests, "跨账号必须零 PUT");

                // 401 探测异常不得视为空库。
                cloud.OnGetFault = _ => new CloudGetResult(CloudGetStatus.AuthError, 401);
                var authErr = engine.RunRoundAsync(cloud, alice, allowCreateVault: true).GetAwaiter().GetResult();
                CheckSuite.Equal(SyncResultKind.Unauthorized, authErr.Kind, "401 必须返回 Unauthorized");
                cloud.OnGetFault = null;

                // 允许创建后冷启动成功。
                var ok = engine.RunRoundAsync(cloud, alice, allowCreateVault: true).GetAwaiter().GetResult();
                CheckSuite.Equal(SyncResultKind.Verified, ok.Kind, "允许创建后应返回 Verified");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        // 3-02: A 新增带图与待办 → B 读取并修改 → A 读回，双端正文、图片摘要和待办一致。
        checks.Run("stage3-302-bidirectional-image-and-todo", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-s3-302-" + Guid.NewGuid().ToString("N"));
            try
            {
                var acct = "alice@example.invalid";
                var cloud = new InMemoryCloudNoteStore();
                using var libA = new SqliteNoteLibrary(Path.Combine(root, "a"), MakeIdentity("sA", acct, "v-302", "devA"));
                using var libB = new SqliteNoteLibrary(Path.Combine(root, "b"), MakeIdentity("sB", acct, "v-302", "devB"));
                var engA = new SqliteSyncEngine(libA);
                var engB = new SqliteSyncEngine(libB);

                var now = DateTimeOffset.UtcNow;
                var sha = libA.SaveBlob(OnePixelPng, ".png");
                var p1 = new CardSyncPayload("- [ ] task 1", [$"assets/{sha}.png"], [new SyncAssetRef(sha, OnePixelPng.Length, ".png", $"assets/{sha}.png")], "A", now, now, false, false, false, null);
                var r1 = libA.ExecuteCommand(new NoteWriteCommand("op-a1", NoteCommandKind.PutCard, "c1", [], p1, null, SyncRevisionKind.Put, now));

                var resA1 = engA.RunRoundAsync(cloud, acct, allowCreateVault: true).GetAwaiter().GetResult();
                CheckSuite.Equal(SyncResultKind.Verified, resA1.Kind, "A 首轮上传应 Verified");

                var resB1 = engB.RunRoundAsync(cloud, acct).GetAwaiter().GetResult();
                CheckSuite.Equal(SyncResultKind.Verified, resB1.Kind, "B 首次拉取应 Verified");
                CheckSuite.Equal("- [ ] task 1", libB.GetById("c1")?.Content, "B 正文应与 A 一致");
                var bBlob = libB.GetVerifiedBlob(sha);
                if (bBlob == null || !bBlob.AsSpan().SequenceEqual(OnePixelPng))
                    throw new InvalidOperationException("B 图片 BLOB 必须与 A 逐字节一致");

                // B 修改待办为完成，A 读回。
                var p2 = p1 with { Content = "- [x] task 1", UpdatedAt = now.AddMinutes(1) };
                libB.ExecuteCommand(new NoteWriteCommand("op-b1", NoteCommandKind.PutCard, "c1", [r1.RevisionId], p2, null, SyncRevisionKind.Put, now.AddMinutes(1)));
                CheckSuite.Equal(SyncResultKind.Verified, engB.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "B 上传修改应 Verified");
                CheckSuite.Equal(SyncResultKind.Verified, engA.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "A 回读应 Verified");
                CheckSuite.Equal("- [x] task 1", libA.GetById("c1")?.Content, "A 应读回 B 的最新修改");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        // 3-03 + 3-04: 并发编辑（v2 vs v3）及删除撞编辑，保留双方分支并标记 NeedsReview，绝不覆盖。
        checks.Run("stage3-303-304-concurrent-conflict-and-delete-vs-edit", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-s3-303-" + Guid.NewGuid().ToString("N"));
            try
            {
                var acct = "alice@example.invalid";
                var cloud = new InMemoryCloudNoteStore();
                using var libA = new SqliteNoteLibrary(Path.Combine(root, "a"), MakeIdentity("sA", acct, "v-303", "devA"));
                using var libB = new SqliteNoteLibrary(Path.Combine(root, "b"), MakeIdentity("sB", acct, "v-303", "devB"));
                var engA = new SqliteSyncEngine(libA);
                var engB = new SqliteSyncEngine(libB);

                var now = DateTimeOffset.UtcNow;
                var pBase = new CardSyncPayload("v1", [], [], "base", now, now, false, false, false, null);
                var rBase = libA.ExecuteCommand(new NoteWriteCommand("op-base", NoteCommandKind.PutCard, "c1", [], pBase, null, SyncRevisionKind.Put, now));
                engA.RunRoundAsync(cloud, acct, allowCreateVault: true).GetAwaiter().GetResult();
                engB.RunRoundAsync(cloud, acct).GetAwaiter().GetResult();

                // A 离线编辑为 v2，B 从 v1 编辑为 v3 并先推上云。
                libA.ExecuteCommand(new NoteWriteCommand("op-a2", NoteCommandKind.PutCard, "c1", [rBase.RevisionId], pBase with { Content = "v2-from-A", UpdatedAt = now.AddMinutes(1) }, null, SyncRevisionKind.Put, now.AddMinutes(1)));
                libB.ExecuteCommand(new NoteWriteCommand("op-b3", NoteCommandKind.PutCard, "c1", [rBase.RevisionId], pBase with { Content = "v3-from-B", UpdatedAt = now.AddMinutes(2) }, null, SyncRevisionKind.Put, now.AddMinutes(2)));
                CheckSuite.Equal(SyncResultKind.Verified, engB.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "B 上传 v3 应 Verified");

                // A 上线拉取 v3 → 2.1.8 自动保留两份版本（零人工确认、0 开放冲突、直接 Verified）。
                var resA = engA.RunRoundAsync(cloud, acct).GetAwaiter().GetResult();
                CheckSuite.Equal(SyncResultKind.Verified, resA.Kind, "2.1.8 并发编辑应自动保留两份并返回 Verified");
                CheckSuite.Equal(0, libA.GetOpenConflicts().Length, "自动处理后不应残留开放冲突");
                var cardsAfter = libA.GetCurrentCards().Select(c => c.Content).ToHashSet(StringComparer.Ordinal);
                if (!cardsAfter.Contains("v2-from-A") || !cardsAfter.Contains("v3-from-B"))
                    throw new InvalidOperationException("并发编辑两份内容必须全部保留可读");

                // 重复同步不得再生成第三份副本。
                CheckSuite.Equal(SyncResultKind.Verified, engA.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "重复同步应保持 Verified");
                CheckSuite.Equal(2, libA.GetCurrentCards().Length, "重复同步不得产生多余副本");

                // 3-04: 删除撞编辑——原卡遵从 Trash，独立编辑自动另存新卡（零人工确认）。
                var cloud2 = new InMemoryCloudNoteStore();
                using var delA = new SqliteNoteLibrary(Path.Combine(root, "delA"), MakeIdentity("sdA", acct, "v-del", "devA"));
                using var delB = new SqliteNoteLibrary(Path.Combine(root, "delB"), MakeIdentity("sdB", acct, "v-del", "devB"));
                var eDelA = new SqliteSyncEngine(delA);
                var eDelB = new SqliteSyncEngine(delB);
                var rD1 = delA.ExecuteCommand(new NoteWriteCommand("op-del-base", NoteCommandKind.PutCard, "dx", [], pBase with { Content = "dx-v1" }, null, SyncRevisionKind.Put, now));
                eDelA.RunRoundAsync(cloud2, acct, allowCreateVault: true).GetAwaiter().GetResult();
                eDelB.RunRoundAsync(cloud2, acct).GetAwaiter().GetResult();
                delA.ExecuteCommand(new NoteWriteCommand("op-del-trash", NoteCommandKind.TrashCard, "dx", [rD1.RevisionId], pBase with { Content = "dx-v1", IsDeleted = true, DeletedAt = now.AddMinutes(1) }, null, SyncRevisionKind.Trash, now.AddMinutes(1)));
                delB.ExecuteCommand(new NoteWriteCommand("op-del-edit", NoteCommandKind.PutCard, "dx", [rD1.RevisionId], pBase with { Content = "dx-edited-by-B", UpdatedAt = now.AddMinutes(1) }, null, SyncRevisionKind.Put, now.AddMinutes(1)));
                eDelA.RunRoundAsync(cloud2, acct).GetAwaiter().GetResult();
                var resDelB = eDelB.RunRoundAsync(cloud2, acct).GetAwaiter().GetResult();
                CheckSuite.Equal(SyncResultKind.Verified, resDelB.Kind, "2.1.8 删除撞编辑应自动处理并返回 Verified");
                CheckSuite.Equal(0, delB.GetOpenConflicts().Length, "删除撞编辑自动处理后不应残留开放冲突");
                if (delB.GetById("dx")?.IsDeleted != true)
                    throw new InvalidOperationException("原卡 dx 必须遵从 Trash");
                if (!delB.GetCurrentCards().Any(c => !c.IsDeleted && c.Content == "dx-edited-by-B"))
                    throw new InvalidOperationException("B 的独立修改必须另存为可读的新卡");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        // 3-05 + 3-06 + 3-07: 响应丢失恢复、缺失/篡改提交冻结成功时间、离线/429 保留待发队列。
        checks.Run("stage3-305-306-307-lost-response-integrity-and-rate-limit", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-s3-306-" + Guid.NewGuid().ToString("N"));
            try
            {
                var acct = "alice@example.invalid";
                var cloud = new InMemoryCloudNoteStore();
                using var libA = new SqliteNoteLibrary(Path.Combine(root, "a"), MakeIdentity("sA", acct, "v-306", "devA"));
                var engA = new SqliteSyncEngine(libA);
                var now = DateTimeOffset.UtcNow;

                // 3-05: 服务端已写入 commit #1，但客户端收到超时（丢响应）→ 自动核查原槽位并确认出队。
                libA.ExecuteCommand(new NoteWriteCommand("op-1", NoteCommandKind.PutCard, "c1", [], new CardSyncPayload("lost-resp", [], [], "A", now, now, false, false, false, null), null, SyncRevisionKind.Put, now));
                var lostOnce = true;
                cloud.LoseResponseAfterPut = path =>
                {
                    if (lostOnce && path.Contains("/v2/commits/", StringComparison.Ordinal)) { lostOnce = false; return true; }
                    return false;
                };
                var resLost = engA.RunRoundAsync(cloud, acct, allowCreateVault: true).GetAwaiter().GetResult();
                CheckSuite.Equal(SyncResultKind.Verified, resLost.Kind, "丢响应后核查原槽位应完成确认并返回 Verified");
                CheckSuite.Equal(0, libA.GetPendingOutbox().Length, "确认后待发队列应为空");
                var savedVerifiedAt = libA.GetCheckpoint().LastVerifiedAt;

                // 3-06: 删除远端尾部提交 → 必须返回 IntegrityBlocked 且冻结 LastVerifiedAt。
                var commit1 = cloud.AllObjectPaths().First(p => p.Contains("/v2/commits/", StringComparison.Ordinal));
                var commit1Bytes = cloud.PeekObject(commit1)!;
                cloud.DeleteObjectForFaultTest(commit1);
                var blocked = engA.RunRoundAsync(cloud, acct).GetAwaiter().GetResult();
                CheckSuite.Equal(SyncResultKind.IntegrityBlocked, blocked.Kind, "缺尾提交必须返回 IntegrityBlocked");
                CheckSuite.Equal(savedVerifiedAt, libA.GetCheckpoint().LastVerifiedAt, "异常时必须冻结 LastVerifiedAt");

                // 恢复后解决异常并重试 → 恢复正常 Verified。
                cloud.SeedObject(commit1, commit1Bytes);
                foreach (var iss in libA.GetOpenIntegrityIssues()) libA.ResolveIntegrityIssue(iss.IssueId);
                CheckSuite.Equal(SyncResultKind.Verified, engA.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "修复缺尾后应恢复 Verified");

                // 3-07: HTTP 429 限流保留待发队列。
                libA.ExecuteCommand(new NoteWriteCommand("op-2", NoteCommandKind.PutCard, "c2", [], new CardSyncPayload("after-429", [], [], "A", now, now, false, false, false, null), null, SyncRevisionKind.Put, now));
                cloud.OnPutFault = (_, _, _) => new CloudPutResult(CloudPutStatus.RateLimited, 429, RetryAfter: DateTimeOffset.UtcNow.AddSeconds(30));
                var rate = engA.RunRoundAsync(cloud, acct).GetAwaiter().GetResult();
                CheckSuite.Equal(SyncResultKind.RateLimited, rate.Kind, "429 应返回 RateLimited");
                CheckSuite.Equal(1, libA.GetPendingOutbox().Length, "限流绝不能清空待发队列");
                cloud.OnPutFault = null;

                // 限流解除后继续上传完成。
                CheckSuite.Equal(SyncResultKind.Verified, engA.RunRoundAsync(cloud, acct).GetAwaiter().GetResult().Kind, "限流解除后应续传成功");
                CheckSuite.Equal(0, libA.GetPendingOutbox().Length, "续传完成后待发队列为空");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        await Task.CompletedTask;
    }
}
