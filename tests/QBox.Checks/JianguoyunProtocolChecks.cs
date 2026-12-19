using System.Net;
using System.Net.Http.Headers;
using System.Text;
using QBox.Core.Notes.Sync;
using QBox.Windows.Notes;

namespace QBox.Checks;

/// <summary>
/// 坚果云 WebDAV 协议客户端安全与异常处理检查（覆盖 B07 / B08 / E04 / E05 / E07）。
/// </summary>
internal static class JianguoyunProtocolChecks
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    public static async Task RunAsync(CheckSuite checks)
    {
        await checks.RunAsync("jianguoyun-rejects-redirect-and-html-login", async () =>
        {
            using var redirectClient = new JianguoyunClient("a@b.com", "secret", customHandler: new StubHandler(_ =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.Found);
                resp.Headers.Location = new Uri("https://evil.example.com/steal");
                return resp;
            }));
            var redirRes = await redirectClient.GetAsync(SyncProtocolConstants.RemoteRootPrefix + "vault.json", CancellationToken.None);
            if (redirRes.Status != CloudGetStatus.InvalidResponse)
                throw new InvalidOperationException("必须拒绝跨域或非预期重定向");

            using var htmlClient = new JianguoyunClient("a@b.com", "secret", customHandler: new StubHandler(_ =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<!DOCTYPE html><html><body>Login</body></html>", Encoding.UTF8, "text/html")
                };
                return resp;
            }));
            var htmlRes = await htmlClient.GetAsync(SyncProtocolConstants.RemoteRootPrefix + "vault.json", CancellationToken.None);
            if (htmlRes.Status != CloudGetStatus.InvalidResponse)
                throw new InvalidOperationException("必须拒绝 HTML 登录页假成功响应");
        });

        await checks.RunAsync("jianguoyun-rejects-partial-error-207-and-xxe", async () =>
        {
            const string partial207 = """
                <?xml version="1.0" encoding="utf-8"?>
                <d:multistatus xmlns:d="DAV:">
                  <d:response>
                    <d:href>/dav/QBox/NotesSync/v1/ok.json</d:href>
                    <d:propstat><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
                  </d:response>
                  <d:response>
                    <d:href>/dav/QBox/NotesSync/v1/bad.json</d:href>
                    <d:propstat><d:status>HTTP/1.1 403 Forbidden</d:status></d:propstat>
                  </d:response>
                </d:multistatus>
                """;
            using var client207 = new JianguoyunClient("a@b.com", "secret", customHandler: new StubHandler(_ =>
                new HttpResponseMessage((HttpStatusCode)207) { Content = new StringContent(partial207, Encoding.UTF8, "application/xml") }));
            var res207 = await client207.ListDirectoryAsync(SyncProtocolConstants.RemoteRootPrefix, CancellationToken.None);
            if (res207.Success) throw new InvalidOperationException("包含 403 子项的假成功 207 必须判失败");

            const string xxeXml = """<!DOCTYPE foo [<!ENTITY xxe SYSTEM "file:///c:/windows/win.ini">]><d:multistatus xmlns:d="DAV:">&xxe;</d:multistatus>""";
            using var clientXxe = new JianguoyunClient("a@b.com", "secret", customHandler: new StubHandler(_ =>
                new HttpResponseMessage((HttpStatusCode)207) { Content = new StringContent(xxeXml, Encoding.UTF8, "application/xml") }));
            var resXxe = await clientXxe.ListDirectoryAsync(SyncProtocolConstants.RemoteRootPrefix, CancellationToken.None);
            if (resXxe.Success) throw new InvalidOperationException("包含 DTD/XXE 的 XML 必须被拒绝");
        });

        await checks.RunAsync("jianguoyun-maps-401-413-429-507-and-retry-after", async () =>
        {
            using var client429 = new JianguoyunClient("a@b.com", "secret", customHandler: new StubHandler(_ =>
            {
                var r = new HttpResponseMessage((HttpStatusCode)429);
                r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
                return r;
            }));
            var res429 = await client429.GetAsync(SyncProtocolConstants.RemoteRootPrefix + "vault.json", CancellationToken.None);
            if (res429.Status != CloudGetStatus.RateLimited || res429.RetryAfter == null)
                throw new InvalidOperationException("429 必须映射为 RateLimited 并解析 Retry-After");

            using var client401 = new JianguoyunClient("a@b.com", "secret", customHandler: new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)));
            var res401 = await client401.GetAsync(SyncProtocolConstants.RemoteRootPrefix + "vault.json", CancellationToken.None);
            CheckSuite.Equal(CloudGetStatus.AuthError, res401.Status, "401 必须映射为 AuthError");

            using var client507 = new JianguoyunClient("a@b.com", "secret", customHandler: new StubHandler(_ => new HttpResponseMessage((HttpStatusCode)507)));
            var res507 = await client507.PutImmutableAsync(SyncProtocolConstants.RemoteRootPrefix + "test.json", [1], "application/json", CancellationToken.None);
            CheckSuite.Equal(CloudPutStatus.StorageFull, res507.Status, "507 必须映射为 StorageFull");
        });

        await checks.RunAsync("jianguoyun-blocks-out-of-prefix-path", async () =>
        {
            using var client = new JianguoyunClient("a@b.com", "secret", customHandler: new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
            var threw = false;
            try { await client.GetAsync("OtherFolder/secret.txt", CancellationToken.None); }
            catch (InvalidDataException) { threw = true; }
            if (!threw) throw new InvalidOperationException("必须拒绝访问 QBox/NotesSync/v1/ 以外的路径");
        });
    }
}
