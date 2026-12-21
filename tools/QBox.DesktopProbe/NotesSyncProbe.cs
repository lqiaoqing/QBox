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
        await VerifyLegacyMigrationAsync(root, account, Check);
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
