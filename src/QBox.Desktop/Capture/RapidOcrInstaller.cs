using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;

namespace QBox.Desktop.Capture;

internal readonly record struct RapidOcrInstallProgress(string Message, int? Percent = null);

internal static class RapidOcrInstaller
{
    internal const string ExecutableName = "RapidOCR-json.exe";

    private const string ArchiveDirectory = "RapidOCR-json_v0.2.0";
    private const string GiteePackageUrl = "https://gitee.com/lqiaoqing/RapidOCR-json/releases/download/v0.2.0/RapidOCR-json_v0.2.0.7z";
    private const string GitHubPackageUrl = "https://github.com/hiroi-sora/RapidOCR-json/releases/download/v0.2.0/RapidOCR-json_v0.2.0.7z";
    private const string PackageSha256 = "7ad9b283d03436c6cd0296723188699299cb4e5cf9140b410c59543aa5793c40";
    internal const long PackageSize = 73_461_693;
    private static readonly TimeSpan DownloadIdleTimeout = TimeSpan.FromSeconds(45);
    private static readonly HttpClient Http = new();

    internal static string GetCachedPackagePath(string modelsDirectory) =>
        Path.Combine(Path.GetDirectoryName(modelsDirectory)!, "ocr-cache", ArchiveDirectory + ".7z");

    internal static string? FindExecutable(string directory, bool requireV4 = true) => FindExecutable(directory,
        requireV4 ? RapidOcrLanguage.SimplifiedChinese.IsInstalled : _ => true);

    internal static string? FindExecutable(string directory, Func<string, bool> hasModels)
    {
        if (!Directory.Exists(directory)) return null;
        bool IsReady(string executable) => File.Exists(executable) &&
            hasModels(Path.GetDirectoryName(executable)!);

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

    internal static async Task InstallAsync(string modelsDirectory, string? localZip,
        IProgress<RapidOcrInstallProgress> progress, CancellationToken token, bool requireAllLanguages = false)
    {
        token.ThrowIfCancellationRequested();
        var requireCompletePack = localZip == null || requireAllLanguages;
        Func<string, bool> hasModels = requireCompletePack ? RapidOcrLanguage.AllInstalled : RapidOcrLanguage.SimplifiedChinese.IsInstalled;
        if (FindExecutable(modelsDirectory, hasModels) != null) return;

        var parentDirectory = Path.GetDirectoryName(modelsDirectory)!;
        Directory.CreateDirectory(parentDirectory);
        using var installationLock = AcquireInstallationLock(parentDirectory);
        if (FindExecutable(modelsDirectory, hasModels) != null) return;

        // 暂存目录与模型目录同卷且在目录外，识别端只会看到已完整移入的安装。
        var staging = Path.Combine(parentDirectory, ".rapidocr-install-" + Guid.NewGuid().ToString("N"));
        var extracted = Path.Combine(staging, "files");
        try
        {
            Directory.CreateDirectory(extracted);
            if (localZip == null)
            {
                var cache = GetCachedPackagePath(modelsDirectory);
                if (!await TryExtractCachedPackageAsync(cache, extracted, progress, token).ConfigureAwait(false))
                {
                    var archive = Path.Combine(staging, "RapidOCR.7z");
                    await DownloadPackageAsync(archive, progress, token).ConfigureAwait(false);
                    progress.Report(new("正在解压六种语言的识别模型…"));
                    await ExtractOfficialPackageAsync(archive, extracted, token).ConfigureAwait(false);
                    SavePackageCache(archive, cache);
                }
            }
            else
            {
                progress.Report(new("正在解压本地 ZIP…"));
                await ZipFile.ExtractToDirectoryAsync(localZip, extracted, token).ConfigureAwait(false);
            }

            var executable = FindExecutable(extracted, hasModels)
                ?? throw new InvalidDataException(requireCompletePack
                    ? "安装包缺少 RapidOCR-json.exe 或部分语言模型，请使用完整安装包。"
                    : "安装包缺少 RapidOCR-json.exe 或简体中文 v4 模型。");
            progress.Report(new("正在安装引擎…"));
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(modelsDirectory);
            if (FindExecutable(modelsDirectory, hasModels) == null)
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

    private static FileStream AcquireInstallationLock(string parentDirectory)
    {
        try
        {
            // 不同 QBox 实例共用模型和缓存，持有独占句柄直到安装及清理结束。
            return new FileStream(Path.Combine(parentDirectory, ".rapidocr-install.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33)
        {
            throw new IOException("另一个 QBox 实例正在安装 OCR，请等待安装完成后重试。", error);
        }
    }

    private static async Task<bool> TryExtractCachedPackageAsync(string cache, string destination,
        IProgress<RapidOcrInstallProgress> progress, CancellationToken token)
    {
        FileStream archive;
        try { archive = File.OpenRead(cache); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }

        // 校验与解压期间保持缓存只读，避免其他安装任务替换刚校验的文件。
        await using (archive)
        {
            progress.Report(new("正在校验本地安装包…"));
            if (archive.Length != PackageSize || !await HasExpectedHashAsync(archive, token).ConfigureAwait(false))
                return false;

            progress.Report(new("正在从本地缓存解压六种语言…"));
            await ExtractOfficialPackageAsync(cache, destination, token).ConfigureAwait(false);
            return true;
        }
    }

    private static void SavePackageCache(string archive, string cache)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            // 同卷移动已校验的完整文件，缓存不会留下下载到一半的压缩包。
            File.Move(archive, cache, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 其他实例可能正在读取缓存，缓存写入失败不影响已解压的模型。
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
        if (!await HasExpectedHashAsync(stream, token).ConfigureAwait(false))
            throw new InvalidDataException("安装包校验失败，请重新下载。");
    }

    private static async Task<bool> HasExpectedHashAsync(Stream archive, CancellationToken token)
    {
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(archive, token).ConfigureAwait(false));
        return hash.Equals(PackageSha256, StringComparison.OrdinalIgnoreCase);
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
        foreach (var argument in new[] { "-xf", archive, "-C", destination, "--", $"{ArchiveDirectory}/{ExecutableName}" })
            start.ArgumentList.Add(argument);
        // 各语言共用的检测或方向模型只解压一次。
        var files = RapidOcrLanguage.All.SelectMany(language => new[] { language.Detection, language.Recognition, language.Dictionary })
            .Append(RapidOcrLanguage.Orientation).Distinct(StringComparer.Ordinal);
        foreach (var file in files)
            start.ArgumentList.Add($"{ArchiveDirectory}/models/{file}");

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
