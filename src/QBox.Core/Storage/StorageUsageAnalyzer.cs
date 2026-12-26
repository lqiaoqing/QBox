namespace QBox.Core.Storage;

/// <summary>
/// 分模块存储统计路径配置（纯只读统计）。
/// </summary>
public sealed record StorageScanPaths(
    string ClipboardDir,
    string CaptureHistoryDir,
    string NotesDir,
    string DesktopLayoutPath,
    string IndexDir,
    string LogsDir,
    string? ErrorLogPath = null);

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

/// <summary>
/// 分模块只读统计存储占用，不执行任何文件删除或修改。
/// 支持 logs 目录与根目录 errors.log 并存汇总，绝不扫描整个状态目录。
/// </summary>
public static class StorageUsageAnalyzer
{
    public static IReadOnlyList<StorageCategoryReport> Analyze(StorageScanPaths paths, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var now = DateTimeOffset.UtcNow;
        return
        [
            ScanDirectory("clipboard", "剪贴板历史", paths.ClipboardDir, now, token, note: "只读统计"),
            ScanDirectory("capture-history", "截图历史", paths.CaptureHistoryDir, now, token, note: "只读统计"),
            ScanDirectory("notes", "速记与附件", paths.NotesDir, now, token, note: "正文、附件与历史修订只读统计"),
            ScanSingleFile("desktop-layout", "桌面布局", paths.DesktopLayoutPath, now),
            ScanDirectory("index", "搜索索引", paths.IndexDir, now, token, note: "索引主体只读统计"),
            ScanLogs(paths.LogsDir, paths.ErrorLogPath, now, token)
        ];
    }

    private static StorageCategoryReport ScanLogs(string logsDir, string? errorLogPath, DateTimeOffset now, CancellationToken token)
    {
        long totalBytes = 0;
        var totalFiles = 0;
        var anyFound = false;
        var anyError = false;
        var parts = new List<string>(2);

        if (!string.IsNullOrWhiteSpace(logsDir))
        {
            if (File.Exists(logsDir))
            {
                var r = ScanSingleFile("logs", "运行日志与缓存", logsDir, now);
                if (r.SizeUnknown) anyError = true;
                else { totalBytes += r.Bytes; totalFiles += r.FileCount; anyFound = true; parts.Add(logsDir); }
            }
            else if (Directory.Exists(logsDir))
            {
                var r = ScanDirectory("logs", "运行日志与缓存", logsDir, now, token, note: "只读统计");
                if (r.SizeUnknown) anyError = true;
                else { totalBytes += r.Bytes; totalFiles += r.FileCount; anyFound = true; parts.Add(logsDir); }
            }
        }

        if (!string.IsNullOrWhiteSpace(errorLogPath) &&
            !string.Equals(errorLogPath, logsDir, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(errorLogPath))
        {
            var r = ScanSingleFile("logs", "运行日志与缓存", errorLogPath, now);
            if (r.SizeUnknown) anyError = true;
            else { totalBytes += r.Bytes; totalFiles += r.FileCount; anyFound = true; parts.Add(errorLogPath); }
        }

        if (!anyFound && !anyError)
            return new("logs", "运行日志与缓存", logsDir ?? "", 0, 0, 0, false, now, "尚无日志文件");
        if (anyError && !anyFound)
            return new("logs", "运行日志与缓存", logsDir ?? "", 0, 0, 0, true, now, "无权限或无法读取");

        var displayPath = parts.Count > 0 ? string.Join(" + ", parts) : (logsDir ?? "");
        return new("logs", "运行日志与缓存", displayPath, totalBytes, totalFiles, 0, false, now, "只读统计");
    }

    private static List<FileInfo> EnumerateRegularFilesSafe(string rootDir, CancellationToken token, out string? error)
    {
        error = null;
        var files = new List<FileInfo>();
        var pending = new Stack<string>();
        pending.Push(rootDir);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var current = pending.Pop();
            try
            {
                var dirInfo = new DirectoryInfo(current);
                if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                foreach (var entry in dirInfo.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    if (entry is DirectoryInfo subDir)
                        pending.Push(subDir.FullName);
                    else if (entry is FileInfo fileInfo)
                        files.Add(fileInfo);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error ??= ex.Message;
            }
        }
        return files;
    }

    private static StorageCategoryReport ScanDirectory(
        string id,
        string name,
        string path,
        DateTimeOffset now,
        CancellationToken token,
        string? note = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new(id, name, path, 0, 0, 0, true, now, "未配置路径");
        if (!Directory.Exists(path))
            return new(id, name, path, 0, 0, 0, false, now, "目录不存在（尚无数据）");

        var files = EnumerateRegularFilesSafe(path, token, out var error);
        if (error != null && files.Count == 0)
            return new(id, name, path, 0, 0, 0, true, now, "无权限或无法读取：" + error);

        long bytes = 0;
        var count = 0;
        foreach (var info in files)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                bytes += info.Length;
                count++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error ??= ex.Message;
            }
        }
        var finalNote = error != null
            ? (string.IsNullOrWhiteSpace(note) ? "部分目录无法读取：" + error : $"{note}（部分无法读取）")
            : note;
        return new(id, name, path, bytes, count, 0, error != null && count == 0, now, finalNote);
    }

    private static StorageCategoryReport ScanSingleFile(string id, string name, string path, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new(id, name, path, 0, 0, 0, true, now, "未配置路径");
        if (!File.Exists(path))
            return new(id, name, path, 0, 0, 0, false, now, "尚无文件");
        try
        {
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                return new(id, name, path, 0, 0, 0, true, now, "跳过重解析点");
            return new(id, name, path, info.Length, 1, 0, false, now, "只读统计");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(id, name, path, 0, 0, 0, true, now, "无权限或无法读取：" + ex.Message);
        }
    }
}
