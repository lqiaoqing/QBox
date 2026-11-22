using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using QBox.Core.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 可选本地高精度离线 OCR 增强引擎桥接（RapidOCR / PaddleOCR v4 ONNX）。
/// 采用单实例按需常驻管道 + 45 秒空闲自动回收 + 退出强杀策略，避免多进程泄漏与 CPU 占满。
/// </summary>
internal static class RapidOcrBridge
{
    private const string FallbackZipUrl =
        "https://github.com/hiroi-sora/RapidOCR-json/releases/latest";

    private static readonly SemaphoreSlim EngineLock = new(1, 1);
    private static Process? _workerProc;
    private static string? _workerExePath;
    private static bool _workerInitialized;
    private static readonly System.Threading.Timer IdleTimer = new(_ => TryShutdownIdleWorker(), null, Timeout.Infinite, Timeout.Infinite);
    private static long _lastUsedTick;

    static RapidOcrBridge()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ShutdownWorker();
    }

    public static bool IsEnabled { get; set; }

    public static string ModelsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QBox", "ocr-models");

    public static string? FindExecutablePath()
    {
        var dir = ModelsDirectory;
        if (!Directory.Exists(dir)) return null;
        var candidates = new[]
        {
            Path.Combine(dir, "RapidOCR-json.exe"),
            Path.Combine(dir, "rapidocr-json.exe"),
            Path.Combine(dir, "RapidOCR-json_v0.2.0", "RapidOCR-json.exe")
        };
        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }
        try
        {
            return Directory.EnumerateFiles(dir, "RapidOCR-json*.exe", SearchOption.AllDirectories).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    public static bool IsAvailable => FindExecutablePath() != null;

    public static bool IsActive => IsEnabled && IsAvailable;

    public static string ActiveEngineDisplayName =>
        IsActive ? "RapidOCR v4 高精度引擎" : "Windows 离线双通道超分";

    public static void OpenModelsDirectory()
    {
        Directory.CreateDirectory(ModelsDirectory);
        using var proc = Process.Start(new ProcessStartInfo(ModelsDirectory) { UseShellExecute = true });
    }

    public static void OpenDownloadPage()
    {
        using var proc = Process.Start(new ProcessStartInfo(FallbackZipUrl) { UseShellExecute = true });
    }

    /// <summary>
    /// 主动关闭后台常驻 RapidOCR 工作进程，释放内存与 CPU。
    /// </summary>
    public static void ShutdownWorker()
    {
        IdleTimer.Change(Timeout.Infinite, Timeout.Infinite);
        if (!EngineLock.Wait(1500))
        {
            ForceKillWorkerUnsafe();
            return;
        }
        try
        {
            ForceKillWorkerUnsafe();
        }
        finally
        {
            EngineLock.Release();
        }
    }

    private static void TryShutdownIdleWorker()
    {
        if (Environment.TickCount64 - Volatile.Read(ref _lastUsedTick) < 40_000)
            return;
        ShutdownWorker();
    }

    private static void ForceKillWorkerUnsafe()
    {
        var p = _workerProc;
        _workerProc = null;
        _workerExePath = null;
        _workerInitialized = false;
        if (p == null) return;
        try
        {
            if (!p.HasExited)
            {
                try
                {
                    p.StandardInput.WriteLine("{\"exit\":true}");
                    p.StandardInput.Flush();
                    if (!p.WaitForExit(300))
                        p.Kill(entireProcessTree: true);
                }
                catch
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                }
            }
        }
        catch { }
        finally
        {
            p.Dispose();
        }
    }

    private static string BuildArguments(string workDir)
    {
        var modelsDir = Path.Combine(workDir, "models");
        var det = Path.Combine(modelsDir, "ch_PP-OCRv4_det_infer.onnx");
        var cls = Path.Combine(modelsDir, "ch_ppocr_mobile_v2.0_cls_infer.onnx");
        var rec = Path.Combine(modelsDir, "rec_ch_PP-OCRv4_infer.onnx");
        var keys = Path.Combine(modelsDir, "dict_chinese.txt");
        if (File.Exists(det) && File.Exists(rec) && File.Exists(keys))
        {
            var clsArg = File.Exists(cls) ? " --cls=ch_ppocr_mobile_v2.0_cls_infer.onnx" : "";
            return $"--models=models --det=ch_PP-OCRv4_det_infer.onnx{clsArg} --rec=rec_ch_PP-OCRv4_infer.onnx --keys=dict_chinese.txt --ensureAscii=0";
        }
        return "--ensureAscii=0";
    }

    private static async Task<Process?> EnsureWorkerReadyAsync(string exePath, CancellationToken ct)
    {
        if (_workerProc != null && !_workerProc.HasExited &&
            string.Equals(_workerExePath, exePath, StringComparison.OrdinalIgnoreCase) &&
            _workerInitialized)
        {
            return _workerProc;
        }

        ForceKillWorkerUnsafe();
        var workDir = Path.GetDirectoryName(exePath) ?? ModelsDirectory;
        var psi = new ProcessStartInfo(exePath)
        {
            WorkingDirectory = workDir,
            Arguments = BuildArguments(workDir),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardInputEncoding = Encoding.UTF8
        };

        var proc = Process.Start(psi);
        if (proc == null) return null;

        _workerProc = proc;
        _workerExePath = exePath;
        _workerInitialized = false;

        // 严格等待 RapidOCR 输出 "OCR init completed."，避免未初始化即写入导致阻塞或僵尸进程
        using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        initCts.CancelAfter(TimeSpan.FromSeconds(10));
        while (await proc.StandardOutput.ReadLineAsync(initCts.Token).ConfigureAwait(false) is { } line)
        {
            if (line.Contains("OCR init completed", StringComparison.OrdinalIgnoreCase))
            {
                _workerInitialized = true;
                return proc;
            }
        }

        ForceKillWorkerUnsafe();
        return null;
    }

    /// <summary>
    /// 尝试使用 RapidOCR v4 ONNX 离线引擎识别位图；未启用/未安装或调用失败时返回 null，由调用方平滑回退到 WinRT OCR。
    /// </summary>
    public static async Task<CaptureOcrResult?> TryRecognizeAsync(BitmapSource source, CaptureOcrLayoutOptions? layoutOptions = null)
    {
        if (!IsEnabled) return null;
        var exePath = FindExecutablePath();
        if (exePath == null) return null;

        var tempPng = Path.Combine(Path.GetTempPath(), $"qbox-ocr-{Guid.NewGuid():N}.png");
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using (var fs = File.Create(tempPng))
                encoder.Save(fs);

            await EngineLock.WaitAsync().ConfigureAwait(false);
            try
            {
                using var reqCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var proc = await EnsureWorkerReadyAsync(exePath, reqCts.Token).ConfigureAwait(false);
                if (proc == null) return null;

                var payload = JsonSerializer.Serialize(new { image_path = tempPng });
                await proc.StandardInput.WriteLineAsync(payload.AsMemory(), reqCts.Token).ConfigureAwait(false);
                await proc.StandardInput.FlushAsync(reqCts.Token).ConfigureAwait(false);

                var words = new List<CaptureOcrWord>();
                while (await proc.StandardOutput.ReadLineAsync(reqCts.Token).ConfigureAwait(false) is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{')) continue;
                    if (TryParseRapidOcrJson(line, words)) break;
                }

                Volatile.Write(ref _lastUsedTick, Environment.TickCount64);
                IdleTimer.Change(45_000, Timeout.Infinite);

                if (words.Count == 0) return null;
                var clustered = CaptureFormatting.ClusterWordsIntoLines(words);
                var raw = new CaptureOcrResult(string.Join(Environment.NewLine, clustered.Select(l => l.Text)), clustered);
                var formatted = CaptureFormatting.FormatOcrResult(raw, layoutOptions ?? CaptureOcrLayoutOptions.Default);
                return new CaptureOcrResult(formatted, clustered);
            }
            catch
            {
                // 超时或管道异常时立即强杀工作进程，绝不残留高 CPU 僵尸进程
                ForceKillWorkerUnsafe();
                return null;
            }
            finally
            {
                EngineLock.Release();
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            try { if (File.Exists(tempPng)) File.Delete(tempPng); } catch { }
        }
    }

    internal static bool TryParseRapidOcrJson(string jsonLine, List<CaptureOcrWord> outputWords)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            if (!root.TryGetProperty("code", out var codeEl)) return false;
            var code = codeEl.GetInt32();
            if (code == 101) return true; // 无文字
            if (code != 100 || !root.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var item in dataEl.EnumerateArray())
            {
                if (!item.TryGetProperty("text", out var textEl)) continue;
                var text = textEl.GetString()?.Trim();
                if (string.IsNullOrEmpty(text)) continue;

                CaptureRect bounds = default;
                if (item.TryGetProperty("box", out var boxEl) && boxEl.ValueKind == JsonValueKind.Array && boxEl.GetArrayLength() >= 4)
                {
                    int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
                    foreach (var pt in boxEl.EnumerateArray())
                    {
                        if (pt.ValueKind != JsonValueKind.Array || pt.GetArrayLength() < 2) continue;
                        var x = pt[0].GetInt32();
                        var y = pt[1].GetInt32();
                        minX = Math.Min(minX, x);
                        minY = Math.Min(minY, y);
                        maxX = Math.Max(maxX, x);
                        maxY = Math.Max(maxY, y);
                    }
                    if (maxX > minX && maxY > minY)
                        bounds = new CaptureRect(minX, minY, maxX - minX, maxY - minY);
                }
                outputWords.Add(new CaptureOcrWord(text, bounds));
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> ImportZipPackageAsync(string zipPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath)) return false;
        Directory.CreateDirectory(ModelsDirectory);
        await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, ModelsDirectory, overwriteFiles: true), cancellationToken);
        return IsAvailable;
    }

    public static string GetSetupGuideText() =>
        $"模型目录：{ModelsDirectory}\n\n" +
        "安装方式（保持 QBox.exe 轻量，按需启用）：\n" +
        "1. 点击「打开发布页」下载 RapidOCR-json（PaddleOCR v4 ONNX 离线包）或使用已有压缩包；\n" +
        "2. 将解压后的 RapidOCR-json.exe 与 models 文件夹放入上述目录（或点击「导入 ZIP 模型包」）；\n" +
        "3. 在排版面板底部或工作台打开「启用高精度引擎」开关即可即时生效。";
}
