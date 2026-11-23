using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;

namespace QBox.Desktop.Capture;

internal readonly record struct RapidOcrInstallProgress(string Message, int? Percent = null);

internal static class RapidOcrInstaller
{
    internal const string ExecutableName = "RapidOCR-json.exe";
    internal const string DetectionModel = "ch_PP-OCRv4_det_infer.onnx";
    internal const string RecognitionModel = "rec_ch_PP-OCRv4_infer.onnx";
    internal const string OrientationModel = "ch_ppocr_mobile_v2.0_cls_infer.onnx";
    internal const string Dictionary = "dict_chinese.txt";

    private const string ArchiveDirectory = "RapidOCR-json_v0.2.0";
    private const string GiteePackageUrl = "https://gitee.com/lqiaoqing/RapidOCR-json/releases/download/v0.2.0/RapidOCR-json_v0.2.0.7z";
    private const string GitHubPackageUrl = "https://github.com/hiroi-sora/RapidOCR-json/releases/download/v0.2.0/RapidOCR-json_v0.2.0.7z";
    private const string PackageSha256 = "7ad9b283d03436c6cd0296723188699299cb4e5cf9140b410c59543aa5793c40";
    internal const long PackageSize = 73_461_693;
    private static readonly TimeSpan DownloadIdleTimeout = TimeSpan.FromSeconds(45);
    private static readonly HttpClient Http = new();

    internal static string? FindExecutable(string directory, bool requireV4 = true)
    {
        if (!Directory.Exists(directory)) return null;
        bool IsReady(string executable) => File.Exists(executable) &&
            (!requireV4 || HasV4Models(Path.GetDirectoryName(executable)!));

        var direct = Path.Combine(directory, ExecutableName);
        if (IsReady(direct)) return direct;

        try
        {
            return Directory.EnumerateFiles(directory, "RapidOCR-json*.exe", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true
            }).FirstOrDefault(IsReady);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool HasV4Models(string directory)
    {
        var models = Path.Combine(directory, "models");
        return File.Exists(Path.Combine(models, DetectionModel)) &&
            File.Exists(Path.Combine(models, RecognitionModel)) && File.Exists(Path.Combine(models, Dictionary));
    }

    internal static async Task InstallAsync(string modelsDirectory, string? localZip,
        IProgress<RapidOcrInstallProgress> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (FindExecutable(modelsDirectory) != null) return;

        // 暂存目录与模型目录同卷且在目录外，识别端只会看到已完整移入的安装。
        var staging = Path.Combine(Path.GetDirectoryName(modelsDirectory)!, ".rapidocr-install-" + Guid.NewGuid().ToString("N"));
        var extracted = Path.Combine(staging, "files");
        Directory.CreateDirectory(extracted);
        try
        {
            if (localZip == null)
            {
                var archive = Path.Combine(staging, "RapidOCR.7z");
                await DownloadPackageAsync(archive, progress, token).ConfigureAwait(false);

                progress.Report(new("正在解压简体中文 v4 模型…"));
                await ExtractOfficialPackageAsync(archive, extracted, token).ConfigureAwait(false);
            }
            else
            {
                progress.Report(new("正在解压本地 ZIP…"));
                await ZipFile.ExtractToDirectoryAsync(localZip, extracted, token).ConfigureAwait(false);
            }

            var executable = FindExecutable(extracted)
                ?? throw new InvalidDataException("安装包缺少 RapidOCR-json.exe 或简体中文 v4 模型。");
            progress.Report(new("正在安装引擎…"));
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(modelsDirectory);
            if (FindExecutable(modelsDirectory) == null)
            {
                // 每次使用独立的安装目录，保留用户手动放入的模型和其他实例已经安装的文件。
                var installed = Path.Combine(modelsDirectory, "RapidOCR-v4-" + Guid.NewGuid().ToString("N")[..8]);
                Directory.Move(Path.GetDirectoryName(executable)!, installed);
            }
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task DownloadPackageAsync(string destination, IProgress<RapidOcrInstallProgress> progress, CancellationToken token)
    {
        try
        {
            await DownloadVerifiedAsync(GiteePackageUrl, "Gitee", destination, progress, token).ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or HttpIOException or TimeoutException or InvalidDataException)
        {
            // 下载中断或校验失败时从备用源重新下载，两个来源都必须通过同一份官方校验值。
            await DownloadVerifiedAsync(GitHubPackageUrl, "GitHub 备用源", destination, progress, token).ConfigureAwait(false);
        }
    }

    private static async Task DownloadVerifiedAsync(string url, string sourceName, string destination,
        IProgress<RapidOcrInstallProgress> progress, CancellationToken token)
    {
        await DownloadAsync(url, sourceName, destination, progress, token).ConfigureAwait(false);

        progress.Report(new("正在校验安装包…"));
        await using var stream = File.OpenRead(destination);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        if (!hash.Equals(PackageSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装包校验失败，请重新下载。");
    }

    private static async Task DownloadAsync(string url, string sourceName, string destination,
        IProgress<RapidOcrInstallProgress> progress, CancellationToken token)
    {
        progress.Report(new($"正在连接 {sourceName}…", 0));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(DownloadIdleTimeout);
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != PackageSize)
                throw new InvalidDataException("下载的安装包大小与官方发布不符。");

            await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await using var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buffer = new byte[81920];
            var received = 0L;
            var lastPercent = -1;
            while (true)
            {
                timeout.CancelAfter(DownloadIdleTimeout);
                int count;
                try { count = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false); }
                catch (IOException error) when (!token.IsCancellationRequested)
                {
                    // TLS 流中途断开可能只抛 IOException。只转换读取异常，磁盘写入失败仍直接报错。
                    throw new HttpRequestException($"{sourceName} 的下载连接中断。", error);
                }
                if (count == 0) break;
                received += count;
                if (received > PackageSize) throw new InvalidDataException("下载的安装包大小与官方发布不符。");
                await target.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);

                var percent = (int)(received * 100 / PackageSize);
                if (percent == lastPercent) continue;
                progress.Report(new($"{sourceName} 下载 {percent}% · {received / 1_000_000.0:F1} / {PackageSize / 1_000_000.0:F1} MB", percent));
                lastPercent = percent;
            }

            if (received != PackageSize) throw new InvalidDataException("安装包下载不完整，请重试。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("下载长时间未收到数据，请检查网络后重试。");
        }
    }

    private static async Task ExtractOfficialPackageAsync(string archive, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
        if (!File.Exists(tar)) throw new IOException("系统缺少 tar.exe，可改用本地 ZIP 导入。");

        var start = new ProcessStartInfo(tar)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        // 官方包包含多套语言模型，只解压当前 QBox 需要的简中 v4 文件。
        foreach (var argument in new[] { "-xf", archive, "-C", destination, "--", $"{ArchiveDirectory}/{ExecutableName}",
            $"{ArchiveDirectory}/models/{DetectionModel}", $"{ArchiveDirectory}/models/{RecognitionModel}",
            $"{ArchiveDirectory}/models/{OrientationModel}", $"{ArchiveDirectory}/models/{Dictionary}" })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new IOException("无法启动 Windows 解压工具。");
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }

        var details = (await error.ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0) throw new IOException("无法解压官方 OCR 安装包，可重试或导入本地 ZIP。\n" + details);
    }
}
