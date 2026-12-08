using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace QBox.Desktop;

internal static class ProductUpdates
{
    internal const string ReleasePage = "https://github.com/lqiaoqing/QBox/releases/latest";
    private const string LatestReleaseApi = "https://api.github.com/repos/lqiaoqing/QBox/releases/latest";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(10) };

    internal static async Task<Version?> CheckAsync(CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
        request.Headers.UserAgent.ParseAdd("QBox");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Client.SendAsync(request, cancellation).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var release = await JsonDocument.ParseAsync(body, cancellationToken: cancellation).ConfigureAwait(false);
        return ReadPublishedVersion(release.RootElement);
    }

    internal static Version? ReadPublishedVersion(JsonElement release)
    {
        if (release.ValueKind != JsonValueKind.Object ||
            !release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String ||
            !Version.TryParse(tag.GetString()?.TrimStart('v', 'V'), out var version) ||
            version.Build < 0 || version.Revision >= 0 ||
            !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;

        // GitHub 的最新正式 Release 也可能只是源码标签，只有实际上传 QBox 包才提示更新。
        return assets.EnumerateArray().Any(asset => asset.ValueKind == JsonValueKind.Object &&
            asset.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
            name.GetString() == $"QBox-Setup-{version}-x64.exe") ? version : null;
    }
}
