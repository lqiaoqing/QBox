using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using QBox.Core.Translation;

namespace QBox.Desktop.Translation;

internal sealed class LocalLlmTranslationProvider : ITranslationProvider, IDisposable
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private readonly TranslationModelInstaller _installer;
    private readonly Func<int> _idleMinutes;
    private readonly Func<string> _backendPreference;
    private readonly Action<Exception> _log;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _requests = new(1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Timer _idleTimer;
    private Server? _server;
    private bool _working;
    private bool _preferCpuThisSession;
    private bool _disposed;
    private long _lastFinished;
    private static readonly Lazy<bool> DiscreteGpuAvailable = new(DetectDiscreteGpu);
    private sealed record Server(Process Process, Uri Url, string Key);

    public string EngineId => TranslationEngineIds.OfflineHyMt;
    public string DisplayName => "HY-MT 1.8B";
    public bool IsOnline => false;
    public bool IsConfigured => _installer.HasRuntime && _installer.HasModel;

    internal LocalLlmTranslationProvider(TranslationModelInstaller installer, Func<int> idleMinutes,
        Func<string> backendPreference, Action<Exception> log)
    {
        _installer = installer;
        _idleMinutes = idleMinutes;
        _backendPreference = backendPreference;
        _log = log;
        _idleTimer = new Timer(ReleaseIdle);
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, Action<string>? onDelta, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var text = "";
        string? error = null;
        try
        {
            await RunExclusiveAsync(async token =>
            {
                if (!IsConfigured) throw new IOException("尚未安装离线翻译模型或推理引擎。");
                var server = await EnsureReadyAsync(token).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                var (source, target) = TranslationHttp.LanguageNames(request);
                var prompt = request.SourceLanguage == "zh-Hans" || request.TargetLanguage == "zh-Hans"
                    ? $"将以下{source}文本翻译为{target}，只输出译文，保留换行、代码和专有名词：\n\n{request.SourceText}"
                    : $"Translate the following {source} text into {target}. Return only the translation and preserve line breaks, code, and proper nouns.\n\n{request.SourceText}";
                using var message = BuildMessage(server, HttpMethod.Post, "v1/chat/completions");
                message.Content = JsonContent.Create(new
                {
                    stream = true,
                    temperature = 0.7,
                    top_k = 20,
                    top_p = 0.6,
                    repeat_penalty = 1.05,
                    messages = new[] { new { role = "user", content = prompt } }
                });
                using var response = await Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new InvalidDataException("本机引擎无法处理这一段文字，请缩短原文或检查导入模型。");
                text = await TranslationHttp.ReadChatStreamAsync(response, onDelta, timeout.Token).ConfigureAwait(false);
            }, stopServer: false, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_shutdown.IsCancellationRequested)
        {
            error = "离线翻译等待超时，请缩短原文后重试。";
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException
            or InvalidDataException or InvalidOperationException or HttpRequestException
            or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
        {
            _log(failure);
            error = failure is IOException or InvalidDataException ? failure.Message : "离线引擎暂不可用，请检查安装状态。";
        }
        return new(EngineId, DisplayName, request.SourceLanguage, request.TargetLanguage, text, clock.Elapsed, true, error);
    }

    internal async Task RunExclusiveAsync(Func<CancellationToken, Task> action, bool stopServer, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        await _requests.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                linked.Token.ThrowIfCancellationRequested();
                _working = true;
                _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
                if (stopServer)
                {
                    StopServer();
                    _preferCpuThisSession = false;
                }
            }
            await action(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _working = false;
                _lastFinished = Stopwatch.GetTimestamp();
                if (!_disposed && _server != null)
                    _idleTimer.Change(GetIdleTimeout(), Timeout.InfiniteTimeSpan);
            }
            _requests.Release();
        }
    }

    private async Task<Server> EnsureReadyAsync(CancellationToken token)
    {
        lock (_gate)
        {
            if (_server is { } active && !active.Process.HasExited) return active;
            StopServer();
        }

        Exception? startFailure = null;
        foreach (var flavor in ResolveFlavorOrder())
        {
            var executable = _installer.RuntimePath(flavor);
            if (!File.Exists(executable)) continue;
            try
            {
                var server = Start(executable, flavor == "cpu", token);
                await WaitUntilReadyAsync(server, token).ConfigureAwait(false);
                return server;
            }
            catch (Exception failure) when (failure is IOException or HttpRequestException
                or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
            {
                lock (_gate) StopServer();
                token.ThrowIfCancellationRequested();
                // Vulkan 在本次运行中已失败，闲置回收后的下一次拉起直接走 CPU。
                if (flavor == "vulkan" && File.Exists(_installer.RuntimePath("cpu")))
                    _preferCpuThisSession = true;
                startFailure = failure;
            }
        }
        throw new IOException("离线推理引擎启动失败或未在 15 秒内就绪，请检查运行时与模型。", startFailure);
    }

    private string[] ResolveFlavorOrder()
    {
        var preference = _backendPreference();
        if (preference == "cpu") return ["cpu"];
        if (preference == "vulkan") return _preferCpuThisSession ? ["cpu"] : ["vulkan", "cpu"];
        // 自动模式：仅在检测到独立显卡时优先 Vulkan，核显或无独显机器直接走 CPU 以获得更高速度。
        if (_preferCpuThisSession || !DiscreteGpuAvailable.Value)
            return File.Exists(_installer.RuntimePath("cpu")) ? ["cpu", "vulkan"] : ["vulkan"];
        return ["vulkan", "cpu"];
    }

    private Server Start(string executable, bool cpu, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            var key = Guid.NewGuid().ToString("N");
            var info = new ProcessStartInfo(executable)
            {
                WorkingDirectory = Path.GetDirectoryName(executable)!,
                CreateNoWindow = true,
                UseShellExecute = false
            };
            var threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6).ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var arg in new[]
            {
                "--model", _installer.ModelPath, "--host", "127.0.0.1", "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--ctx-size", "3072", "--parallel", "1", "--threads", threads,
                "--flash-attn", "on", "--cache-type-k", "q8_0", "--cache-type-v", "q8_0", "--no-warmup",
                "--n-gpu-layers", cpu ? "0" : "auto", "--api-key", key, "--log-disable", "--no-webui"
            })
                info.ArgumentList.Add(arg);
            // 端口只监听回环；随机密钥用于拒绝同机对私有运行实例的误用。
            reservation.Stop();
            var process = Process.Start(info) ?? throw new IOException("无法启动 llama-server.exe。");
            // 降低推理进程优先级，避免后台翻译抢占前台应用和 QBox 搜索响应。
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return _server = new(process, new Uri($"http://127.0.0.1:{port}/"), key);
        }
    }

    private static async Task WaitUntilReadyAsync(Server server, CancellationToken token)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(15));
        while (true)
        {
            startup.Token.ThrowIfCancellationRequested();
            if (server.Process.HasExited) throw new IOException("llama-server.exe 启动后立即退出。");
            try
            {
                using var message = BuildMessage(server, HttpMethod.Get, "health");
                using var response = await Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, startup.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK) return;
            }
            catch (HttpRequestException) { /* 等待进程开始监听回环端口。 */ }
            await Task.Delay(200, startup.Token).ConfigureAwait(false);
        }
    }

    private static HttpRequestMessage BuildMessage(Server server, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(server.Url, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", server.Key);
        return request;
    }

    private TimeSpan GetIdleTimeout() =>
        TimeSpan.FromMinutes(Math.Clamp(_idleMinutes(), 1, 60));

    private void ReleaseIdle(object? _)
    {
        lock (_gate)
        {
            if (_disposed || _working || _server == null) return;
            var remaining = GetIdleTimeout() - Stopwatch.GetElapsedTime(_lastFinished);
            if (remaining <= TimeSpan.Zero) StopServer();
            else _idleTimer.Change(remaining, Timeout.InfiniteTimeSpan);
        }
    }

    // 调用方持有 _gate，确保退出、安装与闲置回收使用同一个进程所有权。
    private void StopServer()
    {
        if (_server is not { } server) return;
        _server = null;
        try
        {
            if (!server.Process.HasExited)
            {
                server.Process.Kill(entireProcessTree: true);
                server.Process.WaitForExit(2000);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            _log(error);
        }
        finally { server.Process.Dispose(); }
    }

    private void OnProcessExit(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            _shutdown.Cancel();
            _idleTimer.Dispose();
            StopServer();
        }
    }

    private static bool DetectDiscreteGpu()
    {
        nint factory = 0;
        try
        {
            var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
            if (CreateDXGIFactory1(in iid, out factory) != 0 || factory == 0) return false;
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Fn>(GetVTableSlot(factory, 12));
            for (uint index = 0; enumAdapters1(factory, index, out var adapter) == 0; index++)
            {
                try
                {
                    var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Fn>(GetVTableSlot(adapter, 10));
                    if (getDesc1(adapter, out var desc) == 0
                        && (desc.Flags & 2) == 0 // 非软件渲染适配器
                        && desc.DedicatedVideoMemory >= 1536UL * 1024 * 1024)
                    {
                        return true;
                    }
                }
                finally { Marshal.Release(adapter); }
            }
        }
        catch { }
        finally { if (factory != 0) Marshal.Release(factory); }
        return false;
    }

    private static nint GetVTableSlot(nint comObject, int slot) =>
        Marshal.ReadIntPtr(Marshal.ReadIntPtr(comObject), slot * IntPtr.Size);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Fn(nint factory, uint index, out nint adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Fn(nint adapter, out DxgiAdapterDesc1 desc);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid riid, out nint factory);
}
