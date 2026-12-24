namespace QBox.Core.Storage;

/// <summary>
/// 分模块存储统计路径配置。
/// </summary>
public sealed record StorageScanPaths(
    string ClipboardDir,
    string CaptureHistoryDir,
    string NotesDir,
    string DesktopLayoutPath,
    string IndexDir,
    string LogsDir);

/// <summary>
/// 单个模块的只读存储统计报告；读取失败时标记 SizeUnknown = true，绝不把未知大小显示为 0。
/// </summary>
public sealed record StorageCategoryReport(
    string Id,
    string Name,
    string Path,
    long Bytes,
    int FileCount,
    long ReclaimableBytes,
    bool SizeUnknown,
    DateTimeOffset MeasuredAtUtc,
    string? Note = null);

public sealed record StorageCleanupResult(long FreedBytes, int DeletedFiles, string[] Failures);

/// <summary>
/// 分模块统计存储占用并提供安全缓存清理（仅清理明确可重建的 .tmp 临时文件与旧 .log 文件）。
/// </summary>
public static class StorageUsageAnalyzer
{
    public static IReadOnlyList<StorageCategoryReport> Analyze(StorageScanPaths paths, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var now = DateTimeOffset.UtcNow;
        return
        [
            ScanDirectory("clipboard", "剪贴板历史", paths.ClipboardDir, now, token, reclaimTempOnly: true),
            ScanDirectory("capture-history", "截图历史", paths.CaptureHistoryDir, now, token, reclaimTempOnly: true),
            ScanDirectory("notes", "速记与附件", paths.NotesDir, now, token, reclaimTempOnly: true, note: "正文与历史修订只读统计"),
            ScanSingleFile("desktop-layout", "桌面布局", paths.DesktopLayoutPath, now),
            ScanDirectory("index", "搜索索引", paths.IndexDir, now, token, reclaimTempOnly: true, note: "索引主体只读统计"),
            ScanDirectory("logs", "运行日志与缓存", paths.LogsDir, now, token, reclaimTempOnly: false)
        ];
    }

    public static StorageCleanupResult CleanupRebuildableCaches(StorageScanPaths paths, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        long freed = 0;
        var deleted = 0;
        var failures = new List<string>();
        var cutoffUtc = DateTime.UtcNow.AddDays(-7);

        void CleanDir(string dir, bool includeOldLogs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    token.ThrowIfCancellationRequested();
                    var ext = Path.GetExtension(file);
                    var isTemp = ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase);
                    var isOldLog = includeOldLogs && ext.Equals(".log", StringComparison.OrdinalIgnoreCase) &&
                                   File.GetLastWriteTimeUtc(file) < cutoffUtc;
                    if (!isTemp && !isOldLog) continue;
                    try
                    {
                        var len = new FileInfo(file).Length;
                        File.Delete(file);
                        freed += len;
                        deleted++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        failures.Add($"{Path.GetFileName(file)}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add($"{dir}: {ex.Message}");
            }
        }

        CleanDir(paths.ClipboardDir, includeOldLogs: false);
        CleanDir(paths.CaptureHistoryDir, includeOldLogs: false);
        CleanDir(paths.NotesDir, includeOldLogs: false);
        CleanDir(paths.IndexDir, includeOldLogs: false);
        CleanDir(paths.LogsDir, includeOldLogs: true);
        return new(freed, deleted, failures.ToArray());
    }

    private static StorageCategoryReport ScanDirectory(
        string id,
        string name,
        string path,
        DateTimeOffset now,
        CancellationToken token,
        bool reclaimTempOnly,
        string? note = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new(id, name, path, 0, 0, 0, true, now, "未配置路径");
        if (!Directory.Exists(path))
            return new(id, name, path, 0, 0, 0, false, now, "目录不存在（尚无数据）");

        long bytes = 0;
        long reclaimable = 0;
        var count = 0;
        var cutoffUtc = DateTime.UtcNow.AddDays(-7);
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                var info = new FileInfo(file);
                var len = info.Length;
                bytes += len;
                count++;
                var ext = info.Extension;
                if (ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase) ||
                    (!reclaimTempOnly && ext.Equals(".log", StringComparison.OrdinalIgnoreCase) && info.LastWriteTimeUtc < cutoffUtc))
                {
                    reclaimable += len;
                }
            }
            return new(id, name, path, bytes, count, reclaimable, false, now, note);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(id, name, path, 0, 0, 0, true, now, "无权限或无法读取：" + ex.Message);
        }
    }

    private static StorageCategoryReport ScanSingleFile(string id, string name, string path, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new(id, name, path, 0, 0, 0, true, now, "未配置路径");
        if (!File.Exists(path))
            return new(id, name, path, 0, 0, 0, false, now, "尚无文件");
        try
        {
            var len = new FileInfo(path).Length;
            return new(id, name, path, len, 1, 0, false, now, "布局快照文件");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(id, name, path, 0, 0, 0, true, now, "无权限或无法读取：" + ex.Message);
        }
    }
}
