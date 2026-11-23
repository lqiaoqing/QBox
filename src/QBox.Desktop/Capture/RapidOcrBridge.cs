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
/// 采用经实机验证的单次 CLI --image_path + 8 线程 + 禁用方向分类快速调用，识别完进程立即退出，零常驻 CPU/内存占用。
/// </summary>
internal static class RapidOcrBridge
{
    private const string FallbackZipUrl =
        "https://github.com/hiroi-sora/RapidOCR-json/releases/latest";

    private static readonly SemaphoreSlim EngineLock = new(1, 1);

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

    public static void ShutdownWorker()
    {
        // 单次 CLI 调用在识别结束后即自动退出，无需常驻进程回收。
    }

    private static string BuildCliArguments(string workDir, string imagePath)
    {
        var modelsDir = Path.Combine(workDir, "models");
        var det = Path.Combine(modelsDir, "ch_PP-OCRv4_det_infer.onnx");
        var cls = Path.Combine(modelsDir, "ch_ppocr_mobile_v2.0_cls_infer.onnx");
        var rec = Path.Combine(modelsDir, "rec_ch_PP-OCRv4_infer.onnx");
        var keys = Path.Combine(modelsDir, "dict_chinese.txt");
        var modelArgs = (File.Exists(det) && File.Exists(rec) && File.Exists(keys))
            ? $"--models=models --det=ch_PP-OCRv4_det_infer.onnx{(File.Exists(cls) ? " --cls=ch_ppocr_mobile_v2.0_cls_infer.onnx" : "")} --rec=rec_ch_PP-OCRv4_infer.onnx --keys=dict_chinese.txt"
            : "";
        return $"{modelArgs} --numThread=8 --doAngle=0 --ensureAscii=0 --image_path=\"{imagePath}\"".TrimStart();
    }

    /// <summary>
    /// 使用 RapidOCR v4 ONNX 离线引擎快速识别位图（~1.5s），未启用/未安装或返回错误码时立即回退到 WinRT OCR。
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
                var sw = Stopwatch.StartNew();
                var workDir = Path.GetDirectoryName(exePath) ?? ModelsDirectory;
                var psi = new ProcessStartInfo(exePath)
                {
                    WorkingDirectory = workDir,
                    Arguments = BuildCliArguments(workDir, tempPng),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8
                };

                using var proc = Process.Start(psi);
                if (proc == null) return null;

                using var reqCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var words = new List<CaptureOcrWord>();
                // 同时排空两条管道，避免 CLI 在等待写入日志时阻塞退出。
                var stderr = proc.StandardError.BaseStream.CopyToAsync(Stream.Null, reqCts.Token);
                try
                {
                    var parsedResult = false;
                    while (await proc.StandardOutput.ReadLineAsync(reqCts.Token).ConfigureAwait(false) is { } line)
                    {
                        if (parsedResult || string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{')) continue;
                        var parsed = TryParseRapidOcrJson(line, words);
                        if (!parsed.HasValue) continue;
                        if (!parsed.Value) words.Clear();
                        parsedResult = true;
                        // 结果已到齐，只留短窗口给 CLI 排空尾部日志并退出。
                        if (sw.Elapsed < TimeSpan.FromSeconds(9.5))
                            reqCts.CancelAfter(TimeSpan.FromMilliseconds(500));
                    }

                    await proc.WaitForExitAsync(reqCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (words.Count > 0)
                {
                    // 已收到有效识别结果时，清理超时进程后仍可使用该结果。
                }
                finally
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) { }
                    finally
                    {
                        reqCts.Cancel();
                        try { await stderr.ConfigureAwait(false); }
                        catch (OperationCanceledException) { }
                    }
                }

                sw.Stop();
                if (words.Count == 0) return null;

                var clustered = CaptureFormatting.ClusterWordsIntoLines(words, repairWinRtText: false);
                var raw = new CaptureOcrResult(string.Join(Environment.NewLine, clustered.Select(l => l.Text)), clustered);
                var formatted = CaptureFormatting.FormatOcrResult(raw, layoutOptions ?? CaptureOcrLayoutOptions.Default);
                return new CaptureOcrResult(formatted, clustered, "RapidOCR v4", sw.ElapsedMilliseconds);
            }
            catch
            {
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

    /// <summary>
    /// 返回 true 表示成功识别出结果或明确无文字(101)；false 表示引擎报错(非 100/101)，立即中断不再死等；null 表示非 JSON 日志行。
    /// </summary>
    internal static bool? TryParseRapidOcrJson(string jsonLine, List<CaptureOcrWord> outputWords)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            if (!root.TryGetProperty("code", out var codeEl)) return null;
            var code = codeEl.GetInt32();
            if (code == 101) return true;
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
            return null;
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
