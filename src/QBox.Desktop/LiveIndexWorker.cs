using System.ComponentModel;
using QBox.Windows.Indexing;
using QBox.Windows.Ntfs;

namespace QBox.Desktop;

// 管理员进程只读取卷并写入索引；GUI 租约消失后自行退出，不在系统安装常驻服务。
internal static class LiveIndexWorker
{
    public static int Run(DesktopOptions options)
    {
        var directory = options.WorkerJob!;
        var statusPath = Path.Combine(directory, "status.json");
        var sessions = new Dictionary<string, Session>(StringComparer.OrdinalIgnoreCase);
        var retry = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        var drives = new Dictionary<string, UpdateDrive>(StringComparer.OrdinalIgnoreCase);
        using var cancellation = new CancellationTokenSource();
        using var pressure = new IndexPressure();
        using var wake = new ManualResetEventSlim(false);
        using var idleWatcher = CreateIdleWatcher(directory, wake);
        void WaitNextPoll()
        {
            var delay = IdleWorkingSetReclaim.IsIdle(directory) ? 10_000 : pressure.Delay;
            WaitHandle.WaitAny([cancellation.Token.WaitHandle, wake.WaitHandle], delay);
            wake.Reset();
            cancellation.Token.ThrowIfCancellationRequested();
        }
        var exitReason = "cancel";
        var failedProbes = 0;
        void CheckOwner(object? _)
        {
            try
            {
                if (File.Exists(Path.Combine(directory, "cancel"))) exitReason = "cancel";
                else if (IndexJobLease.IsHeld(directory)) { failedProbes = 0; return; }
                else exitReason = "owner-gone";
                cancellation.Cancel();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (Interlocked.Increment(ref failedProbes) < 10) return;
                exitReason = "lease-io";
                try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
            }
            catch (ObjectDisposedException) { }
        }
        CheckOwner(null);
        using var timer = new Timer(CheckOwner, null, 1000, 1000);
        string? previousStatus = null;
        long? rebuildReclaimDue = null;
        void ScheduleRebuildReclaim()
        {
            // 同一轮多个卷完成后共用一次回收，最早在索引写入和视图切换结束后执行。
            if (IdleWorkingSetReclaim.IsIdle(directory))
                rebuildReclaimDue ??= Environment.TickCount64 + (long)IdleWorkingSetReclaim.Delay.TotalMilliseconds;
        }
        void Save(string state, string? error = null)
        {
            var status = new UpdateStatus(state, drives.Values.ToArray(), error);
            var text = System.Text.Json.JsonSerializer.Serialize(status);
            if (text == previousStatus) return;
            DesktopStore.WriteJson(statusPath, status); previousStatus = text;
        }
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            Save("Running");
            Directory.CreateDirectory(options.IndexDirectory!);
            while (true)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                pressure.Sample();
                var probe = FixedNtfsDriveProbe.Probe();
                if (probe.EnumerationError != null)
                {
                    // 磁盘枚举本身出现瞬态故障时保留现有会话并等待下一轮重试，避免直接终止工作进程。
                    Save("Watching", "磁盘枚举稍后重试：" + probe.EnumerationError);
                    WaitNextPoll();
                    continue;
                }
                foreach (var (root, message) in probe.FailedRoots)
                {
                    if (sessions.Remove(root, out var failed)) failed.Dispose();
                    drives[root] = new(root, "稍后重试，保留旧索引", 0, 0, message);
                    if (!retry.TryGetValue(root, out var next) || next <= DateTimeOffset.UtcNow)
                        retry[root] = DateTimeOffset.UtcNow.AddSeconds(30);
                }
                foreach (var gone in drives.Keys.Where(key => !probe.ReadyRoots.Contains(key) && !probe.FailedRoots.ContainsKey(key)).ToArray())
                {
                    if (sessions.Remove(gone, out var removed)) removed.Dispose();
                    retry.Remove(gone);
                    drives[gone] = new(gone, "磁盘离线", 0, 0, "磁盘离线，保留旧索引");
                }
                foreach (var root in probe.ReadyRoots)
                {
                    if (retry.TryGetValue(root, out var next) && next > DateTimeOffset.UtcNow) continue;
                    try
                    {
                        if (!sessions.TryGetValue(root, out var session))
                        {
                            drives[root] = new(root, "准备实时索引", 0, 0); Save("Running");
                            session = new Session(Path.Combine(options.IndexDirectory!, root[0] + ".qbi"), root,
                                value => { drives[root] = new(root, value.Stage, value.Processed, value.Files); Save("Running"); },
                                cancellation.Token, out var rebuilt);
                            sessions.Add(root, session);
                            if (rebuilt) ScheduleRebuildReclaim();
                        }
                        if (session.Poll(cancellation.Token, pressure, options.StateDirectory)) ScheduleRebuildReclaim();
                        drives[root] = new(root, "实时更新中", 0, session.View.Base.FileCount, session.Warning);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or NotSupportedException or System.Text.Json.JsonException)
                    {
                        if (sessions.Remove(root, out var failed)) failed.Dispose();
                        drives[root] = new(root, "稍后重试，保留旧索引", 0, 0, error.Message);
                        retry[root] = DateTimeOffset.UtcNow.AddSeconds(30);
                    }
                }
                Save("Watching");
                var idle = IdleWorkingSetReclaim.IsIdle(directory);
                if (!idle) rebuildReclaimDue = null;
                if (IdleWorkingSetReclaim.TryConsumeReclaim(directory) ||
                    rebuildReclaimDue is long due && Environment.TickCount64 >= due)
                {
                    rebuildReclaimDue = null;
                    foreach (var session in sessions.Values) session.ReleaseIdleCaches();
                    IdleWorkingSetReclaim.TrimCurrentProcess();
                }
                WaitNextPoll();
            }
        }
        catch (OperationCanceledException)
        {
            IndexMetrics.Write(options.StateDirectory, "worker", $"exit reason={exitReason}", Environment.TickCount64, "");
            Save("Cancelled");
            return 0;
        }
        catch (Exception error)
        {
            IndexMetrics.Write(options.StateDirectory, "worker", $"exit reason={error.GetType().Name}", Environment.TickCount64, "");
            Save("Failed", error.Message);
            return 2;
        }
        finally
        {
            foreach (var session in sessions.Values) session.Dispose();
        }
    }

    private static FileSystemWatcher? CreateIdleWatcher(string directory, ManualResetEventSlim wake)
    {
        try
        {
            // 仅监听 idle 标记删除，窗口唤出时立即结束 10 秒休眠并切回 750 ms 轮询。
            var watcher = new FileSystemWatcher(directory, IdleWorkingSetReclaim.IdleFileName)
            {
                NotifyFilter = NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            watcher.Deleted += (_, _) => { try { wake.Set(); } catch (ObjectDisposedException) { } };
            return watcher;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private sealed class Session : IDisposable
    {
        private readonly string _path, _log;
        private readonly IDisposable _writer;
        private readonly NativeNtfsVolume _volume;
        private readonly Action<IndexProgress> _progress;
        private DateTimeOffset _savedAt = DateTimeOffset.UtcNow;
        public LiveVolumeIndex View { get; private set; }

        public Session(string path, string root, Action<IndexProgress> progress, CancellationToken token, out bool rebuilt)
        {
            _path = path; _log = IndexChangeLog.PathFor(path); _progress = progress;
            _writer = VolumeIndexStore.AcquireWriter(path);
            try
            {
                _volume = new NativeNtfsVolume(root);
                try
                {
                    var builder = new NtfsIndexBuilder(_volume);
                    VolumeIndex index;
                    rebuilt = false;
                    if (File.Exists(path))
                    {
                        try { index = VolumeIndexStore.Load(path, token); }
                        catch (InvalidDataException) { index = builder.Build(new ProgressSink(progress), token); rebuilt = true; }
                    }
                    else { index = builder.Build(new ProgressSink(progress), token); rebuilt = true; }
                    if (rebuilt)
                    {
                        VolumeIndexStore.Save(path, index, token);
                        index = VolumeIndexStore.Load(path, token);
                    }
                    View = new(index);
                    long cursor = 0;
                    try
                    {
                        if (!File.Exists(_log)) IndexChangeLog.Reset(_log, index);
                        View = View.Apply(IndexChangeLog.Read(_log, index, ref cursor, true, token));
                    }
                    catch (IndexBaseChangedException) { IndexChangeLog.Reset(_log, index); }
                    catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException)
                    {
                        // 损坏日志不直接丢弃，先从完整快照的 USN 追齐后再替换，避免漏掉删除事件。
                        try { index = builder.Synchronize(index, new ProgressSink(progress), token); }
                        catch (JournalGapException) { index = builder.Build(new ProgressSink(progress), token); }
                        VolumeIndexStore.Save(path, index, token);
                        index = VolumeIndexStore.Load(path, token);
                        IndexChangeLog.Reset(_log, index); View = new(index);
                        rebuilt = true;
                    }
                }
                catch { _volume.Dispose(); throw; }
            }
            catch { _writer.Dispose(); throw; }
        }

        public void ReleaseIdleCaches() => View?.ReleaseIdleCaches();

        private long _lastBurst, _lastReport;
        public string? Warning { get; private set; }
        private int _pendingCount;

        public bool Poll(CancellationToken token, IndexPressure pressure, string directory)
        {
            var root = _volume.Geometry.Root;
            if (NativeFileIdentity.Read(root).VolumeSerial != _volume.Geometry.Serial)
                throw new IOException("磁盘挂载身份已变化，重新连接后再追赶日志");
            Warning = null;
            var start = Environment.TickCount64;
            IndexChangeSet batch;
            try { batch = new NtfsChangeReader(_volume).Read(View, token); }
            catch (JournalGapException)
            {
                if (pressure.Busy)
                {
                    Warning = "变更日志断档，等待系统空闲后重建索引";
                    return false;
                }
                Compact(token, true, directory, pressure);
                return true;
            }
            if (batch.Checkpoint != View.Checkpoint)
            {
                var next = View.Apply([batch]);
                if (batch.Changes.Length != 0 || DateTimeOffset.UtcNow - _savedAt > TimeSpan.FromMinutes(1))
                {
                    IndexChangeLog.Append(_log, batch);
                    _savedAt = DateTimeOffset.UtcNow;
                }
                View = next;
                _pendingCount += batch.Changes.Length;
                if (batch.Changes.Length >= 128) _lastBurst = start;
            }
            if (_pendingCount > 0 && (start - _lastReport >= 60000 || batch.Changes.Length >= 1000))
            {
                IndexMetrics.Write(directory, "worker", $"delta {root[0]} count={_pendingCount} overlay={View.ChangedRecords} disk={pressure.Disk}%", start, "");
                _pendingCount = 0;
                _lastReport = start;
            }
            // 延迟合并期间照常落增量日志；即使没有新事件，压力退去后也能继续合并。
            if (!IndexPressure.CanMerge(View.ChangedRecords, new FileInfo(_log).Length,
                    pressure.Busy, start - _lastBurst)) return false;
            Compact(token, false, directory, pressure);
            return true;
        }

        private void Compact(CancellationToken token, bool rebuild, string directory, IndexPressure pressure)
        {
            var start = Environment.TickCount64;
            var before = IndexMetrics.Snapshot();
            var count = View.ChangedRecords;
            var builder = new NtfsIndexBuilder(_volume);
            VolumeIndex index;
            var stage = rebuild ? "rebuild" : "merge";
            if (rebuild) index = builder.Build(new ProgressSink(_progress), token);
            else
            {
                try { index = VolumeIndex.Merge(View, token); }
                catch (InvalidDataException)
                {
                    stage = "repair";
                    try { index = builder.Synchronize(View.Base, new ProgressSink(_progress), token); }
                    catch (JournalGapException) { stage = "rebuild"; index = builder.Build(new ProgressSink(_progress), token); }
                }
            }
            // 写盘前再次检查，合并期间若日志已被截断则保留旧视图，由下一轮重建。
            if (JournalContinuity.Check(index.Checkpoint, _volume.ReadJournalBounds()) == JournalResume.RebuildRequired) return;
            // 先原子替换完整基础索引，再切换日志身份；读端在间隙继续使用上个完整视图。
            VolumeIndexStore.Save(_path, index, token);
            // 初建、恢复和合并后都转回共享视图，避免工作进程永久保留构建用的大数组。
            index = VolumeIndexStore.Load(_path, token);
            IndexChangeLog.Reset(_log, index);
            View = new(index); _savedAt = DateTimeOffset.UtcNow;
            IndexMetrics.Write(directory, "worker", $"{stage} {_volume.Geometry.Root[0]} changes={count} files={index.FileCount} disk={pressure.Disk}%", start, before);
        }
        public void Dispose() { _volume.Dispose(); _writer.Dispose(); }
    }

    private sealed class ProgressSink(Action<IndexProgress> action) : IProgress<IndexProgress>
    {
        public void Report(IndexProgress value) => action(value);
    }
}

