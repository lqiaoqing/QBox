namespace QBox.Windows.Indexing;

/// <summary>
/// 仅回收无活动租约且长期未更新的后台索引任务目录。
/// </summary>
public static class JobDirectoryCleanup
{
    public static void CleanupStaleDirectories(
        string jobsRoot,
        TimeSpan maxAge,
        string? excludeDirectory = null,
        DateTimeOffset? now = null)
    {
        if (!Directory.Exists(jobsRoot)) return;
        var currentUtc = (now ?? DateTimeOffset.UtcNow).UtcDateTime;
        var excluded = string.IsNullOrEmpty(excludeDirectory) ? null : Path.GetFullPath(excludeDirectory);
        IEnumerable<string> directories;
        try { directories = Directory.EnumerateDirectories(jobsRoot); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }

        foreach (var directory in directories)
        {
            if (excluded != null && string.Equals(Path.GetFullPath(directory), excluded, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var latestWriteUtc = Directory.GetLastWriteTimeUtc(directory);
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    var fileWriteUtc = File.GetLastWriteTimeUtc(file);
                    if (fileWriteUtc > latestWriteUtc) latestWriteUtc = fileWriteUtc;
                }
                // 递归删除可能在遇到仍被占用的 lease 之前就删除活动任务的状态文件。
                if (currentUtc - latestWriteUtc >= maxAge && !IndexJobLease.IsHeld(directory))
                    Directory.Delete(directory, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public static void TryDeleteDirectory(string directory)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
