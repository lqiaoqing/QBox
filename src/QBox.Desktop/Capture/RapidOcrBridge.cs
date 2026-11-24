using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QBox.Core.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 可选本地高精度离线 OCR 增强引擎桥接（RapidOCR / PaddleOCR v4 ONNX）。
/// 采用经实机验证的单次 CLI --image_path + 8 线程 + 禁用方向分类快速调用，识别完进程立即退出，零常驻 CPU/内存占用。
/// </summary>
internal static class RapidOcrBridge
{
    private static readonly SemaphoreSlim EngineLock = new(1, 1);
    private const int EnglishTrialMinimumWidth = 1200;
    private const int WideTextMinimumWidth = 1536;
    private const int WideTextMinimumAspectRatio = 10;

    public static bool IsEnabled { get; set; }

    public static string ModelsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QBox", "ocr-models");

    public static string? FindExecutablePath() => RapidOcrInstaller.FindExecutable(ModelsDirectory) ??
        RapidOcrInstaller.FindExecutable(ModelsDirectory, requireV4: false);

    public static bool HasAllLanguages => RapidOcrInstaller.FindExecutable(ModelsDirectory, RapidOcrLanguage.AllInstalled) != null;

    internal static bool HasLanguage(RapidOcrLanguage language) => FindExecutableForLanguage(language) != null;

    private static string? FindExecutableForLanguage(RapidOcrLanguage language) =>
        RapidOcrInstaller.FindExecutable(ModelsDirectory, language.IsInstalled);

    public static bool IsAvailable => FindExecutablePath() != null;

    public static bool IsActive => IsEnabled && IsAvailable;

    public static string ActiveEngineDisplayName =>
        IsActive ? "RapidOCR v4 高精度引擎" : "Windows 离线双通道超分";

    public static void OpenModelsDirectory()
    {
        Directory.CreateDirectory(ModelsDirectory);
        using var proc = Process.Start(new ProcessStartInfo(ModelsDirectory) { UseShellExecute = true });
    }

    public static void ShutdownWorker()
    {
        // 单次 CLI 调用在识别结束后即自动退出，无需常驻进程回收。
    }

    private static string BuildCliArguments(string workDir, string imagePath, RapidOcrLanguage? language, int? detectionSideLimit)
    {
        var common = $"--numThread=8 --doAngle=0 --ensureAscii=0 --image_path=\"{imagePath}\"";
        if (detectionSideLimit is int limit) common += $" --maxSideLen={limit}";
        if (language == null) return common;

        var orientationModel = RapidOcrLanguage.Orientation;
        var cls = File.Exists(Path.Combine(workDir, "models", orientationModel)) ? $" --cls={orientationModel}" : "";
        return $"--models=models --det={language.Detection}{cls} --rec={language.Recognition} " +
            $"--keys={language.Dictionary} {common}";
    }

    private static int? GetDetectionSideLimit(BitmapSource source, RapidOcrLanguage language)
    {
        if (language != RapidOcrLanguage.English && language != RapidOcrLanguage.SimplifiedChinese)
            return null;
        if (source.PixelWidth < WideTextMinimumWidth || source.PixelHeight > source.PixelWidth / WideTextMinimumAspectRatio)
            return null;

        // 深底宽图放大检测后可能只返回几段残缺文本，反而跳过原有的 Windows OCR 回退。
        var pixels = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        var lightCorners = 0;
        foreach (var x in new[] { 0, source.PixelWidth - 1 })
        foreach (var y in new[] { 0, source.PixelHeight - 1 })
        {
            pixels.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
            if (pixel[3] >= 240 && (pixel[0] + 2 * pixel[1] + pixel[2]) >= 4 * 160)
                lightCorners++;
        }

        // 宽而矮的浅底小字在默认 1024 检测下容易断框，英文和简中分别使用样本验证过的尺寸。
        return lightCorners >= 3 ? (language == RapidOcrLanguage.English ? 1536 : 2048) : null;
    }

    /// <summary>
    /// 使用 RapidOCR 离线识别位图，未启用、未安装或没有结果时交给调用方回退。
    /// </summary>
    public static async Task<CaptureOcrResult?> TryRecognizeAsync(BitmapSource source, CaptureOcrLayoutOptions? layoutOptions,
        RapidOcrLanguage? language, CancellationToken token)
    {
        if (!IsEnabled) return null;
        token.ThrowIfCancellationRequested();
        var selected = language ?? RapidOcrLanguage.SimplifiedChinese;
        var exePath = language == null || language == RapidOcrLanguage.SimplifiedChinese
            ? FindExecutablePath() : FindExecutableForLanguage(language);
        if (exePath == null) return null;

        var tempPng = Path.Combine(Path.GetTempPath(), $"qbox-ocr-{Guid.NewGuid():N}.png");
        string? croppedPng = null;
        try
        {
            var workDir = Path.GetDirectoryName(exePath) ?? ModelsDirectory;
            var model = selected.IsInstalled(workDir) ? selected : null;
            var trialDirectory = Path.Combine(AppContext.BaseDirectory, "ocr-fast");
            var adaptivePath = Path.Combine(trialDirectory, "QBox.RapidOCR.Adaptive.exe");
            var hasAdaptiveEngine = File.Exists(adaptivePath);
            var region = model != null && hasAdaptiveEngine ? RapidOcrTextRegion.TryCreate(source, model) : null;
            var sourceWidth = source.PixelWidth;
            var detectionSideLimit = model != null ? GetDetectionSideLimit(source, model) : null;
            SavePng(source, tempPng);
            if (region != null && !ReferenceEquals(source, region.Image))
            {
                croppedPng = Path.ChangeExtension(tempPng, ".crop.png");
                SavePng(region.Image, croppedPng);
            }
            await EngineLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var sw = Stopwatch.StartNew();
                List<CaptureOcrWord>? words = null;
                var usedAdaptive = false;
                var usedEnglishTrial = false;
                if (region != null && model != null)
                {
                    words = await RunTrialAsync(adaptivePath, workDir, croppedPng ?? tempPng, model,
                        -region.DetectionLimit, token).ConfigureAwait(false);
                    usedAdaptive = words is { Count: > 0 };
                    // 引擎返回的是裁后坐标，恢复到原图才能正确画高亮框。
                    if (usedAdaptive && words != null && region.Top != 0)
                    {
                        for (var i = 0; i < words.Count; i++)
                        {
                            var word = words[i];
                            if (!word.Bounds.IsEmpty)
                                words[i] = word with { Bounds = word.Bounds with { Y = word.Bounds.Y + region.Top } };
                        }
                    }
                }
                else if (model == RapidOcrLanguage.English && sourceWidth >= EnglishTrialMinimumWidth)
                {
                    var trialPath = hasAdaptiveEngine ? adaptivePath : Path.Combine(trialDirectory, "QBox.RapidOCR.exe");
                    if (File.Exists(trialPath))
                        words = await RunTrialAsync(trialPath, workDir, tempPng, model, detectionSideLimit, token).ConfigureAwait(false);
                    usedEnglishTrial = words is { Count: > 0 };
                }

                if (words is not { Count: > 0 })
                    words = await RunEngineAsync(exePath, workDir, tempPng, model, detectionSideLimit, token).ConfigureAwait(false);

                sw.Stop();
                token.ThrowIfCancellationRequested();
                if (words is not { Count: > 0 }) return null;
                var clustered = CaptureFormatting.ClusterWordsIntoLines(words, repairWinRtText: false);
                var raw = new CaptureOcrResult(string.Join(Environment.NewLine, clustered.Select(l => l.Text)), clustered);
                var formatted = CaptureFormatting.FormatOcrResult(raw, layoutOptions ?? CaptureOcrLayoutOptions.Default);
                var engineName = usedAdaptive ? $"RapidOCR · {selected.Label} 自适应试用" :
                    usedEnglishTrial ? "RapidOCR · English 加速试用" :
                    model == RapidOcrLanguage.SimplifiedChinese ? "RapidOCR v4" :
                    model == null ? "RapidOCR" : $"RapidOCR · {model.Label}";
                return new CaptureOcrResult(formatted, clustered, engineName, sw.ElapsedMilliseconds);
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
            DeleteTemporaryImage(tempPng);
            if (croppedPng != null) DeleteTemporaryImage(croppedPng);
        }
    }

    private static void SavePng(BitmapSource source, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void DeleteTemporaryImage(string path)
    {
        try { File.Delete(path); } catch { }
    }

    private static async Task<List<CaptureOcrWord>?> RunTrialAsync(string executable, string workDir,
        string imagePath, RapidOcrLanguage model, int? detectionSideLimit, CancellationToken token)
    {
        try { return await RunEngineAsync(executable, workDir, imagePath, model, detectionSideLimit, token).ConfigureAwait(false); }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }

    private static async Task<List<CaptureOcrWord>?> RunEngineAsync(string exePath, string workDir,
        string tempPng, RapidOcrLanguage? model, int? detectionSideLimit, CancellationToken token)
    {
        var sw = Stopwatch.StartNew();
        var psi = new ProcessStartInfo(exePath)
        {
            WorkingDirectory = workDir,
            Arguments = BuildCliArguments(workDir, tempPng, model, detectionSideLimit),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };

        using var proc = Process.Start(psi);
        if (proc == null) return null;

        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        reqCts.CancelAfter(TimeSpan.FromSeconds(10));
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
        catch (OperationCanceledException) when (words.Count > 0 && !token.IsCancellationRequested)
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

        return words;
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
}
