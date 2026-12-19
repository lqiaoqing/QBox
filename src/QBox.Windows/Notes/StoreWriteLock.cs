using QBox.Core.Notes.Sync;

namespace QBox.Windows.Notes;

/// <summary>
/// 本地速记库单写锁：规范化目录路径并校验重解析点，防止多进程并发写入同一活动速记库。
/// </summary>
public sealed class StoreWriteLock : IDisposable
{
    private FileStream? _stream;
    private readonly string _lockPath;

    private StoreWriteLock(string lockPath, FileStream stream)
    {
        _lockPath = lockPath;
        _stream = stream;
    }

    public static StoreWriteLock? TryAcquire(string notesDirectory, out string? error)
    {
        try
        {
            var full = Path.GetFullPath(notesDirectory);
            Directory.CreateDirectory(full);
            var attrs = File.GetAttributes(full);
            if (attrs.HasFlag(FileAttributes.ReparsePoint))
            {
                error = "速记目录为符号链接/重解析点，请先复制到本地独立目录后再开启同步";
                return null;
            }

            var syncDir = Path.Combine(full, SyncProtocolConstants.LocalSyncFolderName);
            Directory.CreateDirectory(syncDir);
            var lockPath = Path.Combine(syncDir, "writer.lock");
            var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            error = null;
            return new StoreWriteLock(lockPath, stream);
        }
        catch (IOException)
        {
            error = "另一个 QBox 进程正在写入此速记目录，已阻止双开并发写入";
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            error = "无权访问速记目录写锁文件";
            return null;
        }
    }

    public void Dispose()
    {
        var s = Interlocked.Exchange(ref _stream, null);
        s?.Dispose();
    }
}
