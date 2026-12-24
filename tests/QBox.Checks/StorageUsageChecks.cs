using QBox.Core.Storage;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class StorageUsageChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("存储空间统计支持分模块汇总、取消与仅清理临时文件/旧日志", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-storage-check-" + Guid.NewGuid().ToString("N"));
            var clip = Path.Combine(root, "clipboard");
            var logs = Path.Combine(root, "logs");
            Directory.CreateDirectory(clip);
            Directory.CreateDirectory(logs);
            try
            {
                var keepJson = Path.Combine(clip, "index.json");
                var tempFile = Path.Combine(clip, "stale.tmp");
                var oldLog = Path.Combine(logs, "old.log");
                File.WriteAllBytes(keepJson, new byte[120]);
                File.WriteAllBytes(tempFile, new byte[50]);
                File.WriteAllBytes(oldLog, new byte[80]);
                File.SetLastWriteTimeUtc(oldLog, DateTime.UtcNow.AddDays(-10));

                var paths = new StorageScanPaths(
                    clip,
                    Path.Combine(root, "capture-history"),
                    Path.Combine(root, "notes"),
                    Path.Combine(root, "desktop-organization.json"),
                    Path.Combine(root, "index"),
                    logs);

                var reports = StorageUsageAnalyzer.Analyze(paths);
                var clipReport = reports.Single(r => r.Id == "clipboard");
                Equal(170L, clipReport.Bytes);
                Equal(50L, clipReport.ReclaimableBytes);
                True(!clipReport.SizeUnknown);

                Throws<OperationCanceledException>(() => StorageUsageAnalyzer.Analyze(paths, new CancellationToken(true)));

                var cleaned = StorageUsageAnalyzer.CleanupRebuildableCaches(paths);
                Equal(130L, cleaned.FreedBytes);
                Equal(2, cleaned.DeletedFiles);
                True(File.Exists(keepJson));
                True(!File.Exists(tempFile));
                True(!File.Exists(oldLog));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });
    }
}
