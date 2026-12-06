using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace QBox.Windows;

[SupportedOSPlatform("windows")]
public sealed class DesktopHookBlockedException(string message, Exception? inner = null) : IOException(message, inner);

[SupportedOSPlatform("windows")]
public sealed class DesktopHookClient : IDisposable
{
    private const uint WmQboxAttach = 0x8410;
    private readonly NamedPipeServerStream _pipe;
    private readonly StreamWriter _writer;
    private readonly StreamReader _reader;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<(bool OnDesktop, string? Folder)>> _pendingHitTests = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource<bool> _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _readLoop;
    private bool _disposed;

    public nint DefView { get; }
    public event Action? BlankDesktopDoubleClicked;
    public event Action<string>? Faulted;

    private DesktopHookClient(nint defView, NamedPipeServerStream pipe)
    {
        DefView = defView;
        _pipe = pipe;
        _writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        _reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
        _readLoop = Task.Run(ReadLoopAsync);
    }

    public static async Task<DesktopHookClient> AttachAsync(nint defView, CancellationToken cancellation)
    {
        if (defView == 0 || IsWindow(defView) == 0)
            throw new IOException("无法定位 Windows 桌面视图。");

        var sourceDll = Path.Combine(AppContext.BaseDirectory, "qbox_desktop_hook.dll");
        if (!File.Exists(sourceDll))
            throw new IOException("缺少原生桌面钩子组件 qbox_desktop_hook.dll。");

        var tempDll = StageTemporaryDll(sourceDll);
        var pid = (uint)Environment.ProcessId;
        var token = unchecked((uint)Random.Shared.Next(1, int.MaxValue));
        var pipeName = $"QBoxDesktopHook_{pid}_{token}";

        var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var client = new DesktopHookClient(defView, pipe);
        var attached = false;
        nint mod = 0;
        nint hook = 0;

        try
        {
            var connectTask = pipe.WaitForConnectionAsync(cancellation);

            mod = LoadLibraryExW(tempDll, 0, 0x00000001); // DONT_RESOLVE_DLL_REFERENCES
            if (mod == 0)
                throw new DesktopHookBlockedException("无法加载桌面钩子 DLL，请检查安全软件拦截。");

            var proc = GetProcAddress(mod, "QBoxHookBootstrapProc");
            if (proc == 0)
                throw new IOException("qbox_desktop_hook.dll 缺少引导导出函数。");

            var tid = GetWindowThreadProcessId(defView, out _);
            if (tid == 0)
                throw new IOException("无法获取桌面视图所属线程。");

            // 短生命周期 WH_CALLWNDPROC 仅用于触发 explorer.exe 桌面线程自我驻留与管道握手，完成后立即摘除。
            hook = SetWindowsHookExW(4, proc, mod, tid);
            if (hook == 0)
                throw new DesktopHookBlockedException("桌面整理组件被安全软件拦截（如火绒）。请点击「允许并信任」或将 QBox 目录加入信任区后重试。");

            SendMessageTimeoutW(defView, WmQboxAttach, (nint)pid, (nint)token, 0x0002, 2500, out _);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            await connectTask.WaitAsync(timeoutCts.Token);
            var ready = await client._readyTcs.Task.WaitAsync(timeoutCts.Token);
            if (!ready)
                throw new DesktopHookBlockedException("桌面钩子未就绪，可能被安全软件阻断。");

            attached = true;
            return client;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new DesktopHookBlockedException("桌面整理组件连接超时（可能被安全软件拦截），请将 QBox 加入信任区后重试。");
        }
        finally
        {
            if (hook != 0) UnhookWindowsHookEx(hook);
            if (mod != 0) FreeLibrary(mod);
            if (!attached) client.Dispose();
        }
    }

    private static string StageTemporaryDll(string sourceDll)
    {
        var dir = Path.Combine(Path.GetTempPath(), "QBoxHook");
        Directory.CreateDirectory(dir);
        foreach (var stale in Directory.EnumerateFiles(dir, "hook_*.dll"))
        {
            try { File.Delete(stale); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        var target = Path.Combine(dir, $"hook_{Environment.ProcessId}_{Environment.TickCount64}.dll");
        File.Copy(sourceDll, target, overwrite: true);
        return target;
    }

    public Task SyncHiddenAsync(IEnumerable<string> targets)
    {
        var payload = string.Join('\t', targets.Where(s => !string.IsNullOrEmpty(s)).Select(Escape));
        return SendLineAsync(string.IsNullOrEmpty(payload) ? "SYNC_HIDDEN" : "SYNC_HIDDEN\t" + payload);
    }

    public Task RestoreAtAsync(IEnumerable<string> targets, int screenX, int screenY)
    {
        var list = targets.Where(s => !string.IsNullOrEmpty(s)).Select(Escape).ToArray();
        if (list.Length == 0) return Task.CompletedTask;
        return SendLineAsync($"RESTORE_AT\t{screenX}\t{screenY}\t{string.Join('\t', list)}");
    }

    public Task SetBoxHandlesAsync(IEnumerable<nint> handles)
    {
        var list = handles.Where(h => h != 0).Select(h => h.ToString()).ToArray();
        return SendLineAsync(list.Length == 0 ? "SET_BOX_HANDLES" : "SET_BOX_HANDLES\t" + string.Join('\t', list));
    }

    public Task SetAllHiddenAsync(bool hidden) =>
        SendLineAsync(hidden ? "SET_ALL_HIDDEN\t1" : "SET_ALL_HIDDEN\t0");

    public async Task<(bool OnDesktop, string? Folder)> HitTestAsync(int screenX, int screenY, CancellationToken cancellation = default)
    {
        if (_disposed || !_pipe.IsConnected) return (false, null);
        var reqId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<(bool, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingHitTests[reqId] = tcs;
        try
        {
            await SendLineAsync($"HITTEST\t{reqId}\t{screenX}\t{screenY}");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _lifetime.Token);
            timeout.CancelAfter(600);
            return await tcs.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return (false, null);
        }
        finally
        {
            _pendingHitTests.TryRemove(reqId, out _);
        }
    }

    private async Task SendLineAsync(string line)
    {
        if (_disposed || !_pipe.IsConnected) return;
        await _writeLock.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        try
        {
            if (_disposed || !_pipe.IsConnected) return;
            await _writer.WriteLineAsync(line).ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested && _pipe.IsConnected)
            {
                var line = await _reader.ReadLineAsync(_lifetime.Token).ConfigureAwait(false);
                if (line == null) break;
                var parts = line.Split('\t');
                switch (parts[0])
                {
                    case "READY":
                        _readyTcs.TrySetResult(true);
                        break;
                    case "BLANK_DBLCLK":
                        BlankDesktopDoubleClicked?.Invoke();
                        break;
                    case "HITTEST_RES" when parts.Length >= 4:
                        if (_pendingHitTests.TryRemove(parts[1], out var tcs))
                        {
                            var onDesktop = parts[2] == "1";
                            var folder = string.IsNullOrEmpty(parts[3]) ? null : Unescape(parts[3]);
                            tcs.TrySetResult((onDesktop, folder));
                        }
                        break;
                    case "ERROR" when parts.Length >= 2:
                        Faulted?.Invoke(parts[1]);
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally
        {
            _readyTcs.TrySetResult(false);
            foreach (var pending in _pendingHitTests.Values) pending.TrySetResult((false, null));
            _pendingHitTests.Clear();
        }
    }

    public static string Escape(string value) =>
        value.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r");

    public static string Unescape(string value)
    {
        if (!value.Contains('\\')) return value;
        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch == '\\' && i + 1 < value.Length)
            {
                i++;
                sb.Append(value[i] switch
                {
                    't' => '\t',
                    'n' => '\n',
                    'r' => '\r',
                    '\\' => '\\',
                    var other => other
                });
            }
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_pipe.IsConnected)
            {
                _writer.WriteLine("DETACH");
                _writer.Flush();
            }
        }
        catch { }
        _lifetime.Cancel();
        try { _pipe.Dispose(); } catch { }
        _writeLock.Dispose();
        _lifetime.Dispose();
    }

    [DllImport("user32.dll")] private static extern int IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern nint SetWindowsHookExW(int idHook, nint lpfn, nint hMod, uint dwThreadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hhk);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nint wp, nint lp, uint flags, uint timeout, out nint result);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint LoadLibraryExW(string path, nint file, uint flags);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(nint mod);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)] private static extern nint GetProcAddress(nint mod, string name);
}
