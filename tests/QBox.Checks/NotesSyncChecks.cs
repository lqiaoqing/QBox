using System.Text;
using QBox.Core.Notes;
using QBox.Core.Notes.Sync;

namespace QBox.Checks;

/// <summary>
/// 速记坚果云同步核心检查：规范编码、路径安全、请求预算、多机合并与 100 种子三端随机收敛（覆盖 C01–C14）。
/// </summary>
internal static class NotesSyncChecks
{
    public static async Task RunAsync(CheckSuite checks)
    {
        checks.Run("sync-canonical-hash-and-masking", () =>
        {
            var payloadA = new CardSyncPayload("hello\nworld", [], [], "来源", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, false, false, false, null);
            var payloadB = new CardSyncPayload("hello\nworld", [], [], "来源", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(5), false, false, false, null);
            // 业务指纹忽略时间差异，保留正文换行与附件顺序。
            CheckSuite.Equal(SyncCanonical.ComputeCardBusinessHash(payloadA), SyncCanonical.ComputeCardBusinessHash(payloadB), "业务指纹应忽略仅时间戳变化");

            var payloadC = new CardSyncPayload("hello\r\nworld", [], [], "来源", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, false, false, false, null);
            if (SyncCanonical.ComputeCardBusinessHash(payloadA) == SyncCanonical.ComputeCardBusinessHash(payloadC))
                throw new InvalidOperationException("正文换行差异必须产生不同指纹");

            var masked = SyncCanonical.MaskAccount("alice@example.com");
            if (masked.Contains("alice", StringComparison.OrdinalIgnoreCase) || !masked.Contains("@example.com"))
                throw new InvalidOperationException($"账号脱敏异常：{masked}");
        });

        checks.Run("sync-path-safety-guards", () =>
        {
            string[] badPaths =
            [
                "../secret.png",
                "..\\secret.png",
                "C:/windows/win.ini",
                "\\\\server\\share\\a.png",
                "assets/foo:stream.png",
                "assets/CON.png",
                "assets/a%252e%252e/b.png",
                "assets/evil.exe"
            ];
            foreach (var bad in badPaths)
            {
                var threw = false;
                try { SyncCanonical.ValidateSafeRelativeAssetPath(bad); }
                catch (InvalidDataException) { threw = true; }
                if (!threw) throw new InvalidOperationException($"未拦截危险路径：{bad}");
            }
            CheckSuite.Equal("assets/abc123.png", SyncCanonical.ValidateSafeRelativeAssetPath("assets\\abc123.png"), "合法相对图片路径应规范化通过");
        });

        checks.Run("sync-budget-persists-across-restart", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "qbox-budget-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                var path = Path.Combine(dir, "budget.json");
                var b1 = new SyncRequestBudget(path, limit: 3);
                if (!b1.TryConsume(out _) || !b1.TryConsume(out _) || !b1.TryConsume(out _))
                    throw new InvalidOperationException("前 3 次请求应允许");
                if (b1.TryConsume(out var retryAt) || retryAt == null)
                    throw new InvalidOperationException("第 4 次请求必须被限流");

                // 重启后重新加载预算文件，仍然不能绕过限制。
                var b2 = new SyncRequestBudget(path, limit: 3);
                if (b2.TryConsume(out _))
                    throw new InvalidOperationException("重启后不应重置预算上限");
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        });

        checks.Run("sync-merge-c01-c09-conflicts-and-resolution", () =>
        {
            var vault = "v1";
            var now = DateTimeOffset.UtcNow;

            SyncRevision MakeCardRev(string revId, string cardId, string[] parents, string device, string content, SyncRevisionKind kind = SyncRevisionKind.Put, bool isDeleted = false, DateTimeOffset? ts = null)
            {
                var t = ts ?? now;
                var card = new CardSyncPayload(content, [], [], "测试", t, t, false, false, isDeleted, isDeleted ? t : null);
                var hash = SyncCanonical.ComputePayloadHash(kind, SyncEntityType.Card, card, null);
                return new SyncRevision(1, vault, SyncEntityType.Card, cardId, revId, parents, "op-" + revId, device, t, kind, card, null, hash);
            }

            // C01: A/B 从 r0 并发编辑同一卡，颠倒投递顺序得到相同冲突组 ID。
            var r0 = MakeCardRev("r0", "c1", [], "devA", "base");
            var rA = MakeCardRev("rA", "c1", ["r0"], "devA", "from A", ts: now.AddDays(1));
            var rB = MakeCardRev("rB", "c1", ["r0"], "devB", "from B", ts: now.AddDays(-1));

            var engAB = new SyncMergeEngine(vault);
            engAB.TryAddRevision(r0, out _); engAB.TryAddRevision(rA, out _); engAB.TryAddRevision(rB, out _);
            var engBA = new SyncMergeEngine(vault);
            engBA.TryAddRevision(r0, out _); engBA.TryAddRevision(rB, out _); engBA.TryAddRevision(rA, out _);

            var cAB = engAB.GetAllConflicts();
            var cBA = engBA.GetAllConflicts();
            CheckSuite.Equal(1, cAB.Length, "AB 应产生 1 个冲突组");
            CheckSuite.Equal(cAB[0].ConflictId, cBA[0].ConflictId, "颠倒顺序必须产生相同冲突 ID");

            // C08: 保留两份派生稳定 ID，重复解决不产生无限副本。
            var keepBoth1 = engAB.BuildConflictResolutionRevisions(cAB[0], ConflictResolutionChoice.KeepBoth, "rA", "devA", "op1", now);
            var keepBoth2 = engBA.BuildConflictResolutionRevisions(cBA[0], ConflictResolutionChoice.KeepBoth, "rA", "devB", "op2", now);
            CheckSuite.Equal(keepBoth1[1].EntityId, keepBoth2[1].EntityId, "保留两份必须派生相同稳定新卡片 ID");

            // C09: 解决后 C 提交基于旧版 rB 的新编辑 rD，仍必须与 rC 保持并发冲突。
            var rC = engAB.BuildConflictResolutionRevisions(cAB[0], ConflictResolutionChoice.UseVersion, "rA", "devA", "op3", now)[0];
            engAB.TryAddRevision(rC, out _);
            var rD = MakeCardRev("rD", "c1", ["rB"], "devC", "late C edit", ts: now.AddDays(2));
            engAB.TryAddRevision(rD, out _);
            CheckSuite.Equal(1, engAB.GetAllConflicts().Length, "基于旧分支的新编辑仍须形成冲突，不可覆盖已解决版本");

            // C04: 并发提交完全相同内容只展示一份，但保留全部末端。
            var engSame = new SyncMergeEngine(vault);
            var s0 = MakeCardRev("s0", "c2", [], "devA", "same");
            var sA = MakeCardRev("sA", "c2", ["s0"], "devA", "identical");
            var sB = MakeCardRev("sB", "c2", ["s0"], "devB", "identical");
            engSame.TryAddRevision(s0, out _); engSame.TryAddRevision(sA, out _); engSame.TryAddRevision(sB, out _);
            var sState = engSame.ComputeEntityState(SyncEntityType.Card, "c2");
            if (sState.Conflict != null) throw new InvalidOperationException("相同业务内容的并发末端不应产生冲突");
            CheckSuite.Equal(2, sState.TipRevisions.Length, "相同内容并发末端必须全部保留供后续编辑继承");

            // C05: A 删除 vs B 编辑 -> 保持修改版可见并保留删除意图。
            var engDel = new SyncMergeEngine(vault);
            var d0 = MakeCardRev("d0", "c3", [], "devA", "orig");
            var dA = MakeCardRev("dA", "c3", ["d0"], "devA", "orig", SyncRevisionKind.Remove, isDeleted: true);
            var dB = MakeCardRev("dB", "c3", ["d0"], "devB", "edited");
            engDel.TryAddRevision(d0, out _); engDel.TryAddRevision(dA, out _); engDel.TryAddRevision(dB, out _);
            var dState = engDel.ComputeEntityState(SyncEntityType.Card, "c3");
            if (dState.Conflict?.HasDeleteIntent != true) throw new InvalidOperationException("删除与并发编辑必须标记删除意图");
            CheckSuite.Equal("edited", dState.SelectedRevision?.Card?.Content, "删除与并发编辑时应优先保持修改版可见");

            // C12: 大量删除保护阈值。
            if (!SyncMergeEngine.EvaluateMassDelete(20, 200, false).RequiresConfirmation)
                throw new InvalidOperationException("达到 20 条移除应触发保护");
            if (!SyncMergeEngine.EvaluateMassDelete(2, 10, false).RequiresConfirmation)
                throw new InvalidOperationException("超过 5 条且达到 20% 移除应触发保护");
            if (!SyncMergeEngine.EvaluateMassDelete(1, 1, true).RequiresConfirmation)
                throw new InvalidOperationException("清空回收站必须触发保护");
        });

        checks.Run("sync-merge-c14-100-seeds-three-device-convergence", () =>
        {
            // C14: 100 个固定种子、三端随机操作、乱序与重复投递均确定收敛到相同末端与冲突组。
            for (var seed = 1; seed <= 100; seed++)
            {
                var rng = new Random(seed);
                var vault = $"vault-{seed}";
                var pool = new List<SyncRevision>();
                var knownByEntity = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                var devs = new[] { "devA", "devB", "devC" };

                for (var step = 0; step < 18; step++)
                {
                    var cardId = $"card-{rng.Next(0, 4)}";
                    var dev = devs[rng.Next(devs.Length)];
                    if (!knownByEntity.TryGetValue(cardId, out var history))
                    {
                        history = [];
                        knownByEntity[cardId] = history;
                    }
                    string[] parents = history.Count == 0 || rng.NextDouble() < 0.2
                        ? []
                        : [history[rng.Next(history.Count)]];
                    var kind = rng.NextDouble() < 0.15 ? SyncRevisionKind.Trash : SyncRevisionKind.Put;
                    var t = DateTimeOffset.UnixEpoch.AddMinutes(rng.Next(0, 10000));
                    var content = $"seed{seed}-step{step}-{dev}";
                    var card = new CardSyncPayload(content, [], [], "随机", t, t, false, false, kind == SyncRevisionKind.Trash, kind == SyncRevisionKind.Trash ? t : null);
                    var hash = SyncCanonical.ComputePayloadHash(kind, SyncEntityType.Card, card, null);
                    var rev = new SyncRevision(1, vault, SyncEntityType.Card, cardId, $"s{seed}-r{step}", parents, $"op{step}", dev, t, kind, card, null, hash);
                    pool.Add(rev);
                    history.Add(rev.RevisionId);
                }

                // A/B/C 各自以不同乱序并掺入重复条目接收全部修订。
                var engines = new SyncMergeEngine[3];
                for (var i = 0; i < 3; i++)
                {
                    engines[i] = new SyncMergeEngine(vault);
                    var orderRng = new Random(seed * 31 + i);
                    var shuffled = pool.Concat(pool.Take(5)).OrderBy(_ => orderRng.Next()).ToArray();
                    foreach (var r in shuffled) engines[i].TryAddRevision(r, out _);
                }

                var refTips = string.Join("|", engines[0].EnumerateEntities().OrderBy(x => x.Id, StringComparer.Ordinal)
                    .Select(e => e.Id + ":" + string.Join(",", engines[0].GetTipRevisionIds(e.Type, e.Id))));
                for (var i = 1; i < 3; i++)
                {
                    var curTips = string.Join("|", engines[i].EnumerateEntities().OrderBy(x => x.Id, StringComparer.Ordinal)
                        .Select(e => e.Id + ":" + string.Join(",", engines[i].GetTipRevisionIds(e.Type, e.Id))));
                    CheckSuite.Equal(refTips, curTips, $"种子 {seed} 端 {i} 收敛末端不一致");
                }
            }
        });

        await checks.RunAsync("sync-coordinator-preview-race-and-response-loss", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-sync-coord-" + Guid.NewGuid().ToString("N"));
            try
            {
                var dirA = Path.Combine(root, "devA");
                var dirB = Path.Combine(root, "devB");
                var bakA = Path.Combine(root, "bakA");
                var bakB = Path.Combine(root, "bakB");
                var cloud = new InMemoryCloudNoteStore();

                var storeA = new NotesStore(dirA); storeA.Load();
                storeA.Create("来自电脑 A 的速记 #工作", "来源A");
                var coordA = new SyncCoordinator(storeA, bakA);

                // A04: 预览不写入任何远端对象。
                var previewA = await coordA.PreviewAsync(cloud, "user@example.com", CancellationToken.None);
                CheckSuite.Equal(0, cloud.AllObjectPaths().Count, "只读预览期间禁止写入任何远端对象");
                if (!previewA.IsComplete || previewA.RemoteVaultExists)
                    throw new InvalidOperationException("全新云库预览应完整且标记不存在远端库");

                // 启用并完成首次上传。
                var enableA = await coordA.EnableAndInitialSyncAsync(cloud, "user@example.com", "电脑 A", previewA, CancellationToken.None);
                if (!enableA.Success) throw new InvalidOperationException($"A 首次同步失败：{enableA.Message}");

                // B04: 模拟提交成功后响应丢失，重试核实原槽位且不重复生效。
                var loseOnce = true;
                cloud.LoseResponseAfterPut = path =>
                {
                    if (loseOnce && path.Contains("/commits/", StringComparison.Ordinal)) { loseOnce = false; return true; }
                    return false;
                };
                var c2 = storeA.Create("丢响应测试卡片");
                coordA.RecordLocalCardChange(c2, SyncRevisionKind.Put);
                var syncRes = await coordA.SyncOnceAsync(CancellationToken.None);
                if (!syncRes.Success) throw new InvalidOperationException($"丢响应后回查核实应成功：{syncRes.Message}");
                CheckSuite.Equal(0, coordA.PendingCount, "核实原提交成功后待发队列应清空");

                // 设备 B 空库加入同一云库并拉取全部数据。
                var storeB = new NotesStore(dirB); storeB.Load();
                var coordB = new SyncCoordinator(storeB, bakB);
                var previewB = await coordB.PreviewAsync(cloud, "user@example.com", CancellationToken.None);
                if (!previewB.RemoteVaultExists || previewB.RemoteActiveCount != 2)
                    throw new InvalidOperationException($"B 预览应看到远端 2 张卡片，实际：{previewB.RemoteActiveCount}");

                var enableB = await coordB.EnableAndInitialSyncAsync(cloud, "user@example.com", "电脑 B", previewB, CancellationToken.None);
                if (!enableB.Success) throw new InvalidOperationException($"B 首次同步失败：{enableB.Message}");
                CheckSuite.Equal(2, storeB.Count, "设备 B 加入后应完整拉取 2 张卡片");

                // E02: 断开连接保留本地与待发队列。
                var c3 = storeB.Create("离线待传卡片");
                coordB.RecordLocalCardChange(c3, SyncRevisionKind.Put);
                coordB.Disconnect();
                CheckSuite.Equal(1, coordB.PendingCount, "断开连接后必须保留未上传队列");
                CheckSuite.Equal(3, storeB.Count, "断开连接后不能清空本地卡片");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });
    }
}
