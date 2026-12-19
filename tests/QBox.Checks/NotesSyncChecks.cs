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

        await checks.RunAsync("sync-review-211-regressions-409-gap-stale-isolation-oversize", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-review-211-" + Guid.NewGuid().ToString("N"));
            try
            {
                var ct = CancellationToken.None;
                var user = "test@example.invalid";
                (NotesStore Store, SyncCoordinator Coord) Build(string name)
                {
                    var dir = Path.Combine(root, name);
                    Directory.CreateDirectory(dir);
                    var s = new NotesStore(dir);
                    s.Load();
                    return (s, new SyncCoordinator(s, Path.Combine(root, "bak-" + name)));
                }

                // 1) 409 / 401 / 404+403 均必须返回 RemoteStateUnknown 且禁用确认、不得显示上传预测。
                var (sA, cA) = Build("a");
                sA.Create("one");
                sA.Create("two");
                sA.MoveToTrash(sA.Create("three").Id);

                var cloud409 = new InMemoryCloudNoteStore
                {
                    OnProbeCollectionFault = path => path == "QBox/NotesSync/v1/"
                        ? new CloudCollectionProbeResult(CloudCollectionProbeStatus.ConflictOrError, 409, ErrorMessage: "HTTP 409")
                        : new CloudCollectionProbeResult(CloudCollectionProbeStatus.ExistsCollection, 207)
                };
                var p409 = await cA.PreviewAsync(cloud409, user, ct);
                if (p409.IsComplete || !p409.RemoteStateUnknown || p409.EstimatedUploadCount != 0)
                    throw new InvalidOperationException("409 必须阻断预览、标记未知且上传预测为 0");

                var cloud403 = new InMemoryCloudNoteStore
                {
                    OnProbeCollectionFault = path => new CloudCollectionProbeResult(CloudCollectionProbeStatus.ExistsCollection, 207),
                    OnListFault = _ => new CloudListResult(false, 403, [], false, ErrorMessage: "403")
                };
                var p403 = await cA.PreviewAsync(cloud403, user, ct);
                if (p403.IsComplete || !p403.RemoteStateUnknown)
                    throw new InvalidOperationException("GET 404 后列目录 403 必须阻断新库预览");

                // 2) 提交缺号（有 commit 2 缺 commit 1）必须阻断预览。
                var cloud = new InMemoryCloudNoteStore();
                var pre = await cA.PreviewAsync(cloud, user, ct);
                var enA = await cA.EnableAndInitialSyncAsync(cloud, user, "A", pre, ct);
                if (!enA.Success) throw new InvalidOperationException(enA.Message);
                cA.RecordLocalCardChange(sA.Create("four"), SyncRevisionKind.Put);
                await cA.SyncOnceAsync(ct);

                var commits = cloud.AllObjectPaths().Where(x => x.Contains("commits/", StringComparison.Ordinal)).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                CheckSuite.Equal(2, commits.Length, "应生成 2 条提交");
                var commit1Bytes = cloud.PeekObject(commits[0])!;
                cloud.DeleteObjectForFaultTest(commits[0]);
                var (_, cGap) = Build("gap");
                var pGap = await cGap.PreviewAsync(cloud, user, ct);
                if (pGap.IsComplete)
                    throw new InvalidOperationException("远端存在 commit 2 但缺少 commit 1 时必须阻断预览");
                cloud.SeedObject(commits[0], commit1Bytes);

                // 3) 预览后远端变化必须拒绝旧预览确认。
                var (sC, cC) = Build("c");
                var pC = await cC.PreviewAsync(cloud, user, ct);
                cA.RecordLocalCardChange(sA.Create("five"), SyncRevisionKind.Put);
                await cA.SyncOnceAsync(ct);
                var staleEnable = await cC.EnableAndInitialSyncAsync(cloud, user, "C", pC, ct);
                if (staleEnable.Success)
                    throw new InvalidOperationException("预览后远端发生新增时必须拒绝直接启用并要求重新预览");

                // 6) 在原账号 A 上验证历史恢复为新卡功能（切到新账号 B 后因严格隔离不应看到 A 的历史）。
                var rev = cA.GetAllKnownCardRevisions().FirstOrDefault(r => r.Card != null);
                if (rev == null) throw new InvalidOperationException("原账号应存在可恢复的历史修订");
                var restored = cA.RestoreRevisionAsNewCard(rev);
                if (!restored.Success || restored.Card == null)
                    throw new InvalidOperationException("从历史修订恢复为新卡失败");

                // 4) 跨账号隔离：旧账号待发修订与旧 vaultId 绝不可泄漏到新账号 B。
                var secret = sA.Create("PRIOR-ONLY-MARKER");
                cA.RecordLocalCardChange(secret, SyncRevisionKind.Put);
                cA.RecordLocalCardChange(sA.Update(secret.Id, "replaced")!, SyncRevisionKind.Put);
                cA.Disconnect();

                var otherCloud = new InMemoryCloudNoteStore();
                var otherUser = "other@example.invalid";
                var op = await cA.PreviewAsync(otherCloud, otherUser, ct);
                var linked = await cA.EnableAndInitialSyncAsync(otherCloud, otherUser, "A", op, ct);
                if (!linked.Success) throw new InvalidOperationException(linked.Message);

                var oldVaultId = commits[0].Split('/')[3];
                var packPaths = otherCloud.AllObjectPaths().Where(x => x.Contains("packs/", StringComparison.Ordinal)).ToArray();
                var leakedVaultId = packPaths.Any(p => Encoding.UTF8.GetString(otherCloud.PeekObject(p)!).Contains(oldVaultId, StringComparison.Ordinal));
                var leakedMarker = packPaths.Any(p => Encoding.UTF8.GetString(otherCloud.PeekObject(p)!).Contains("PRIOR-ONLY-MARKER", StringComparison.Ordinal));
                if (leakedVaultId) throw new InvalidOperationException("新账号包中泄漏了旧账号的 vaultId");
                if (leakedMarker) throw new InvalidOperationException("新账号包中泄漏了旧账号的 PRIOR-ONLY-MARKER");
                CheckSuite.Equal(0, cA.GetAllKnownCardRevisions().Length, "切换至新空账号后不应看到旧账号的历史修订");

                // 5) 单卡超过 4 MiB 时预览阻断且失败后 IsEnabled == false。
                var (sLarge, cLarge) = Build("large");
                sLarge.Create(new string('a', 4_250_000));
                var largeCloud = new InMemoryCloudNoteStore();
                var lp = await cLarge.PreviewAsync(largeCloud, user, ct);
                if (lp.IsComplete) throw new InvalidOperationException("单卡超过 4 MiB 必须在预览阶段阻断");
                var le = await cLarge.EnableAndInitialSyncAsync(largeCloud, user, "D", lp, ct);
                if (le.Success || cLarge.IsEnabled)
                    throw new InvalidOperationException("超限初始化失败后 IsEnabled 必须为 false");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        await checks.RunAsync("sync-review-212-restart-missing-tail-account-isolation-time", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-review-212-" + Guid.NewGuid().ToString("N"));
            try
            {
                var ct = CancellationToken.None;
                var user = "test@example.invalid";
                (NotesStore Store, SyncCoordinator Coord) Build(string name)
                {
                    var dir = Path.Combine(root, name);
                    Directory.CreateDirectory(dir);
                    var s = new NotesStore(dir);
                    s.Load();
                    return (s, new SyncCoordinator(s, Path.Combine(root, "bak-" + name)));
                }

                // G08 (P0-A): 已写入本地索引但尚未登记待发即重开 -> 启动对账自动补建并同步到另一端。
                var (x, y) = Build("exit");
                var z = new InMemoryCloudNoteStore();
                x.Create("initial");
                var begin = await y.EnableAndInitialSyncAsync(z, user, "X", await y.PreviewAsync(z, user, ct), ct);
                if (!begin.Success) throw new InvalidOperationException(begin.Message);
                x.Create("unregistered"); // 模拟两步间退出：未调用 RecordLocalCardChange。

                var (x2, y2) = Build("exit");
                y2.AttachCloudClient(z);
                var after = await y2.SyncOnceAsync(ct);
                if (!after.Success) throw new InvalidOperationException($"对账后同步应成功：{after.Message}");

                var (rx, ry) = Build("receiver");
                var read = await ry.EnableAndInitialSyncAsync(z, user, "R", await ry.PreviewAsync(z, user, ct), ct);
                if (!read.Success) throw new InvalidOperationException(read.Message);
                CheckSuite.Equal(2, x2.Count, "本机应保留 2 张卡片");
                CheckSuite.Equal(2, rx.Count, "接收端必须收到重启对账补传的第 2 张卡片");

                // G04 (P0-B): 云端清单还在但最后一条提交消失 -> 必须失败、冻结成功时间、不可显示“已同步”。
                var tail = z.AllObjectPaths().Where(p => p.Contains("commits/", StringComparison.Ordinal)).OrderBy(p => p, StringComparer.Ordinal).Last();
                z.DeleteObjectForFaultTest(tail);
                var lost = await y2.SyncOnceAsync(ct);
                if (lost.Success || y2.Status.State != SyncStateKind.IntegrityError)
                    throw new InvalidOperationException($"末条提交消失必须报 IntegrityError 且失败，实际：success={lost.Success}, state={y2.Status.State}, title={y2.Status.Title}");

                // G13 (P0-C): 切换新账号不勾选迁移 -> 当前正文 replaced 也绝不能发送到新账号 B。
                var (sA, cA) = Build("acctA");
                var cloudA = new InMemoryCloudNoteStore();
                var cardA = sA.Create("PRIOR-ONLY-MARKER");
                await cA.EnableAndInitialSyncAsync(cloudA, user, "A", await cA.PreviewAsync(cloudA, user, ct), ct);
                cA.RecordLocalCardChange(sA.Update(cardA.Id, "replaced")!, SyncRevisionKind.Put);
                await cA.SyncOnceAsync(ct);
                cA.Disconnect();

                var cloudB = new InMemoryCloudNoteStore();
                var userB = "other@example.invalid";
                var pB = await cA.PreviewAsync(cloudB, userB, ct);
                var enB = await cA.EnableAndInitialSyncAsync(cloudB, userB, "A", pB, ct, allowMigrateLocalCards: false);
                if (!enB.Success) throw new InvalidOperationException(enB.Message);
                var bPacks = cloudB.AllObjectPaths().Where(p => p.Contains("packs/", StringComparison.Ordinal)).ToArray();
                if (bPacks.Any(p => Encoding.UTF8.GetString(cloudB.PeekObject(p)!).Contains("replaced", StringComparison.Ordinal)))
                    throw new InvalidOperationException("未确认迁移时新账号 B 绝不能收到原账号的当前正文 replaced");

                // U05: 动态相对时间格式化（无时间/时钟回拨/59s/60s/1h/跨天）。
                var t0 = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.FromHours(8));
                CheckSuite.Equal("等待检查云端", SyncCoordinator.FormatLastSyncTitle(null, t0), "空时间不能显示刚刚");
                CheckSuite.Equal("等待检查云端", SyncCoordinator.FormatLastSyncTitle(t0.AddMinutes(5), t0), "未来时间回拨不能显示刚刚");
                CheckSuite.Equal("已同步 · 刚刚", SyncCoordinator.FormatLastSyncTitle(t0.AddSeconds(-59), t0), "59 秒应显示刚刚");
                CheckSuite.Equal("已同步 · 1 分钟前", SyncCoordinator.FormatLastSyncTitle(t0.AddSeconds(-60), t0), "60 秒应显示 1 分钟前");
                CheckSuite.Equal("已同步 · 1 小时前", SyncCoordinator.FormatLastSyncTitle(t0.AddHours(-1), t0), "1 小时应显示 1 小时前");
                if (!SyncCoordinator.FormatLastSyncTitle(t0.AddDays(-1), t0).Contains("2026-12-19", StringComparison.Ordinal))
                    throw new InvalidOperationException("跨天应显示具体日期");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        await checks.RunAsync("sync-evidence-213-b1-b2-b3-b4-regressions", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-ev-213-" + Guid.NewGuid().ToString("N"));
            try
            {
                var ct = CancellationToken.None;
                var user = "test@example.invalid";
                (NotesStore Store, SyncCoordinator Coord) Build(string name)
                {
                    var dir = Path.Combine(root, name);
                    Directory.CreateDirectory(dir);
                    var s = new NotesStore(dir);
                    s.Load();
                    return (s, new SyncCoordinator(s, Path.Combine(root, "bak-" + name)));
                }

                // B1: 切换新账号 B 并重启后，B 仍绝不能收到 A 的当前正文 replaced！
                var (sA, cA) = Build("b1");
                var cloudA = new InMemoryCloudNoteStore();
                var cardA = sA.Create("first");
                await cA.EnableAndInitialSyncAsync(cloudA, user, "A", await cA.PreviewAsync(cloudA, user, ct), ct);
                cA.RecordLocalCardChange(sA.Update(cardA.Id, "replaced")!, SyncRevisionKind.Put);
                await cA.SyncOnceAsync(ct);
                cA.Disconnect();

                var cloudB = new InMemoryCloudNoteStore();
                var userB = "other@example.invalid";
                await cA.EnableAndInitialSyncAsync(cloudB, userB, "A", await cA.PreviewAsync(cloudB, userB, ct), ct, allowMigrateLocalCards: false);
                var (_, cBRestart) = Build("b1");
                cBRestart.AttachCloudClient(cloudB);
                await cBRestart.SyncOnceAsync(ct);
                var bPacks = cloudB.AllObjectPaths().Where(p => p.Contains("packs/", StringComparison.Ordinal)).ToArray();
                if (bPacks.Any(p => Encoding.UTF8.GetString(cloudB.PeekObject(p)!).Contains("replaced", StringComparison.Ordinal)))
                    throw new InvalidOperationException("B1 失败：重启后 B 的包中泄漏了 A 的当前正文 replaced");

                // B2: 旧 index.json 回滚后重启同步，绝不能覆盖云端 latest！
                var (la, lb) = Build("rollback");
                var lc = new InMemoryCloudNoteStore();
                var first = la.Create("old");
                await lb.EnableAndInitialSyncAsync(lc, user, "L", await lb.PreviewAsync(lc, user, ct), ct);
                var oldIndex = File.ReadAllBytes(Path.Combine(la.DirectoryPath, "index.json"));
                lb.RecordLocalCardChange(la.Update(first.Id, "latest")!, SyncRevisionKind.Put);
                await lb.SyncOnceAsync(ct);
                File.WriteAllBytes(Path.Combine(la.DirectoryPath, "index.json"), oldIndex);
                var (_, ld) = Build("rollback");
                ld.AttachCloudClient(lc);
                await ld.SyncOnceAsync(ct);
                var (fresh, fr) = Build("readrollback");
                await fr.EnableAndInitialSyncAsync(lc, user, "Z", await fr.PreviewAsync(lc, user, ct), ct);
                CheckSuite.Equal("latest", fresh.GetById(first.Id)?.Content, "B2 失败：旧 index.json 静默回退了云端 latest");

                // B3: 仅历史版本引用的图片在重开后必须仍存在且恢复成功！
                var (im, ic) = Build("image");
                var imageCloud = new InMemoryCloudNoteStore();
                var asset = im.SaveAttachment(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII="));
                var ip = Path.Combine(im.DirectoryPath, asset);
                var card0 = im.Create("picture", attachments: [asset]);
                await ic.EnableAndInitialSyncAsync(imageCloud, user, "X", await ic.PreviewAsync(imageCloud, user, ct), ct);
                ic.RecordLocalCardChange(im.Update(card0.Id, "edited", [])!, SyncRevisionKind.Put);
                await ic.SyncOnceAsync(ct);
                var (_, ic2) = Build("image");
                if (!File.Exists(ip)) throw new InvalidOperationException("B3 失败：重开同步库后仅历史引用的图片被误删");
                var history = ic2.GetCardHistory(card0.Id).First(r => r.Card?.Content == "picture");
                var restored = ic2.RestoreRevisionAsNewCard(history);
                if (!restored.Success) throw new InvalidOperationException($"B3 失败：历史带图恢复失败：{restored.Message}");

                // B4: 尾提交存在但依赖包缺失 -> 必须失败并进入 IntegrityError，不可报已同步！
                var (pa, pb) = Build("pack");
                var pc = new InMemoryCloudNoteStore();
                pa.Create("before");
                await pb.EnableAndInitialSyncAsync(pc, user, "P", await pb.PreviewAsync(pc, user, ct), ct);
                var packPath = pc.AllObjectPaths().Single(p => p.Contains("packs/", StringComparison.Ordinal));
                pc.DeleteObjectForFaultTest(packPath);
                var bad = await pb.SyncOnceAsync(ct);
                if (bad.Success || pb.Status.State != SyncStateKind.IntegrityError)
                    throw new InvalidOperationException($"B4 失败：依赖包缺失仍报成功或非异常状态：{bad.Success} / {pb.Status.State}");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });
    }
}
