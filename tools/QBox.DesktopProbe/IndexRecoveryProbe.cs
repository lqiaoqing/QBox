using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using QBox.Desktop;
using QBox.Windows.Indexing;

internal static class IndexRecoveryProbe
{
    internal static async Task Run(MainWindow window, string root)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        FieldInfo Field(string name) => typeof(MainWindow).GetField(name, flags)!;
        object? Get(string name) => Field(name).GetValue(window);
        object? Call(string name) => typeof(MainWindow).GetMethod(name, flags)!.Invoke(window, null);
        static async Task Until(Func<bool> ready, string stage)
        {
            var deadline = Environment.TickCount64 + 22000;
            while (!ready())
            {
                if (Environment.TickCount64 > deadline) throw new TimeoutException(stage);
                await Task.Delay(80);
            }
        }

        var attempts = 0;
        // 保留真实轮询、租约、清理与重试逻辑，仅替换提权入口。子进程故意留下 Watching 状态后异常退出。
        Process? Launch(ProcessStartInfo request)
        {
            var job = request.ArgumentList[request.ArgumentList.IndexOf("--sync-worker") + 1];
            if (!IndexJobLease.IsHeld(job)) throw new InvalidDataException("missing lease");
            File.WriteAllText(Path.Combine(job, "status.json"),
                """{"state":"Watching","drives":[{"drive":"X:","stage":"probe","processed":0,"files":123}]}""");
            JobDirectoryCleanup.CleanupStaleDirectories(Path.Combine(root, "jobs"), TimeSpan.FromSeconds(30),
                now: DateTimeOffset.UtcNow.AddHours(1));
            if (!File.Exists(Path.Combine(job, "status.json"))) throw new InvalidDataException("active job removed");
            if (Interlocked.Increment(ref attempts) == 4) throw new Win32Exception(1223);
            var child = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            if (Path.GetFileNameWithoutExtension(child.FileName) == "dotnet") child.ArgumentList.Add(typeof(Program).Assembly.Location);
            child.ArgumentList.Add("--probe-wait");
            return Process.Start(child);
        }
        Field("_launchIndexWorker").SetValue(window, (Func<ProcessStartInfo, Process?>)Launch);
        var first = (Task)Call("UpdateAsync")!;
        await Until(() => Get("_realtime") is true, "first watch");
        await first;
        var exit = Environment.TickCount64;
        await Until(() => attempts == 2 && Get("_realtime") is true, "recovered watch");
        if (Environment.TickCount64 - exit < 9500) throw new InvalidDataException("early retry");
        await Until(() => Get("_update") == null && Get("_workerWarning") is string s && s.Contains("已停止"), "retry limit");
        Field("_lastWatchRetry").SetValue(window, -1L);
        var manual = (Task)Call("UpdateAsync")!;
        await Until(() => Get("_realtime") is true, "manual watch");
        Call("ToggleAutoUpdate");
        await manual;
        Call("ToggleAutoUpdate");
        await Until(() => attempts == 4 && Get("_update") == null && Get("_notice") is string s && s.Contains("已取消管理员授权"), "cancel UAC");
        await Task.Delay(11000);
        if (attempts != 4 || Directory.EnumerateDirectories(Path.Combine(root, "jobs")).Any())
            throw new InvalidDataException("unexpected retry or stale lease");
        Console.WriteLine("PASS lease, unexpected exit, recovery, retry limit, manual stop, UAC cancellation");
    }
}
