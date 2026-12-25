using QBox.Core.Storage;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class StorageUsageChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("存储空间统计仅汇总不误删未知 .tmp，仅清理允许目录中的旧日志 (F08)", () =>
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
                var freshLog = Path.Combine(logs, "active.log");
                var oldLog = Path.Combine(logs, "old.log");
                File.WriteAllBytes(keepJson, new byte[120]);
                File.WriteAllBytes(clipTemp, new byte[50]);
                File.WriteAllBytes(unrelatedNoteTmp, new byte[40]);
                File.WriteAllBytes(freshLog, new byte[30]);
                File.WriteAllBytes(oldLog, new byte[80]);
                File.SetLastWriteTimeUtc(oldLog, DateTime.UtcNow.AddDays(-10));

                var paths = new StorageScanPaths(
                    clip,
                    Path.Combine(root, "capture-history"),
                    notes,
                    Path.Combine(root, "desktop-organization.json"),
                    Path.Combine(root, "index"),
                    logs);

                var reports = StorageUsageAnalyzer.Analyze(paths);
                var clipReport = reports.Single(r => r.Id == "clipboard");
                Equal(170L, clipReport.Bytes);
                Equal(0L, clipReport.ReclaimableBytes);
                True(!clipReport.SizeUnknown);

                var notesReport = reports.Single(r => r.Id == "notes");
                Equal(40L, notesReport.Bytes);
                Equal(0L, notesReport.ReclaimableBytes);

                var logsReport = reports.Single(r => r.Id == "logs");
                Equal(110L, logsReport.Bytes);
                Equal(80L, logsReport.ReclaimableBytes);

                Throws<OperationCanceledException>(() => StorageUsageAnalyzer.Analyze(paths, new CancellationToken(true)));

                var cleaned = StorageUsageAnalyzer.CleanupRebuildableCaches(paths);
                Equal(80L, cleaned.FreedBytes);
                Equal(1, cleaned.DeletedFiles);
                True(File.Exists(keepJson));
                True(File.Exists(clipTemp));
                True(File.Exists(unrelatedNoteTmp));
                True(File.Exists(freshLog));
                True(!File.Exists(oldLog));

                // Fix #5：当 LogsDir 指向单个 errors.log 文件时，仅统计该文件大小，绝不扫描父目录中的其他业务数据
                var singleErrLog = Path.Combine(root, "errors.log");
                File.WriteAllBytes(singleErrLog, new byte[64]);
                var singleReports = StorageUsageAnalyzer.Analyze(paths with { LogsDir = singleErrLog });
                var singleLogReport = singleReports.Single(r => r.Id == "logs");
                Equal(64L, singleLogReport.Bytes);
                Equal(1, singleLogReport.FileCount);
                True(!singleLogReport.SizeUnknown);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });
    }
}
