using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using QBox.Core.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 可选本地高精度离线 OCR 增强引擎桥接（RapidOCR / PaddleOCR v4 ONNX）。
/// 默认保持 QBox.exe 轻量单文件，按需从 %LOCALAPPDATA%\QBox\ocr-models\ 加载高精度模型。
/// </summary>
internal static class RapidOcrBridge
{
    private const string DefaultReleaseUrl =
        "https://github.com/hiroi-sora/RapidOCR-json/releases/download/v0.2.0/RapidOCR-json_v0.2.0.7z";
    private const string FallbackZipUrl =
        "https://github.com/hiroi-sora/RapidOCR-json/releases/latest";

    private static readonly SemaphoreSlim EngineLock = new(1, 1);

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

    public static string ActiveEngineDisplayName =>
        IsAvailable ? "RapidOCR v4 高精度离线引擎" : "Windows 离线双通道超分";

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
    /// 尝试使用 RapidOCR v4 ONNX 离线引擎识别位图；未安装或调用失败时返回 null，由调用方平滑回退到 WinRT OCR。
    /// </summary>
    public static async Task<CaptureOcrResult?> TryRecognizeAsync(BitmapSource source, CaptureOcrLayoutOptions? layoutOptions = null)
    {
        var exePath = FindExecutablePath();
        if (exePath == null) return null;

        var tempPng = Path.Combine(Path.GetTempPath(), $"qbox-ocr-{Guid.NewGuid():N}.png");
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using (var fs = File.Create(tempPng))
                encoder.Save(fs);

            await EngineLock.WaitAsync();
            try
            {
                var workDir = Path.GetDirectoryName(exePath) ?? ModelsDirectory;
                var psi = new ProcessStartInfo(exePath)
                {
                    WorkingDirectory = workDir,
                    Arguments = "--ensureAscii=0",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardInputEncoding = Encoding.UTF8
                };

                using var proc = Process.Start(psi);
                if (proc == null) return null;

                var payload = JsonSerializer.Serialize(new { image_path = tempPng });
                await proc.StandardInput.WriteLineAsync(payload);
                await proc.StandardInput.WriteLineAsync("{\"exit\":true}");
                proc.StandardInput.Close();

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                var words = new List<CaptureOcrWord>();
                while (await proc.StandardOutput.ReadLineAsync(cts.Token) is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{')) continue;
                    if (TryParseRapidOcrJson(line, words)) break;
                }

                if (!proc.HasExited)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                }

                if (words.Count == 0) return null;
                var clustered = CaptureFormatting.ClusterWordsIntoLines(words);
                var raw = new CaptureOcrResult(string.Join(Environment.NewLine, clustered.Select(l => l.Text)), clustered);
                var formatted = CaptureFormatting.FormatOcrResult(raw, layoutOptions ?? CaptureOcrLayoutOptions.Default);
                return new CaptureOcrResult(formatted, clustered);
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

    /// <summary>
    /// 从本地压缩包导入 RapidOCR-json 模型包至 %LOCALAPPDATA%\QBox\ocr-models\。
    /// </summary>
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
        "3. 放入后无需重启 QBox，下一次 OCR 识字将自动切换为 RapidOCR v4 高精度离线引擎。";
}
