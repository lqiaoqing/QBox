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

namespace QBox.Desktop;

internal sealed record ProductUpdate(Version Version, Uri DownloadUri, long Size, string Sha256);

internal static class ProductUpdates
{
    private const string ReleaseDownloads = "https://github.com/lqiaoqing/QBox/releases/download/";
    private const string LatestReleaseApi = "https://api.github.com/repos/lqiaoqing/QBox/releases/latest";
    private const int MaxInstallerBytes = 100 * 1024 * 1024;
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(10) };

    internal static async Task<ProductUpdate?> CheckAsync(CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
        request.Headers.UserAgent.ParseAdd("QBox");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Client.SendAsync(request, cancellation).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var release = await JsonDocument.ParseAsync(body, cancellationToken: cancellation).ConfigureAwait(false);
        return ReadPublishedUpdate(release.RootElement);
    }

    internal static ProductUpdate? ReadPublishedUpdate(JsonElement release)
    {
        if (release.ValueKind != JsonValueKind.Object ||
            !release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String ||
            !Version.TryParse(tag.GetString()?.TrimStart('v', 'V'), out var version) ||
            version.Build < 0 || version.Revision >= 0 ||
            IsTrue(release, "draft") || IsTrue(release, "prerelease") ||
            !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;

        var tagName = tag.GetString();
        if (tagName != $"v{version}" && tagName != $"V{version}" && tagName != version.ToString()) return null;
        var fileName = $"QBox-Setup-{version}-x64.exe";
        var expectedUrl = $"{ReleaseDownloads}{tagName}/{fileName}";
        // 自动执行的安装包必须来自本仓库正式发布，且下载前已有可校验的长度和摘要。
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object || ReadString(asset, "name") != fileName ||
                ReadString(asset, "browser_download_url") != expectedUrl ||
                !asset.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt64(out var bytes) || bytes is <= 0 or > MaxInstallerBytes) continue;
            var digest = ReadString(asset, "digest");
            if (digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) &&
                digest[7..].All(Uri.IsHexDigit)) return new(version, new Uri(expectedUrl), bytes, digest[7..]);
        }
        return null;
    }

    private static bool IsTrue(JsonElement value, string key) =>
        value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.True;

    private static string? ReadString(JsonElement value, string key) =>
        value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    internal static async Task<string> DownloadAsync(ProductUpdate update, string stateDirectory, IProgress<int> progress,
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

    internal static async Task<string> SaveVerifiedInstallerAsync(ProductUpdate update, string stateDirectory, Stream source,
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
