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

/// <summary>
/// 经过安全规则筛选后的可清理文件候选；预览与实际执行共用同一份候选清单。
/// </summary>
public sealed record CleanableCandidate(
    string CategoryId,
    string FullPath,
    long Bytes,
    DateTime LastWriteTimeUtc,
    string Reason);

public sealed record StorageCleanupResult(long FreedBytes, int DeletedFiles, string[] Failures);

/// <summary>
/// 分模块统计存储占用并提供安全缓存清理。
/// 为避免误删未知 .tmp、活动写入或共享附件，仅允许清理日志目录中超过 7 天且非重解析点的旧 .log 文件。
/// </summary>
public static class StorageUsageAnalyzer
{
    private static readonly TimeSpan LogRetentionAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan ActiveWriteGuardAge = TimeSpan.FromMinutes(5);

    public static IReadOnlyList<StorageCategoryReport> Analyze(StorageScanPaths paths, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var now = DateTimeOffset.UtcNow;
        var logCutoffUtc = now.UtcDateTime - LogRetentionAge;
        var activeCutoffUtc = now.UtcDateTime - ActiveWriteGuardAge;
        return
        [
            ScanDirectory("clipboard", "剪贴板历史", paths.ClipboardDir, now, token, allowOldLogsCleanup: false, logCutoffUtc, activeCutoffUtc, note: "历史与临时文件仅只读统计"),
            ScanDirectory("capture-history", "截图历史", paths.CaptureHistoryDir, now, token, allowOldLogsCleanup: false, logCutoffUtc, activeCutoffUtc, note: "仅只读统计"),
            ScanDirectory("notes", "速记与附件", paths.NotesDir, now, token, allowOldLogsCleanup: false, logCutoffUtc, activeCutoffUtc, note: "正文、附件与历史修订仅只读统计"),
            ScanSingleFile("desktop-layout", "桌面布局", paths.DesktopLayoutPath, now),
            ScanDirectory("index", "搜索索引", paths.IndexDir, now, token, allowOldLogsCleanup: false, logCutoffUtc, activeCutoffUtc, note: "索引主体仅只读统计"),
            File.Exists(paths.LogsDir)
                ? ScanSingleFile("logs", "运行日志与缓存", paths.LogsDir, now)
                : ScanDirectory("logs", "运行日志与缓存", paths.LogsDir, now, token, allowOldLogsCleanup: true, logCutoffUtc, activeCutoffUtc, note: "仅超过 7 天的旧 .log 文件可清理")
        ];
    }

    /// <summary>
    /// 扫描当前可安全清理的候选文件清单，供界面预览和执行阶段复用。
    /// </summary>
    public static IReadOnlyList<CleanableCandidate> FindCleanableCandidates(StorageScanPaths paths, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var results = new List<CleanableCandidate>();
        if (string.IsNullOrWhiteSpace(paths.LogsDir) || !Directory.Exists(paths.LogsDir))
            return results;

        var nowUtc = DateTime.UtcNow;
        var logCutoffUtc = nowUtc - LogRetentionAge;
        var activeCutoffUtc = nowUtc - ActiveWriteGuardAge;
        foreach (var info in EnumerateRegularFilesSafe(paths.LogsDir, token, out _))
        {
            token.ThrowIfCancellationRequested();
            if (IsSafeOldLogCandidate(info, logCutoffUtc, activeCutoffUtc))
            {
                results.Add(new CleanableCandidate(
                    "logs",
                    info.FullName,
                    info.Length,
                    info.LastWriteTimeUtc,
                    "超过 7 天的运行日志"));
            }
        }
        return results;
    }

    /// <summary>
    /// 仅删除候选清单中执行前仍通过安全复核的文件（普通文件、非重解析点、非近期写入且仍为旧 .log）。
    /// </summary>
    public static StorageCleanupResult CleanupCandidates(IReadOnlyList<CleanableCandidate> candidates, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        long freed = 0;
        var deleted = 0;
        var failures = new List<string>();
        var nowUtc = DateTime.UtcNow;
        var logCutoffUtc = nowUtc - LogRetentionAge;
        var activeCutoffUtc = nowUtc - ActiveWriteGuardAge;

        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (candidate.CategoryId != "logs" || string.IsNullOrWhiteSpace(candidate.FullPath))
                continue;
            try
            {
                if (!File.Exists(candidate.FullPath))
                    continue;
                var info = new FileInfo(candidate.FullPath);
                if (!IsSafeOldLogCandidate(info, logCutoffUtc, activeCutoffUtc))
                    continue;
                var len = info.Length;
                File.Delete(info.FullName);
                freed += len;
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add($"{Path.GetFileName(candidate.FullPath)}: {ex.Message}");
            }
        }
        return new(freed, deleted, failures.ToArray());
    }

    public static StorageCleanupResult CleanupRebuildableCaches(StorageScanPaths paths, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var candidates = FindCleanableCandidates(paths, token);
        return CleanupCandidates(candidates, token);
    }

    private static bool IsSafeOldLogCandidate(FileInfo info, DateTime logCutoffUtc, DateTime activeCutoffUtc)
    {
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            return false;
        if (!info.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase))
            return false;
        var mtimeUtc = info.LastWriteTimeUtc;
        return mtimeUtc < logCutoffUtc && mtimeUtc < activeCutoffUtc;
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
        bool allowOldLogsCleanup,
        DateTime logCutoffUtc,
        DateTime activeCutoffUtc,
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
        long reclaimable = 0;
        var count = 0;
        foreach (var info in files)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var len = info.Length;
                bytes += len;
                count++;
                if (allowOldLogsCleanup && IsSafeOldLogCandidate(info, logCutoffUtc, activeCutoffUtc))
                    reclaimable += len;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error ??= ex.Message;
            }
        }
        var finalNote = error != null
            ? (string.IsNullOrWhiteSpace(note) ? "部分目录无法读取：" + error : $"{note}（部分无法读取）")
            : note;
        return new(id, name, path, bytes, count, reclaimable, error != null && count == 0, now, finalNote);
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
            return new(id, name, path, info.Length, 1, 0, false, now, "布局快照文件");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(id, name, path, 0, 0, 0, true, now, "无权限或无法读取：" + ex.Message);
        }
    }
}
