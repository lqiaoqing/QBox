using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using QBox.Core.Notes.Sync;

namespace QBox.Windows.Notes;

/// <summary>
/// 坚果云 WebDAV 客户端（固定 HTTPS 域名、禁止跨域重定向、严格 207/HTML/XML 安全校验）。
/// </summary>
public sealed class JianguoyunClient : ICloudNoteStore, IDisposable
{
    public const string FixedBaseUriString = SyncProtocolConstants.RemoteBaseUri;
    private static readonly Uri FixedBaseUri = new(FixedBaseUriString, UriKind.Absolute);
    private static readonly HttpMethod PropfindMethod = new("PROPFIND");
    private static readonly HttpMethod MkcolMethod = new("MKCOL");
    private static readonly HttpMethod MoveMethod = new("MOVE");

    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly string _authHeaderValue;
    private readonly string _allowedHost;

    public JianguoyunClient(
        string account,
        string appPassword,
        SyncCreateMode createMode = SyncCreateMode.IfNoneMatchStar,
        HttpMessageHandler? customHandler = null,
        TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(appPassword);

        CreateMode = createMode == SyncCreateMode.Unknown ? SyncCreateMode.IfNoneMatchStar : createMode;
        _allowedHost = FixedBaseUri.Host;
        _authHeaderValue = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{account.Trim()}:{appPassword}"));

        var handler = customHandler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _http = new HttpClient(handler, disposeHandler: customHandler == null)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(30)
        };
        _ownsClient = true;
    }

    public SyncCreateMode CreateMode { get; }

    private static readonly HashSet<string> AllowedAncestorPaths = new(StringComparer.Ordinal)
    {
        "",
        "QBox/",
        "QBox/NotesSync/",
        SyncProtocolConstants.RemoteRootPrefix
    };

    public async Task<CloudCollectionProbeResult> ProbeCollectionAsync(string remoteRelativePath, CancellationToken cancellationToken)
    {
        var normalized = (remoteRelativePath ?? "").Replace('\\', '/').TrimStart('/');
        if (normalized.Length > 0 && !normalized.EndsWith('/')) normalized += "/";
        if (!AllowedAncestorPaths.Contains(normalized))
            throw new InvalidDataException($"禁止探测非白名单路径：{normalized}");

        var uri = BuildSafeUri(normalized);
        using var req = CreateRequest(PropfindMethod, uri);
        req.Headers.TryAddWithoutValidation("Depth", "0");
        req.Content = new StringContent(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><d:propfind xmlns:d=\"DAV:\"><d:prop><d:resourcetype/></d:prop></d:propfind>",
            Encoding.UTF8,
            "application/xml");

        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            var code = (int)resp.StatusCode;
            if (IsRedirectStatus(resp.StatusCode))
                return new CloudCollectionProbeResult(CloudCollectionProbeStatus.NetworkError, code, ErrorMessage: "拒绝非预期重定向");
            if (code == 404)
                return new CloudCollectionProbeResult(CloudCollectionProbeStatus.NotFound, code);
            if (code is 401 or 403)
                return new CloudCollectionProbeResult(CloudCollectionProbeStatus.AuthError, code, ErrorMessage: code == 401 ? "账号或应用密码无效" : "无权访问云端目录");
            if (code is 423 or 429 or 503)
                return new CloudCollectionProbeResult(CloudCollectionProbeStatus.RateLimited, code, RetryAfter: ParseRetryAfter(resp), ErrorMessage: "坚果云暂时限制请求");
            if (code == 409)
                return new CloudCollectionProbeResult(CloudCollectionProbeStatus.ConflictOrError, code, ErrorMessage: "云端返回 HTTP 409（冲突或父目录状态异常）");
            if (code != 207 && code is < 200 or >= 300)
                return new CloudCollectionProbeResult(CloudCollectionProbeStatus.ConflictOrError, code, ErrorMessage: $"探测目录返回 HTTP {code}");

            var xmlBytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (LooksLikeHtmlLoginPage(resp.Content.Headers.ContentType?.MediaType, xmlBytes))
                return new CloudCollectionProbeResult(CloudCollectionProbeStatus.ConflictOrError, code, ErrorMessage: "服务器返回了异常 HTML 页面");

            var isCollection = ParseIsCollectionFromPropfind(xmlBytes, out var parseErr);
            if (parseErr != null)
                return new CloudCollectionProbeResult(CloudCollectionProbeStatus.ConflictOrError, code, ErrorMessage: parseErr);
            return new CloudCollectionProbeResult(
                isCollection ? CloudCollectionProbeStatus.ExistsCollection : CloudCollectionProbeStatus.ExistsNonCollection,
                code);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            return new CloudCollectionProbeResult(CloudCollectionProbeStatus.NetworkError, 0, ErrorMessage: "网络请求失败或超时");
        }
    }

    public async Task<CloudGetResult> ProbeRootAsync(CancellationToken cancellationToken)
    {
        return await SendPropfindAsync(SyncProtocolConstants.RemoteRootPrefix, depth: 0, cancellationToken).ConfigureAwait(false) switch
        {
            { Success: true } => new CloudGetResult(CloudGetStatus.Found, 207, []),
            { HttpStatusCode: 404 } => new CloudGetResult(CloudGetStatus.NotFound, 404),
            { HttpStatusCode: 401 } => new CloudGetResult(CloudGetStatus.AuthError, 401, ErrorMessage: "账号或应用密码无效"),
            { HttpStatusCode: 423 or 429 or 503 } list => new CloudGetResult(CloudGetStatus.RateLimited, list.HttpStatusCode, RetryAfter: list.RetryAfter, ErrorMessage: list.ErrorMessage),
            var other => new CloudGetResult(CloudGetStatus.ServerError, other.HttpStatusCode, ErrorMessage: other.ErrorMessage)
        };
    }

    public async Task<CloudPutResult> EnsureCollectionAsync(string remoteRelativePath, CancellationToken cancellationToken)
    {
        var clean = ValidateRemoteRelativePath(remoteRelativePath).Trim('/');
        if (clean.Length == 0) return new CloudPutResult(CloudPutStatus.Created, 200);

        var segments = clean.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "";
        foreach (var seg in segments)
        {
            current = current.Length == 0 ? seg + "/" : current + seg + "/";
            var uri = BuildSafeUri(current);
            using var req = CreateRequest(MkcolMethod, uri);
            try
            {
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                var code = (int)resp.StatusCode;
                if (code is 201 or 200 or 204) continue;
                if (code == 405)
                {
                    // 405 必须复核目标确实为目录集合（而非同名普通文件）。
                    if (AllowedAncestorPaths.Contains(current))
                    {
                        var verify = await ProbeCollectionAsync(current, cancellationToken).ConfigureAwait(false);
                        if (verify.Status != CloudCollectionProbeStatus.ExistsCollection)
                            return new CloudPutResult(CloudPutStatus.ConflictDifferent, code, ErrorMessage: $"路径 {current} 已存在但不是目录集合");
                    }
                    continue;
                }
                if (IsRedirectStatus(resp.StatusCode))
                    return new CloudPutResult(CloudPutStatus.NetworkError, code, ErrorMessage: "拒绝非预期重定向");
                if (code == 401)
                    return new CloudPutResult(CloudPutStatus.AuthError, code, ErrorMessage: "账号或应用密码无效");
                if (code is 423 or 429 or 503)
                    return new CloudPutResult(CloudPutStatus.RateLimited, code, RetryAfter: ParseRetryAfter(resp), ErrorMessage: "坚果云暂时限制请求");
                if (code == 507)
                    return new CloudPutResult(CloudPutStatus.StorageFull, code, ErrorMessage: "坚果云空间不足");
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
            {
                return new CloudPutResult(CloudPutStatus.NetworkError, 0, ErrorMessage: "网络连接失败");
            }
        }
        return new CloudPutResult(CloudPutStatus.Created, 201);
    }

    public async Task<CloudPutResult> PutImmutableAsync(string remoteRelativePath, byte[] bytes, string contentType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var clean = ValidateRemoteRelativePath(remoteRelativePath);

        // 先确保父目录存在。
        var lastSlash = clean.LastIndexOf('/');
        if (lastSlash > 0)
        {
            var dirRes = await EnsureCollectionAsync(clean[..lastSlash], cancellationToken).ConfigureAwait(false);
            if (dirRes.Status is not (CloudPutStatus.Created or CloudPutStatus.AlreadyExistedMatch))
                return dirRes;
        }

        if (CreateMode == SyncCreateMode.MoveOverwriteFalse)
            return await PutViaStagingMoveAsync(clean, bytes, contentType, cancellationToken).ConfigureAwait(false);

        var uri = BuildSafeUri(clean);
        using var req = CreateRequest(HttpMethod.Put, uri);
        req.Headers.TryAddWithoutValidation("If-None-Match", "*");
        req.Content = new ByteArrayContent(bytes);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);

        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var code = (int)resp.StatusCode;
            if (IsRedirectStatus(resp.StatusCode))
                return new CloudPutResult(CloudPutStatus.NetworkError, code, ErrorMessage: "拒绝跨域或非预期重定向");

            if (code is 200 or 201 or 204)
                return new CloudPutResult(CloudPutStatus.Created, code, resp.Headers.ETag?.Tag);

            if (code == 412 || code == 409)
            {
                // 已存在：回读逐字节核对是幂等成功还是并发冲突。
                var existing = await GetAsync(clean, cancellationToken).ConfigureAwait(false);
                if (existing.Status == CloudGetStatus.Found && existing.Content != null)
                {
                    if (existing.Content.AsSpan().SequenceEqual(bytes))
                        return new CloudPutResult(CloudPutStatus.AlreadyExistedMatch, code, existing.ETag);
                    return new CloudPutResult(CloudPutStatus.ConflictDifferent, code, existing.ETag, ErrorMessage: "目标对象已存在且内容不同");
                }
                return new CloudPutResult(CloudPutStatus.ConflictDifferent, code, ErrorMessage: "目标可能已存在但回读失败");
            }

            if (code == 401)
                return new CloudPutResult(CloudPutStatus.AuthError, code, ErrorMessage: "账号或应用密码失效");
            if (code == 403)
                return new CloudPutResult(CloudPutStatus.AuthError, code, ErrorMessage: "坚果云拒绝访问（请检查权限或请求频率限制）");
            if (code == 413)
                return new CloudPutResult(CloudPutStatus.PayloadTooLarge, code, ErrorMessage: "单个文件超过坚果云大小限制");
            if (code == 507)
                return new CloudPutResult(CloudPutStatus.StorageFull, code, ErrorMessage: "坚果云可用空间不足");
            if (code is 423 or 429 or 503)
                return new CloudPutResult(CloudPutStatus.RateLimited, code, RetryAfter: ParseRetryAfter(resp), ErrorMessage: "坚果云暂时限制请求");

            return new CloudPutResult(CloudPutStatus.ServerError, code, ErrorMessage: $"服务器返回 HTTP {code}");
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            return new CloudPutResult(CloudPutStatus.NetworkError, 0, ErrorMessage: "上传超时或网络中断，结果待核实");
        }
    }

    private async Task<CloudPutResult> PutViaStagingMoveAsync(string targetRelativePath, byte[] bytes, string contentType, CancellationToken cancellationToken)
    {
        var stagingName = $"{SyncProtocolConstants.RemoteRootPrefix}_staging/{Guid.NewGuid():N}.tmp";
        var stagingUri = BuildSafeUri(stagingName);
        var targetUri = BuildSafeUri(targetRelativePath);

        // 1. 上传到临时唯一暂存路径。
        using (var putReq = CreateRequest(HttpMethod.Put, stagingUri))
        {
            putReq.Content = new ByteArrayContent(bytes);
            putReq.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            using var putResp = await _http.SendAsync(putReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var code = (int)putResp.StatusCode;
            if (code is not (200 or 201 or 204))
                return new CloudPutResult(CloudPutStatus.ServerError, code, ErrorMessage: $"暂存上传失败 HTTP {code}");
        }

        // 2. 回读校验完整字节。
        var readBack = await GetAsync(stagingName, cancellationToken).ConfigureAwait(false);
        if (readBack.Status != CloudGetStatus.Found || readBack.Content == null || !readBack.Content.AsSpan().SequenceEqual(bytes))
            return new CloudPutResult(CloudPutStatus.ServerError, 0, ErrorMessage: "暂存对象回读校验失败");

        // 3. 同源 MOVE 到目标路径并携带 Overwrite: F。
        using var moveReq = CreateRequest(MoveMethod, stagingUri);
        moveReq.Headers.TryAddWithoutValidation("Destination", targetUri.AbsoluteUri);
        moveReq.Headers.TryAddWithoutValidation("Overwrite", "F");
        try
        {
            using var moveResp = await _http.SendAsync(moveReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var code = (int)moveResp.StatusCode;
            if (code is 201 or 204 or 200)
                return new CloudPutResult(CloudPutStatus.Created, code);
            if (code == 412)
            {
                var existing = await GetAsync(targetRelativePath, cancellationToken).ConfigureAwait(false);
                if (existing.Status == CloudGetStatus.Found && existing.Content != null && existing.Content.AsSpan().SequenceEqual(bytes))
                    return new CloudPutResult(CloudPutStatus.AlreadyExistedMatch, code, existing.ETag);
                return new CloudPutResult(CloudPutStatus.ConflictDifferent, code, ErrorMessage: "MOVE 目标已存在且内容不同");
            }
            return new CloudPutResult(CloudPutStatus.ServerError, code, ErrorMessage: $"MOVE 返回 HTTP {code}");
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            return new CloudPutResult(CloudPutStatus.NetworkError, 0, ErrorMessage: "MOVE 超时或网络中断，结果待核实");
        }
    }

    public async Task<CloudGetResult> GetAsync(string remoteRelativePath, CancellationToken cancellationToken)
    {
        var clean = ValidateRemoteRelativePath(remoteRelativePath);
        var uri = BuildSafeUri(clean);
        using var req = CreateRequest(HttpMethod.Get, uri);
        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            var code = (int)resp.StatusCode;
            if (IsRedirectStatus(resp.StatusCode))
                return new CloudGetResult(CloudGetStatus.InvalidResponse, code, ErrorMessage: "拒绝非预期重定向");
            if (code == 404)
                return new CloudGetResult(CloudGetStatus.NotFound, code);
            if (code is 401 or 403)
                return new CloudGetResult(CloudGetStatus.AuthError, code, ErrorMessage: "账号或应用密码失效，或无权访问");
            if (code is 423 or 429 or 503)
                return new CloudGetResult(CloudGetStatus.RateLimited, code, RetryAfter: ParseRetryAfter(resp), ErrorMessage: "坚果云暂时限制请求");
            if (code is < 200 or >= 300)
                return new CloudGetResult(CloudGetStatus.ServerError, code, ErrorMessage: $"服务器返回 HTTP {code}");

            var data = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (LooksLikeHtmlLoginPage(resp.Content.Headers.ContentType?.MediaType, data))
                return new CloudGetResult(CloudGetStatus.InvalidResponse, code, ErrorMessage: "服务器返回了 HTML 页面而非同步数据");

            return new CloudGetResult(CloudGetStatus.Found, code, data, resp.Headers.ETag?.Tag);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            return new CloudGetResult(CloudGetStatus.NetworkError, 0, ErrorMessage: "网络请求失败或超时");
        }
    }

    /// <summary>物理删除单个经路径白名单校验的云端文件对象（禁止目录、通配符和越界路径）。</summary>
    public async Task<CloudDeleteResult> DeleteAsync(string remoteRelativePath, CancellationToken cancellationToken)
    {
        var clean = ValidateRemoteRelativePath(remoteRelativePath);
        if (string.IsNullOrWhiteSpace(clean) || clean.EndsWith('/') || clean.Contains('*'))
            return new CloudDeleteResult(CloudDeleteStatus.ConflictOrError, 400, ErrorMessage: "拒绝删除目录或通配符路径");

        var uri = BuildSafeUri(clean);
        using var req = CreateRequest(HttpMethod.Delete, uri);
        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var code = (int)resp.StatusCode;
            if (IsRedirectStatus(resp.StatusCode))
                return new CloudDeleteResult(CloudDeleteStatus.ConflictOrError, code, ErrorMessage: "拒绝非预期重定向");
            if (code is 200 or 202 or 204)
                return new CloudDeleteResult(CloudDeleteStatus.Deleted, code);
            if (code == 404)
                return new CloudDeleteResult(CloudDeleteStatus.NotFound, code);
            if (code is 401 or 403)
                return new CloudDeleteResult(CloudDeleteStatus.AuthError, code, ErrorMessage: "账号或应用密码失效，或无权删除");
            if (code is 423 or 429 or 503)
                return new CloudDeleteResult(CloudDeleteStatus.RateLimited, code, ParseRetryAfter(resp), "坚果云暂时限制请求");
            if (code == 409)
                return new CloudDeleteResult(CloudDeleteStatus.ConflictOrError, code, ErrorMessage: "远端状态冲突，稍后重试");
            return new CloudDeleteResult(CloudDeleteStatus.ServerError, code, ErrorMessage: $"删除返回 HTTP {code}");
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            return new CloudDeleteResult(CloudDeleteStatus.NetworkError, 0, ErrorMessage: "删除请求失败或超时，保留待清理");
        }
    }

    public Task<CloudListResult> ListDirectoryAsync(string remoteRelativePath, CancellationToken cancellationToken) =>
        SendPropfindAsync(remoteRelativePath, depth: 1, cancellationToken);

    private async Task<CloudListResult> SendPropfindAsync(string remoteRelativePath, int depth, CancellationToken cancellationToken)
    {
        var clean = ValidateRemoteRelativePath(remoteRelativePath);
        if (!clean.EndsWith('/')) clean += "/";
        var uri = BuildSafeUri(clean);
        using var req = CreateRequest(PropfindMethod, uri);
        req.Headers.TryAddWithoutValidation("Depth", depth.ToString());
        req.Content = new StringContent("<?xml version=\"1.0\" encoding=\"utf-8\"?><d:propfind xmlns:d=\"DAV:\"><d:prop><d:resourcetype/><d:getcontentlength/></d:prop></d:propfind>", Encoding.UTF8, "application/xml");

        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            var code = (int)resp.StatusCode;
            if (IsRedirectStatus(resp.StatusCode))
                return new CloudListResult(false, code, [], false, ErrorMessage: "拒绝非预期重定向");
            if (code == 404)
                return new CloudListResult(false, code, [], false, ErrorMessage: "目录不存在");
            if (code is 401 or 403)
                return new CloudListResult(false, code, [], false, ErrorMessage: "无权限或应用密码失效");
            if (code is 423 or 429 or 503)
                return new CloudListResult(false, code, [], false, ParseRetryAfter(resp), "坚果云暂时限制请求");
            if (code != 207 && code is < 200 or >= 300)
                return new CloudListResult(false, code, [], false, ErrorMessage: $"PROPFIND 返回 HTTP {code}");

            var xmlBytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (LooksLikeHtmlLoginPage(resp.Content.Headers.ContentType?.MediaType, xmlBytes))
                return new CloudListResult(false, code, [], false, ErrorMessage: "PROPFIND 返回了异常 HTML 页面");

            return ParseMultiStatusSafely(xmlBytes, code, uri.AbsolutePath);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            return new CloudListResult(false, 0, [], false, ErrorMessage: "目录查询失败或超时");
        }
    }

    /// <summary>
    /// 禁用 DTD 与外部实体安全解析 WebDAV 207 响应，并逐条检查 status，拒绝包含错误项的假成功 207。
    /// </summary>
    private static CloudListResult ParseMultiStatusSafely(byte[] xmlBytes, int topStatusCode, string requestPath)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 4 * 1024 * 1024
            };
            using var ms = new MemoryStream(xmlBytes);
            using var reader = XmlReader.Create(ms, settings);
            var doc = XDocument.Load(reader, LoadOptions.None);
            XNamespace dav = "DAV:";
            var responses = doc.Descendants(dav + "response").ToArray();
            var children = new List<string>();
            var normalizedReqPath = Uri.UnescapeDataString(requestPath).TrimEnd('/');

            foreach (var r in responses)
            {
                var statusText = r.Descendants(dav + "status").FirstOrDefault()?.Value ?? "";
                if (statusText.Contains(" 4") || statusText.Contains(" 5"))
                {
                    return new CloudListResult(false, topStatusCode, [], false, ErrorMessage: $"207 响应包含子项错误：{statusText}");
                }
                var href = r.Element(dav + "href")?.Value ?? "";
                if (string.IsNullOrWhiteSpace(href)) continue;
                var unescaped = Uri.UnescapeDataString(href).TrimEnd('/');
                if (string.Equals(unescaped, normalizedReqPath, StringComparison.OrdinalIgnoreCase)) continue;
                var name = unescaped.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
                if (!string.IsNullOrWhiteSpace(name)) children.Add(name);
            }

            var possiblyTruncated = children.Count >= 750;
            return new CloudListResult(true, topStatusCode, [.. children], possiblyTruncated);
        }
        catch (XmlException)
        {
            return new CloudListResult(false, topStatusCode, [], false, ErrorMessage: "WebDAV XML 响应损坏或包含非法实体");
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, Uri uri)
    {
        // 双重校验：永远只允许向固定 HTTPS 坚果云域名发送 Authorization。
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, _allowedHost, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("禁止向非坚果云 HTTPS 域名发送请求或凭据");
        }
        var req = new HttpRequestMessage(method, uri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", _authHeaderValue);
        req.Headers.UserAgent.ParseAdd("QBox-NotesSync/2.1.0");
        return req;
    }

    private static bool ParseIsCollectionFromPropfind(byte[] xmlBytes, out string? error)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 1024 * 1024
            };
            using var ms = new MemoryStream(xmlBytes);
            using var reader = XmlReader.Create(ms, settings);
            var doc = XDocument.Load(reader, LoadOptions.None);
            XNamespace dav = "DAV:";
            var first = doc.Descendants(dav + "response").FirstOrDefault();
            if (first == null)
            {
                error = "207 响应缺少 response 节点";
                return false;
            }
            var statusText = first.Descendants(dav + "status").FirstOrDefault()?.Value ?? "";
            if (statusText.Contains(" 4") || statusText.Contains(" 5"))
            {
                error = $"207 子项错误：{statusText}";
                return false;
            }
            error = null;
            return first.Descendants(dav + "collection").Any();
        }
        catch (XmlException)
        {
            error = "WebDAV XML 响应损坏或包含非法实体";
            return false;
        }
    }

    private Uri BuildSafeUri(string cleanRelativePath)
    {
        var encoded = string.Join('/', cleanRelativePath
            .TrimStart('/')
            .Split('/', StringSplitOptions.None)
            .Select(seg => seg.Length == 0 ? "" : Uri.EscapeDataString(seg)));
        var combined = new Uri(FixedBaseUri, encoded);
        if (!combined.AbsoluteUri.StartsWith(FixedBaseUriString, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请求 URI 越界");
        return combined;
    }

    private static string ValidateRemoteRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("远端路径不能为空", nameof(path));
        if (path.Contains("..") || path.Contains('\\') || path.Contains(':'))
            throw new InvalidDataException("远端路径包含非法片段");
        var trimmed = path.TrimStart('/');
        if (!trimmed.StartsWith(SyncProtocolConstants.RemoteRootPrefix, StringComparison.Ordinal) &&
            !string.Equals(trimmed + "/", SyncProtocolConstants.RemoteRootPrefix, StringComparison.Ordinal))
        {
            throw new InvalidDataException("禁止访问 QBox/NotesSync/v1/ 以外的云端路径");
        }
        return trimmed;
    }

    private static bool IsRedirectStatus(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static bool LooksLikeHtmlLoginPage(string? mediaType, byte[] data)
    {
        if (mediaType != null && mediaType.Contains("html", StringComparison.OrdinalIgnoreCase)) return true;
        if (data.Length == 0) return false;
        var head = Encoding.UTF8.GetString(data.AsSpan(0, Math.Min(128, data.Length))).TrimStart();
        return head.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) ||
               head.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    private static DateTimeOffset? ParseRetryAfter(HttpResponseMessage resp)
    {
        var ra = resp.Headers.RetryAfter;
        if (ra == null) return null;
        if (ra.Delta.HasValue) return DateTimeOffset.UtcNow.Add(ra.Delta.Value);
        if (ra.Date.HasValue) return ra.Date.Value;
        return null;
    }

    public void Dispose()
    {
        if (_ownsClient) _http.Dispose();
    }
}
