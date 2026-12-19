using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using QBox.Core.Updates;

namespace QBox.Desktop;

internal static class ProductUpdates
{
    private const string LatestManifestUrl = "https://github.com/lqiaoqing/QBox/releases/latest/download/latest.json";
    private const string LatestReleaseApi = "https://api.github.com/repos/lqiaoqing/QBox/releases/latest";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(10) };

    internal static async Task<ProductUpdateInfo?> CheckAsync(CancellationToken cancellation)
    {
        // 优先读取 Release 静态清单 latest.json，彻底避开 api.github.com 未认证 60 次/小时限流。
        using var manifestRequest = new HttpRequestMessage(HttpMethod.Get, LatestManifestUrl);
        manifestRequest.Headers.UserAgent.ParseAdd("QBox");
        using var manifestResponse = await Client.SendAsync(manifestRequest, cancellation).ConfigureAwait(false);
        if (manifestResponse.StatusCode != HttpStatusCode.NotFound)
        {
            manifestResponse.EnsureSuccessStatusCode();
            await using var body = await manifestResponse.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            using var manifest = await JsonDocument.ParseAsync(body, cancellationToken: cancellation).ConfigureAwait(false);
            var update = ReadLatestManifest(manifest.RootElement);
            if (update == null) return null;
            // 静态清单缺少摘要时尝试用 GitHub Releases API 正文回退；失败不影响已校验的安装包。
            if (update.Notes.Length > 0) return update;
            var fallback = await TryFetchReleaseNotesAsync(update.Version, cancellation).ConfigureAwait(false);
            return fallback is { } notes
                ? update with { Title = update.Title ?? notes.Title, Highlights = notes.Highlights }
                : update;
        }

        // 若最新 Release 尚未附带 latest.json，再回退到 GitHub Releases API。
        using var apiRequest = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
        apiRequest.Headers.UserAgent.ParseAdd("QBox");
        apiRequest.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var apiResponse = await Client.SendAsync(apiRequest, cancellation).ConfigureAwait(false);
        if (apiResponse.StatusCode == HttpStatusCode.NotFound) return null;
        apiResponse.EnsureSuccessStatusCode();
        await using var apiBody = await apiResponse.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var release = await JsonDocument.ParseAsync(apiBody, cancellationToken: cancellation).ConfigureAwait(false);
        return ReadPublishedUpdate(release.RootElement);
    }

    private static async Task<(string? Title, ProductUpdateHighlight[] Highlights)?> TryFetchReleaseNotesAsync(
        Version version, CancellationToken cancellation)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            request.Headers.UserAgent.ParseAdd("QBox");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await Client.SendAsync(request, cancellation).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            using var release = await JsonDocument.ParseAsync(body, cancellationToken: cancellation).ConfigureAwait(false);
            return ProductUpdateReader.ReadPublishedReleaseNotes(release.RootElement, version);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or TaskCanceledException or OperationCanceledException)
        {
            if (error is OperationCanceledException && cancellation.IsCancellationRequested) throw;
            return null;
        }
    }

    internal static ProductUpdateInfo? ReadLatestManifest(JsonElement manifest) =>
        ProductUpdateReader.ReadLatestManifest(manifest);

    internal static ProductUpdateInfo? ReadPublishedUpdate(JsonElement release) =>
        ProductUpdateReader.ReadPublishedUpdate(release);

    internal static async Task<string> DownloadAsync(ProductUpdateInfo update, string stateDirectory, IProgress<int> progress,
        CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        using var request = new HttpRequestMessage(HttpMethod.Get, update.DownloadUri);
        request.Headers.UserAgent.ParseAdd("QBox");
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        return await SaveVerifiedInstallerAsync(update, stateDirectory, source, progress, timeout.Token).ConfigureAwait(false);
    }

    internal static async Task<string> SaveVerifiedInstallerAsync(ProductUpdateInfo update, string stateDirectory, Stream source,
        IProgress<int> progress, CancellationToken cancellation)
    {
        var directory = Directory.CreateDirectory(Path.Combine(stateDirectory, "updates")).FullName;
        var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.part");
        var installer = Path.Combine(directory, "QBox-Setup-x64.exe");
        try
        {
            // 校验失败或取消时只清理本次临时文件，完整包通过校验后再替换缓存。
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            await using (output.ConfigureAwait(false))
            {
                var buffer = new byte[64 * 1024];
                long total = 0;
                var reported = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false)) != 0)
                {
                    total += read;
                    if (total > update.Size) throw new InvalidDataException("更新包超出发布文件大小。");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                    var percent = (int)(100 * total / update.Size);
                    if (percent != reported) progress.Report(reported = percent);
                }
                if (total != update.Size || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), update.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("更新包校验失败。");
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary, installer, overwrite: true);
            return installer;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static void StartInstaller(string path)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = true };
        // 安装器等本实例和后台任务释放文件后再覆盖，并在成功后重新打开 QBox。
        foreach (var argument in new[] { "/QBOXUPDATE=1", "/SILENT", "/SP-", "/NORESTART" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("无法启动更新安装器。");
    }
}
