using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using QBox.Core.Translation;

namespace QBox.Desktop.Translation;

internal sealed record OpenAiTranslationOptions(string BaseUrl, string ApiKey, string Model, string Prompt);

internal abstract class OnlineTranslationProvider(Func<bool> allowOnline) : ITranslationProvider
{
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private static readonly HttpClient LoopbackClient = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    public abstract string EngineId { get; }
    public abstract string DisplayName { get; }
    public bool IsOnline => true;
    public virtual bool IsConfigured => true;

    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, Action<string>? onDelta, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        string? message = null;
        var text = "";
        if (!allowOnline()) message = "当前为纯离线模式，请在设置中开启联网翻译。";
        else if (!IsConfigured) message = "请先保存此引擎的配置。";
        else
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                text = await TranslateOnlineAsync(request, onDelta, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                message = "在线翻译等待超时，请检查网络后重试。";
            }
            catch (HttpRequestException error)
            {
                message = error.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "认证失败或服务拒绝访问，请检查 API Key 和端点。",
                    HttpStatusCode.TooManyRequests => "服务已限流，请稍后重试。",
                    HttpStatusCode.PaymentRequired => "服务额度不足，请检查账户余额。",
                    _ => "在线翻译连接失败，请检查网络、服务端点和模型名称。"
                };
            }
            catch (Exception error) when (error is JsonException or IOException or InvalidDataException or InvalidOperationException or FormatException or KeyNotFoundException or IndexOutOfRangeException)
            {
                message = "在线引擎返回了无法识别的数据，请检查服务端点和模型配置。";
            }
        }
        if (message != null && EngineId is TranslationEngineIds.OnlineBing or TranslationEngineIds.OnlineGoogle)
            if (allowOnline()) message += " 免 Key 通道为实验功能，可切回离线或改用已配置 API Key 的引擎。";
        return new(EngineId, DisplayName, request.SourceLanguage, request.TargetLanguage, text, null, elapsed.Elapsed, false, message);
    }

    protected async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!allowOnline()) throw new InvalidOperationException("联网已关闭。");
        var client = request.RequestUri?.IsLoopback == true ? LoopbackClient : SharedClient;
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        try
        {
            response.EnsureSuccessStatusCode();
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    protected abstract Task<string> TranslateOnlineAsync(TranslationRequest request, Action<string>? onDelta, CancellationToken token);
}

internal sealed class BingTranslationProvider(Func<bool> allowOnline) : OnlineTranslationProvider(allowOnline)
{
    private readonly SemaphoreSlim _tokenGate = new(1);
    private string? _accessToken;
    private DateTimeOffset _validUntil;
    public override string EngineId => TranslationEngineIds.OnlineBing;
    public override string DisplayName => "微软必应（实验）";

    protected override async Task<string> TranslateOnlineAsync(TranslationRequest request, Action<string>? onDelta, CancellationToken token)
    {
        var auth = await GetAccessTokenAsync(token).ConfigureAwait(false);
        var source = Uri.EscapeDataString(request.SourceLanguage);
        var target = Uri.EscapeDataString(request.TargetLanguage);
        using var message = new HttpRequestMessage(HttpMethod.Post,
            $"https://api-edge.cognitive.microsofttranslator.com/translate?api-version=3.0&from={source}&to={target}");
        message.Headers.Authorization = new("Bearer", auth);
        message.Content = JsonContent.Create(new[] { new { Text = request.SourceText } });
        using var response = await SendAsync(message, token).ConfigureAwait(false);
        using var json = await TranslationHttp.ReadJsonAsync(response, token).ConfigureAwait(false);
        return json.RootElement[0].GetProperty("translations")[0].GetProperty("text").GetString() ?? "";
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken token)
    {
        await _tokenGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_accessToken != null && DateTimeOffset.UtcNow < _validUntil) return _accessToken;
            using var message = new HttpRequestMessage(HttpMethod.Get, "https://edge.microsoft.com/translate/auth");
            using var response = await SendAsync(message, token).ConfigureAwait(false);
            var value = (await response.Content.ReadAsStringAsync(token).ConfigureAwait(false)).Trim();
            if (value.Length == 0) throw new InvalidDataException("空认证响应。");
            _validUntil = DateTimeOffset.UtcNow.AddMinutes(8);
            return _accessToken = value;
        }
        finally { _tokenGate.Release(); }
    }
}

internal sealed class GoogleTranslationProvider(Func<bool> allowOnline) : OnlineTranslationProvider(allowOnline)
{
    public override string EngineId => TranslationEngineIds.OnlineGoogle;
    public override string DisplayName => "Google 翻译（实验）";

    protected override async Task<string> TranslateOnlineAsync(TranslationRequest request, Action<string>? onDelta, CancellationToken token)
    {
        static string Code(string code) => Uri.EscapeDataString(code == "zh-Hans" ? "zh-CN" : code);
        var url = "https://translate.googleapis.com/translate_a/single?client=gtx&dt=t"
            + $"&sl={Code(request.SourceLanguage)}&tl={Code(request.TargetLanguage)}&q={Uri.EscapeDataString(request.SourceText)}";
        using var message = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await SendAsync(message, token).ConfigureAwait(false);
        using var json = await TranslationHttp.ReadJsonAsync(response, token).ConfigureAwait(false);
        return string.Concat(json.RootElement[0].EnumerateArray()
            .Where(part => part.ValueKind == JsonValueKind.Array && part.GetArrayLength() != 0)
            .Select(part => part[0].GetString()));
    }
}

internal sealed class DeepLTranslationProvider(Func<bool> allowOnline, Func<string> apiKey) : OnlineTranslationProvider(allowOnline)
{
    public override string EngineId => TranslationEngineIds.OnlineDeepL;
    public override string DisplayName => "DeepL";
    public override bool IsConfigured => !string.IsNullOrWhiteSpace(apiKey());

    protected override async Task<string> TranslateOnlineAsync(TranslationRequest request, Action<string>? onDelta, CancellationToken token)
    {
        var key = apiKey().Trim();
        var host = key.EndsWith(":fx", StringComparison.Ordinal) ? "api-free.deepl.com" : "api.deepl.com";
        var source = request.SourceLanguage == "zh-Hans" ? "ZH" : request.SourceLanguage.ToUpperInvariant();
        using var message = new HttpRequestMessage(HttpMethod.Post, $"https://{host}/v2/translate");
        message.Headers.Authorization = new("DeepL-Auth-Key", key);
        message.Content = JsonContent.Create(new
        {
            text = new[] { request.SourceText },
            source_lang = source,
            target_lang = request.TargetLanguage.ToUpperInvariant()
        });
        using var response = await SendAsync(message, token).ConfigureAwait(false);
        using var json = await TranslationHttp.ReadJsonAsync(response, token).ConfigureAwait(false);
        return json.RootElement.GetProperty("translations")[0].GetProperty("text").GetString() ?? "";
    }
}

internal sealed class OpenAiCompatibleTranslationProvider(Func<bool> allowOnline, Func<OpenAiTranslationOptions> options)
    : OnlineTranslationProvider(allowOnline)
{
    public override string EngineId => TranslationEngineIds.OnlineOpenAi;
    public override string DisplayName => "OpenAI 兼容";
    public override bool IsConfigured => TryResolveEndpoint(options(), out _);

    protected override async Task<string> TranslateOnlineAsync(TranslationRequest request, Action<string>? onDelta, CancellationToken token)
    {
        var config = options();
        if (!TryResolveEndpoint(config, out var endpoint)) throw new InvalidOperationException("无效端点。");
        var (source, target) = TranslationHttp.LanguageNames(request);
        var prompt = string.IsNullOrWhiteSpace(config.Prompt)
            ? $"Translate from {source} to {target}. Output only the translation. Preserve line breaks, code, and proper nouns."
            : config.Prompt.Replace("{source_language}", source, StringComparison.Ordinal)
                .Replace("{target_language}", target, StringComparison.Ordinal);
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(config.ApiKey)) message.Headers.Authorization = new("Bearer", config.ApiKey.Trim());
        message.Content = JsonContent.Create(new
        {
            model = config.Model.Trim(),
            stream = true,
            messages = new[] { new { role = "system", content = prompt }, new { role = "user", content = request.SourceText } }
        });
        using var response = await SendAsync(message, token).ConfigureAwait(false);
        return await TranslationHttp.ReadChatStreamAsync(response, onDelta, token).ConfigureAwait(false);
    }

    private static bool TryResolveEndpoint(OpenAiTranslationOptions settings, out Uri? endpoint)
    {
        endpoint = null;
        if (string.IsNullOrWhiteSpace(settings.Model)
            || !Uri.TryCreate(settings.BaseUrl.Trim(), UriKind.Absolute, out var uri)
            || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0) return false;
        if (uri.Scheme != "https" && (uri.Scheme != "http" || !uri.IsLoopback)) return false;
        return Uri.TryCreate(uri.AbsoluteUri.TrimEnd('/') + "/chat/completions", UriKind.Absolute, out endpoint);
    }
}

internal static class TranslationHttp
{
    internal static (string Source, string Target) LanguageNames(TranslationRequest request) =>
        (TranslationLanguage.Get(request.SourceLanguage).PromptName, TranslationLanguage.Get(request.TargetLanguage).PromptName);

    internal static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
    }

    internal static async Task<string> ReadChatStreamAsync(HttpResponseMessage response, Action<string>? onDelta, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = new StringBuilder();
        var finished = false;
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") { finished = true; break; }
            using var json = JsonDocument.Parse(data);
            var root = json.RootElement;
            if (root.TryGetProperty("error", out _)) throw new InvalidDataException("引擎报告翻译失败。");
            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0) continue;
            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
            {
                if (reason.GetString() is "length" or "content_filter")
                    throw new InvalidDataException("译文被引擎截断。");
                finished = true;
            }
            if (!choice.TryGetProperty("delta", out var delta) || !delta.TryGetProperty("content", out var content)
                || content.ValueKind != JsonValueKind.String || content.GetString() is not { Length: > 0 } fragment) continue;
            text.Append(fragment);
            onDelta?.Invoke(fragment);
        }
        if (!finished || text.Length == 0) throw new InvalidDataException("翻译数据流中断或为空。");
        return text.ToString();
    }
}
