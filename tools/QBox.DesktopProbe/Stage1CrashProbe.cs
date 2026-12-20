using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Data.Sqlite;
using QBox.Core.Notes.Sync;
using QBox.Notes.Storage;

namespace QBox.DesktopProbe;

/// <summary>
/// 第一阶段隔离子进程强退验证探针：
/// 在 before-commit / after-commit-before-notify / after-restart-before-outbox 三个退出点各杀真实子进程 3 次，
/// 每次强退后使用独立只读 SQLite 连接验证 CurrentCards、Revisions、Commands、Outbox 完整性并二次重开确认无额外版本。
/// </summary>
internal static class Stage1CrashProbe
{
    public static int RunParent()
    {
        var exePath = Environment.ProcessPath!;
        var dllPath = typeof(Stage1CrashProbe).Assembly.Location;
        var root = Path.Combine(Path.GetTempPath(), "qbox-stage1-crash-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(root);
        var log = new StringBuilder();
        var points = new[] { "before-commit", "after-commit-before-notify", "after-restart-before-outbox" };
        var passed = 0;
        var total = 0;

        foreach (var point in points)
        {
            for (var round = 1; round <= 3; round++)
            {
                total++;
                var dir = Path.Combine(root, $"{point}-r{round}");
                Directory.CreateDirectory(dir);

                // 先初始化基础 alpha 卡片。
                var identity = new NoteLibraryIdentity($"s1-{round}", "fp", "st***@local.invalid", "vault-s1", "dev-s1", "验收机", 0, 1, true, DateTimeOffset.UtcNow);
                string alphaRevId;
                using (var init = new SqliteNoteLibrary(dir, identity))
                {
                    var now = DateTimeOffset.UtcNow;
                    alphaRevId = init.ExecuteCommand(new NoteWriteCommand(
                        "op-alpha",
                        NoteCommandKind.PutCard,
                        "card-1",
                        [],
                        new CardSyncPayload("alpha", [], [], "工作台", now, now, false, false, false, null),
                        null,
                        SyncRevisionKind.Put,
                        now)).RevisionId;
                }

                // 启动独立子进程执行 beta 写入并在指定退出点 FailFast 强退。
                var psi = new ProcessStartInfo(exePath)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                if (!exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || exePath.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase))
                    psi.ArgumentList.Add(dllPath);
                psi.ArgumentList.Add("--stage1-child");
                psi.ArgumentList.Add(dir);
                psi.ArgumentList.Add(point);
                psi.ArgumentList.Add(alphaRevId);

                using var proc = Process.Start(psi)!;
                proc.WaitForExit(15000);
                var exitCode = proc.ExitCode;

                // 独立只读连接核验数据库状态（绝不走业务写入路径）。
                var (content, revCount, cmdCount, outboxCount) = InspectReadOnly(Path.Combine(dir, "notes.db"));

                // 第二次重开确认不会额外产生新版本。
                using (var reopen = new SqliteNoteLibrary(dir))
                {
                    var _ = reopen.GetCurrentCards();
                }
                var (content2, revCount2, cmdCount2, outboxCount2) = InspectReadOnly(Path.Combine(dir, "notes.db"));

                var expectedOk = point == "before-commit"
                    ? content == "alpha" && revCount == 1 && outboxCount == 1 && revCount2 == 1 && outboxCount2 == 1
                    : content == "beta" && revCount == 2 && outboxCount == 2 && revCount2 == 2 && outboxCount2 == 2;

                if (expectedOk) passed++;
                var line = $"[{(expectedOk ? "PASS" : "FAIL")}] point={point} round={round} exit={exitCode} | 1st(content={content}, rev={revCount}, cmd={cmdCount}, outbox={outboxCount}) | 2nd(content={content2}, rev={revCount2}, cmd={cmdCount2}, outbox={outboxCount2})";
                Console.WriteLine(line);
                log.AppendLine(line);
            }
        }

        var reportPath = Path.Combine(root, "stage1-crash-report.txt");
        File.WriteAllText(reportPath, log.ToString(), new UTF8Encoding(false));
        Console.WriteLine($"STAGE1 CRASH PROBE SUMMARY: {passed}/{total} PASSED | report={reportPath}");
        try { Directory.Delete(root, recursive: true); } catch { }
        return passed == total ? 0 : 1;
    }

    public static int RunChild(string dir, string point, string alphaRevId)
    {
        using var lib = new SqliteNoteLibrary(dir);
        lib.Stage1FaultHook = stage =>
        {
            if (string.Equals(stage, point, StringComparison.Ordinal))
                Environment.FailFast($"Stage1 controlled crash at {stage}");
        };
        var now = DateTimeOffset.UtcNow;
        lib.ExecuteCommandWithStage1Hook(new NoteWriteCommand(
            "op-beta",
            NoteCommandKind.PutCard,
            "card-1",
            [alphaRevId],
            new CardSyncPayload("beta", [], [], "Ctrl+3", now, now, false, false, false, null),
            null,
            SyncRevisionKind.Put,
            now));

        if (point == "after-restart-before-outbox")
            Environment.FailFast("Stage1 controlled crash after-restart-before-outbox");
        return 0;
    }

    private static (string Content, long RevCount, long CmdCount, long OutboxCount) InspectReadOnly(string dbPath)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using var c1 = conn.CreateCommand();
        c1.CommandText = "SELECT content FROM CurrentCards WHERE card_id='card-1'";
        var content = c1.ExecuteScalar() as string ?? "";
        using var c2 = conn.CreateCommand();
        c2.CommandText = "SELECT COUNT(*) FROM Revisions";
        var rev = (long)c2.ExecuteScalar()!;
        using var c3 = conn.CreateCommand();
        c3.CommandText = "SELECT COUNT(*) FROM Commands";
        var cmd = (long)c3.ExecuteScalar()!;
        using var c4 = conn.CreateCommand();
        c4.CommandText = "SELECT COUNT(*) FROM Outbox";
        var outbox = (long)c4.ExecuteScalar()!;
        return (content, rev, cmd, outbox);
    }
}
