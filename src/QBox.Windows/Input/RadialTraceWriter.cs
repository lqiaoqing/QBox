using System.Collections.Concurrent;

namespace QBox.Windows.Input;

/// <summary>
/// 仅调试环境启用的异步追踪写入器：钩子与输入线程只入队，后台线程批量落盘，
/// 避免在低级钩子回调中做同步磁盘 I/O。
/// </summary>
internal sealed class RadialTraceWriter : IDisposable
{
    private readonly ConcurrentQueue<string> _queue = new();
    private readonly StreamWriter _writer;
    private readonly Thread _thread;
    private volatile bool _stopping;

    public RadialTraceWriter(string path)
    {
        _writer = new StreamWriter(path, append: true) { AutoFlush = false };
        _thread = new Thread(Loop)
        {
            Name = "QBox Radial Trace",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal
        };
        _thread.Start();
    }

    /// <summary>仅入队，不阻塞调用方（可在钩子回调内安全调用）。</summary>
    public void Write(string line) => _queue.Enqueue(line);

    private void Loop()
    {
        while (!_stopping || !_queue.IsEmpty)
        {
            var wrote = false;
            while (_queue.TryDequeue(out var line))
            {
                try { _writer.WriteLine(line); }
                catch { /* 调试日志失败不影响输入处理 */ }
                wrote = true;
            }
            if (wrote)
            {
                try { _writer.Flush(); }
                catch { /* 调试日志失败不影响输入处理 */ }
            }
            if (_queue.IsEmpty) Thread.Sleep(20);
        }
        try { _writer.Flush(); } catch { /* 退出路径忽略日志失败 */ }
    }

    public void Dispose()
    {
        _stopping = true;
        _thread.Join(500);
        try { _writer.Dispose(); } catch { /* 退出路径忽略日志失败 */ }
    }
}
