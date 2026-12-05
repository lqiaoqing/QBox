namespace QBox.Windows;

public sealed class DesktopFileWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];

    public DesktopFileWatcher(Action<string?, string?> changed)
    {
        var directories = new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory) };
        try
        {
            foreach (var path in directories.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var watcher = new FileSystemWatcher(path) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                    NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime };
                _watchers.Add(watcher);
                watcher.Renamed += (_, e) => changed(e.OldFullPath, e.FullPath);
                watcher.Changed += (_, _) => changed(null, null);
                watcher.Created += (_, _) => changed(null, null);
                watcher.Deleted += (_, e) => changed(e.FullPath, null);
                // 缓冲区溢出也触发一次完整枚举，避免变化停在上一次快照。
                watcher.Error += (_, _) => changed(null, null);
                watcher.EnableRaisingEvents = true;
            }
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        foreach (var watcher in _watchers) watcher.Dispose();
        _watchers.Clear();
    }
}
