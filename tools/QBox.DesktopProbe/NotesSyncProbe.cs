using System.IO;
using System.Windows.Threading;
using System.Reflection;
using QBox.Core.Notes;
using QBox.Core.Notes.Sync;
using QBox.Desktop;
using QBox.Desktop.Notes;

internal static class NotesSyncProbe
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public static async Task Run()
    {
        const string account = "sync@example.invalid";
        var cloud = new InMemoryCloudNoteStore();
        var root = Path.Combine(Path.GetTempPath(), "qbox-sync-" + Guid.NewGuid().ToString("N"));
        var a = Path.Combine(root, "A");
        var b = Path.Combine(root, "B");

        static NotesService Open(string state, bool enabled = false)
        {
            Directory.CreateDirectory(state);
            var window = new MainWindow(new DesktopOptions(state, state, true, null),
                new DesktopStore(state), new DesktopSettings(AutoUpdate: false, NotesSyncEnabled: enabled));
            typeof(MainWindow).GetMethod("InitializeNotes", Private)!.Invoke(window, null);
            return (NotesService)typeof(MainWindow).GetField("_notes", Private)!.GetValue(window)!;
        }

        async Task Connect(NotesService notes, string state)
        {
            var preview = await notes.PreviewConnectionAsync(cloud, account, default);
            if (!preview.IsComplete) throw new InvalidDataException(string.Join(", ", preview.Blockers));
            await notes.ConnectAsync(state, cloud, account, Path.GetFileName(state), preview, default);
            Check(notes.IsSqliteActive && notes.SyncStatus.State == SyncStateKind.Synced, "连接及同步 " + state);
        }

        static void Check(bool ok, string step)
        {
            if (!ok) throw new InvalidDataException(step);
            Console.WriteLine("PASS " + step);
        }

        // 从未激活的旧目录开始，让正式桌面计时器触发上传，不能手工调用发送端引擎代替。
        var first = Open(a);
        var card = first.Create("original");
        await Connect(first, a);
        Check(cloud.AllObjectPaths().Any(p => p.Contains($"/v2/cards/{card.Id}/revs/")) &&
            !cloud.AllObjectPaths().Where(p => p.Contains("/packs/")).Any(p =>
                System.Text.Encoding.UTF8.GetString(cloud.PeekObject(p)!).Contains("original")), "首轮正文只写 V2");
        first.Update(card.Id, "auto");
        await Task.Delay(4500);
        Check(first.ActiveSqliteLibrary!.GetPendingOutbox().Length == 0, "三秒防抖自动上传");
        var second = Open(b);
        await Connect(second, b);
        Check(second.Query().Single().Content == "auto", "第二台电脑首次连接读回");
        second.Update(card.Id, "return");
        await second.RunConfiguredSyncAsync(default);
        await first.RunConfiguredSyncAsync(default);
        Check(first.Query().Single().Content == "return", "反向修改");
        first.ConfigureSync(Path.Combine(a, "notes-backups"));
        first.Update(card.Id, "offline");
        try
        {
            await first.PreviewConnectionAsync(cloud, "other@example.invalid", default);
            throw new InvalidDataException("错误账号不应获准重连");
        }
        catch (InvalidOperationException) { }
        Check(first.ActiveSqliteLibrary.GetPendingOutbox().Length == 1, "断开后保留待发");
        await Connect(first, a);
        await second.RunConfiguredSyncAsync(default);
        Check(second.Query().Single().Content == "offline", "同账号重连补传");
        first.ShutdownSync();
        second.ShutdownSync();
        var reopened = Open(a);
        Check(reopened.IsSqliteActive && reopened.Query().Single().Content == "offline", "重启打开已迁移库");
        reopened.ShutdownSync();

        // 使用隔离状态目录中的测试凭据验证旧版启动迁移，首轮延时联网前立即换成内存云。
        var upgrade = Path.Combine(root, "upgrade");
        var legacy = new NotesStore(Path.Combine(upgrade, "notes"));
        legacy.Load();
        legacy.Create("upgrade");
        var removed = legacy.Create("old-removed");
        var previous = new SyncCoordinator(legacy, Path.Combine(upgrade, "notes-backups"));
        var oldCloud = new InMemoryCloudNoteStore();
        var initial = await previous.EnableAndInitialSyncAsync(oldCloud, account, "legacy",
            await previous.PreviewAsync(oldCloud, account, default), default);
        Check(initial.Success, "旧版云库准备");
        var heads = previous.GetCurrentTipIds(removed.Id);
        legacy.RemoveCardMarkerFromSync(removed.Id);
        previous.RecordLocalCardChange(removed with { IsDeleted = true }, SyncRevisionKind.Remove, heads);
        Check((await previous.SyncOnceAsync(default)).Success, "旧版删除记录准备");
        previous.RecordLocalCardChange(legacy.Create("queued"), SyncRevisionKind.Put);
        var credentials = new NoteSyncCredentialStore(upgrade);
        credentials.Save(account, "probe-only");
        var upgraded = Open(upgrade, enabled: true);
        var connected = upgraded.IsSqliteActive && upgraded.IsSyncEnabled;
        upgraded.ConfigureSync(Path.Combine(upgrade, "notes-backups"), oldCloud, account);
        credentials.Clear();
        upgraded.SqliteSyncEngine!.RequireUpgradeConfirmation = true;
        await upgraded.RunConfiguredSyncAsync(default);
        Check(upgraded.UpgradePending && oldCloud.DeleteRequests == 0, "后台启动等待旧库升级确认");
        upgraded.SqliteSyncEngine.RequireUpgradeConfirmation = false;
        Check(connected && upgraded.Query().Length == 2, "旧版启动自动迁移");
        await Task.Delay(5000);
        Check(upgraded.ActiveSqliteLibrary!.GetPendingOutbox().Length == 0 &&
            upgraded.SyncStatus.State == SyncStateKind.Synced, "启动自动补传");
        Check(upgraded.GetById(removed.Id) == null && !oldCloud.AllObjectPaths().Any(p =>
            System.Text.Encoding.UTF8.GetString(oldCloud.PeekObject(p)!).Contains("old-removed")), "旧版含正文删除标记转换后不复活");
        upgraded.ShutdownSync();

        // A01/A02: A 创建 → B 读取 → A 移入回收站并彻底删除 → B 同步 → A 断开重连 → 全新 C 首次连接不得复活！
        var delRoot = Path.Combine(root, "delete-resurrect");
        var dA = Path.Combine(delRoot, "A");
        var dB = Path.Combine(delRoot, "B");
        var dC = Path.Combine(delRoot, "C");
        var delCloud = new InMemoryCloudNoteStore();

        async Task ConnectTo(NotesService notes, string state, InMemoryCloudNoteStore targetCloud)
        {
            var preview = await notes.PreviewConnectionAsync(targetCloud, account, default);
            if (!preview.IsComplete) throw new InvalidDataException(string.Join(", ", preview.Blockers));
            await notes.ConnectAsync(state, targetCloud, account, Path.GetFileName(state), preview, default);
        }

        var nA = Open(dA);
        var target = nA.Create("delete-me-forever");
        await ConnectTo(nA, dA, delCloud);
        var nB = Open(dB);
        await ConnectTo(nB, dB, delCloud);
        Check(nB.Query().Length == 1, "A01 B 首次读到目标卡");

        nA.MoveToTrash(target.Id);
        await nA.RunConfiguredSyncAsync(default);
        nA.DeletePermanently(target.Id);
        await nA.RunConfiguredSyncAsync(default);
        await nB.RunConfiguredSyncAsync(default);
        Check(nA.Query(new NoteQuery(Filter: NoteFilterKind.Trash)).Length == 0 &&
              nB.Query(new NoteQuery(Filter: NoteFilterKind.Trash)).Length == 0, "A01 A/B 回收站均为空");

        // A 断开重连。
        nA.ConfigureSync(Path.Combine(dA, "notes-backups"));
        await ConnectTo(nA, dA, delCloud);
        Check(nA.Query().Length == 0 && nA.Query(new NoteQuery(Filter: NoteFilterKind.Trash)).Length == 0, "A01 A 重连后无复活");

        // 全新 C 从空目录首次连接。
        var nC = Open(dC);
        await ConnectTo(nC, dC, delCloud);
        var cAll = nC.Query().Length;
        var cTrash = nC.Query(new NoteQuery(Filter: NoteFilterKind.Trash)).Length;
        Console.WriteLine($"A01 C after first connect: active={cAll} trash={cTrash}");
        Check(cAll == 0 && cTrash == 0, "A01 新设备 C 不得出现已彻底删除卡片");
        await nC.RunConfiguredSyncAsync(default);
        Check(nC.Query().Length == 0 && nC.Query(new NoteQuery(Filter: NoteFilterKind.Trash)).Length == 0, "A02 C 二次同步无复活");

        nA.ShutdownSync();
        nB.ShutdownSync();
        nC.ShutdownSync();
        await VerifyRemoteRemoveCleansLocalHistoryAsync(root, account, Open, ConnectTo, Check);
        await VerifyLegacyMigrationAsync(root, account, Check);
    }

    private static async Task VerifyRemoteRemoveCleansLocalHistoryAsync(
        string root,
        string account,
        Func<string, bool, NotesService> open,
        Func<NotesService, string, InMemoryCloudNoteStore, Task> connectTo,
        Action<bool, string> check)
    {
        var rrRoot = Path.Combine(root, "remote-remove-history");
        var rA = Path.Combine(rrRoot, "A");
        var rB = Path.Combine(rrRoot, "B");
        var rCloud = new InMemoryCloudNoteStore();

        var nB = open(rB, false);
        await connectTo(nB, rB, rCloud);
        var nA = open(rA, false);
        await connectTo(nA, rA, rCloud);
        check(nA.IsSqliteActive && nB.IsSqliteActive, "RR1 双端 SQLite 连接就绪");

        // 在已连接的 B 端创建目标卡与对照卡，并各自写入两版以生成本地历史文件。
        var targetCard = nB.Create("remote-remove-v1-unique");
        nB.Update(targetCard.Id, "remote-remove-v2-unique");
        var revs = nB.GetLocalCardRevisions(targetCard.Id);
        check(revs.Count >= 2, "RR2 目标卡存在两版历史修订");
        var oldRevId = revs[^1].RevisionId;
        var targetHistoryPath = Path.Combine(nB.StorageDirectory, "local-history", targetCard.Id + ".json");
        check(File.Exists(targetHistoryPath), "RR2 目标历史文件已存在");
        var targetHistoryText = File.ReadAllText(targetHistoryPath);
        check(targetHistoryText.Contains("remote-remove-v1-unique", StringComparison.Ordinal) &&
              targetHistoryText.Contains("remote-remove-v2-unique", StringComparison.Ordinal),
            "RR2 目标历史文件包含两版合成正文");

        var keepCard = nB.Create("remote-remove-keep-v1");
        nB.Update(keepCard.Id, "remote-remove-keep-v2");
        var keepHistoryPath = Path.Combine(nB.StorageDirectory, "local-history", keepCard.Id + ".json");
        check(File.Exists(keepHistoryPath), "RR2 对照卡历史文件已存在");
        var keepHistoryBefore = File.ReadAllText(keepHistoryPath);

        // B 上传，A 拉取并确认可见。
        await nB.RunConfiguredSyncAsync(default);
        await nA.RunConfiguredSyncAsync(default);
        check(nA.GetById(targetCard.Id)?.Content == "remote-remove-v2-unique" &&
              nA.GetById(keepCard.Id)?.Content == "remote-remove-keep-v2", "RR3 A 端已同步两张卡");

        // A 对目标卡移入回收站并永久删除后上传；B 拉取。
        nA.MoveToTrash(targetCard.Id);
        var delRes = nA.DeletePermanentlyWithResult(targetCard.Id);
        check(delRes.CompletedCount == 1, "RR4 A 端永久删除目标卡完成");
        await nA.RunConfiguredSyncAsync(default);

        await nB.RunConfiguredSyncAsync(default);
        Console.WriteLine($"REMOTE-REMOVE B after first sync: card={nB.GetById(targetCard.Id) != null} historyExists={File.Exists(targetHistoryPath)} keepHistoryExists={File.Exists(keepHistoryPath)}");
        check(!File.Exists(targetHistoryPath), "RR5 B 首次同步远端永久删除后目标历史文件必须立即消失");
        check(nB.GetById(targetCard.Id) == null, "RR5 B 首次同步后目标卡不存在");

        // B 再同步一次并关闭重开同一库。
        await nB.RunConfiguredSyncAsync(default);
        nB.ShutdownSync();
        var nB2 = open(rB, false);
        nB2.ConfigureSync(Path.Combine(rB, "notes-backups"), rCloud, account);
        await nB2.RunConfiguredSyncAsync(default);
        var restoreCard = nB2.RestoreLocalRevisionAsNewCard(targetCard.Id, oldRevId, out _);
        var keepMatch = nB2.GetById(keepCard.Id)?.Content == "remote-remove-keep-v2" &&
                        File.Exists(keepHistoryPath) &&
                        File.ReadAllText(keepHistoryPath) == keepHistoryBefore;
        Console.WriteLine($"REMOTE-REMOVE B after reopen: card={nB2.GetById(targetCard.Id) != null} historyExists={File.Exists(targetHistoryPath)} restoreOk={restoreCard != null} keepMatch={keepMatch}");
        check(nB2.IsSqliteActive, "RR6 B 重开仍为 SQLite 模式");
        check(!File.Exists(targetHistoryPath), "RR6 B 重开后目标历史文件仍不存在");
        check(nB2.GetById(targetCard.Id) == null, "RR6 B 重开后目标卡不复活");
        check(restoreCard == null, "RR6 旧修订 ID 不可恢复");
        check(keepMatch, "RR6 对照卡及其历史文件内容未变");

        // 对照卡普通移入回收站并还原回归。
        nA.MoveToTrash(keepCard.Id);
        await nA.RunConfiguredSyncAsync(default);
        await nB2.RunConfiguredSyncAsync(default);
        check(nB2.GetById(keepCard.Id)?.IsDeleted == true, "RR7 对照卡已同步移入回收站");
        check(File.Exists(keepHistoryPath) && File.ReadAllText(keepHistoryPath) == keepHistoryBefore,
            "RR7 普通移入回收站不清除本地历史");
        nB2.RestoreFromTrash(keepCard.Id);
        await nB2.RunConfiguredSyncAsync(default);
        check(nB2.GetById(keepCard.Id) is { IsDeleted: false, Content: "remote-remove-keep-v2" },
            "RR7 对照卡从回收站还原成功");
        check(File.Exists(keepHistoryPath) && File.ReadAllText(keepHistoryPath).Contains("remote-remove-keep-v2", StringComparison.Ordinal),
            "RR7 对照卡还原后本地历史仍保留");

        nA.ShutdownSync();
        nB2.ShutdownSync();
    }

    private static async Task VerifyLegacyMigrationAsync(string root, string account, Action<bool, string> check)
    {
        // 用原协议实际上传同包两卡和共享图，不能预造新版目录来替代迁移测试。
        var cloud = new InMemoryCloudNoteStore();
        var old = new NotesStore(Path.Combine(root, "v1-source"));
        old.Load();
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
        var image = old.SaveAttachment(png);
        var first = old.Create("v1-private", attachments: [image]);
        var keep = old.Create("v1-keep", attachments: [image]);
        var coordinator = new SyncCoordinator(old, Path.Combine(root, "v1-backup"));
        var initial = await coordinator.EnableAndInitialSyncAsync(cloud, account, "old",
            await coordinator.PreviewAsync(cloud, account, default), default);
        var vault = coordinator.Binding!.VaultId;
        var oldPack = cloud.AllObjectPaths().Single(p => p.Contains("/packs/"));
        var oldImage = cloud.AllObjectPaths().Single(p => p.Contains("/assets/"));
        check(initial.Success && !cloud.AllObjectPaths().Any(p => p.Contains("/v2/")), "真实旧协议混合包");
        var readerRoot = Path.Combine(root, "migrate");
        var entry = new QBox.Notes.Storage.LibraryRegistry(readerRoot).CreateOrGetForAccount(account, vault, "reader");
        using (var db = new QBox.Notes.Storage.SqliteNoteLibrary(entry.LibraryDirectory))
        {
            var engine = new QBox.Notes.Storage.SqliteSyncEngine(db);
            cloud.OnPutFault = (_, p, _) => p.Contains("/revs/") ? new CloudPutResult(CloudPutStatus.NetworkError, 0) : null;
            var failed = await engine.RunRoundAsync(cloud, account);
            check(!failed.IsFullyVerified && cloud.ContainsObject(oldPack) && cloud.ContainsObject(oldImage)
                && !cloud.ContainsObject(SyncCanonical.BuildV2ReadyRemotePath(vault)), "迁移写入中断保留原件");
            cloud.OnPutFault = (_, p, _) => p.EndsWith("/ready.json") ? new CloudPutResult(CloudPutStatus.RateLimited, 429) : null;
            failed = await engine.RunRoundAsync(cloud, account);
            check(!failed.IsFullyVerified && cloud.DeleteRequests == 0 && cloud.ContainsObject(oldPack), "切换记录未发布时不清理");
            cloud.OnPutFault = null;
            cloud.OnDeleteFault = p => p == oldImage ? new CloudDeleteResult(CloudDeleteStatus.RateLimited, 429) : null;
            failed = await engine.RunRoundAsync(cloud, account);
            check(!failed.IsFullyVerified && !cloud.ContainsObject(oldPack) && cloud.ContainsObject(oldImage), "旧图清理限流不报成功");
            cloud.OnDeleteFault = null;
        }

        // 在新进程等价的全新引擎中继续未完成的清理。检查实际字节和未删除卡片。
        using (var db = new QBox.Notes.Storage.SqliteNoteLibrary(entry.LibraryDirectory))
        {
            var engine = new QBox.Notes.Storage.SqliteSyncEngine(db);
            var result = await engine.RunRoundAsync(cloud, account);
            check(result.IsFullyVerified && !cloud.ContainsObject(oldImage) &&
                db.GetById(first.Id)?.Content == "v1-private" && db.GetById(keep.Id)?.Content == "v1-keep",
                "重开续迁并读回旧包两卡 " + result.Message);
            db.ExecuteCommand(new QBox.Core.Notes.Sync.NoteWriteCommand("delete", NoteCommandKind.RemoveCard, first.Id,
                db.GetLastPublishedTipIds(first.Id), null, null, SyncRevisionKind.Remove, DateTimeOffset.UtcNow));
            db.PurgeCardLocalContentAndQueueCloudCleanup(first.Id);
            result = await engine.RunRoundAsync(cloud, account);
            check(result.IsFullyVerified && !cloud.AllObjectPaths().Any(p => p.Contains($"/cards/{first.Id}/") ||
                System.Text.Encoding.UTF8.GetString(cloud.PeekObject(p)!).Contains("v1-private")), "删除迁移卡的所有远端内容");
        }
        var stale = await coordinator.SyncOnceAsync(default);
        check(!stale.Success, "旧客户端不能继续写入已升级的库");
        var next = new NotesService(Path.Combine(root, "fresh", "notes"), Dispatcher.CurrentDispatcher,
            Console.Error.WriteLine, null, _ => { }, _ => { }, _ => Task.FromResult<string?>(null));
        next.ConfigureSync(Path.Combine(root, "fresh", "backup"));
        var preview = await next.PreviewConnectionAsync(cloud, account, default);
        check(preview.IsComplete && preview.RemoteActiveCount == 1, "新版空设备预览保留卡");
        await next.ConnectAsync(Path.Combine(root, "fresh"), cloud, account, "fresh", preview, default);
        check(next.SyncStatus.State == SyncStateKind.Synced && next.GetById(first.Id) == null &&
            next.GetById(keep.Id)?.Content == "v1-keep" &&
            next.ActiveSqliteLibrary!.GetVerifiedBlob(SyncCanonical.ComputeSha256Hex(png))!.SequenceEqual(png),
            "空设备独立重建共享原图，目标不复活");
        next.ShutdownSync();
    }
}
