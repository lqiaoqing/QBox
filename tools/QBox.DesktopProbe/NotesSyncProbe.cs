using System.IO;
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
        var previous = new SyncCoordinator(legacy, Path.Combine(upgrade, "notes-backups"));
        var oldCloud = new InMemoryCloudNoteStore();
        var initial = await previous.EnableAndInitialSyncAsync(oldCloud, account, "legacy",
            await previous.PreviewAsync(oldCloud, account, default), default);
        Check(initial.Success, "旧版云库准备");
        previous.RecordLocalCardChange(legacy.Create("queued"), SyncRevisionKind.Put);
        var credentials = new NoteSyncCredentialStore(upgrade);
        credentials.Save(account, "probe-only");
        var upgraded = Open(upgrade, enabled: true);
        var connected = upgraded.IsSqliteActive && upgraded.IsSyncEnabled;
        upgraded.ConfigureSync(Path.Combine(upgrade, "notes-backups"), oldCloud, account);
        credentials.Clear();
        Check(connected && upgraded.Query().Length == 2, "旧版启动自动迁移");
        await Task.Delay(5000);
        Check(upgraded.ActiveSqliteLibrary!.GetPendingOutbox().Length == 0 &&
            upgraded.SyncStatus.State == SyncStateKind.Synced, "启动自动补传");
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
    }
}
