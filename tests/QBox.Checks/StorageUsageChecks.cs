using QBox.Core.Storage;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class StorageUsageChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("存储空间统计纯只读汇总且支持 logs 目录与 errors.log 并存不双计 (S2)", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-storage-check-" + Guid.NewGuid().ToString("N"));
            var clip = Path.Combine(root, "clipboard");
            var notes = Path.Combine(root, "notes");
            var logs = Path.Combine(root, "logs");
            Directory.CreateDirectory(clip);
            Directory.CreateDirectory(notes);
            Directory.CreateDirectory(logs);
            try
            {
                var keepJson = Path.Combine(clip, "index.json");
                var clipTemp = Path.Combine(clip, "stale.tmp");
                var unrelatedNoteTmp = Path.Combine(notes, "unrelated.tmp");
                var oldLog = Path.Combine(logs, "old.log");
                var errLog = Path.Combine(root, "errors.log");
                File.WriteAllBytes(keepJson, new byte[120]);
                File.WriteAllBytes(clipTemp, new byte[50]);
                File.WriteAllBytes(unrelatedNoteTmp, new byte[40]);
                File.WriteAllBytes(oldLog, new byte[80]);
                File.SetLastWriteTimeUtc(oldLog, DateTime.UtcNow.AddDays(-10));
                File.WriteAllBytes(errLog, new byte[64]);

                // 1. 仅 logs 目录 + 仅 errors.log + 两者并存
                var bothPaths = new StorageScanPaths(
                    clip,
                    Path.Combine(root, "capture-history"),
                    notes,
                    Path.Combine(root, "desktop-organization.json"),
                    Path.Combine(root, "index"),
                    logs,
                    errLog);

                var bothReports = StorageUsageAnalyzer.Analyze(bothPaths);
                var clipReport = bothReports.Single(r => r.Id == "clipboard");
                Equal(170L, clipReport.Bytes);
                Equal(0L, clipReport.ReclaimableBytes);
                Equal(40L, bothReports.Single(r => r.Id == "notes").Bytes);
                // logs 目录 (80) + errors.log (64) = 144，绝不扫描父目录中的剪贴板/速记数据
                var logsBoth = bothReports.Single(r => r.Id == "logs");
                Equal(144L, logsBoth.Bytes);
                Equal(2, logsBoth.FileCount);

                // 2. 仅 errors.log
                var errOnly = StorageUsageAnalyzer.Analyze(bothPaths with { LogsDir = Path.Combine(root, "no-logs") })
                    .Single(r => r.Id == "logs");
                Equal(64L, errOnly.Bytes);
                Equal(1, errOnly.FileCount);

                // 3. 仅 logs 目录
                var dirOnly = StorageUsageAnalyzer.Analyze(bothPaths with { ErrorLogPath = null })
                    .Single(r => r.Id == "logs");
                Equal(80L, dirOnly.Bytes);
                Equal(1, dirOnly.FileCount);

                Throws<OperationCanceledException>(() => StorageUsageAnalyzer.Analyze(bothPaths, new CancellationToken(true)));

                // 只读统计后所有文件（含 .tmp 与旧 .log）必须完好无损
                True(File.Exists(keepJson));
                True(File.Exists(clipTemp));
                True(File.Exists(unrelatedNoteTmp));
                True(File.Exists(oldLog));
                True(File.Exists(errLog));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });
    }
}
