using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using QBox.Core.Search;

namespace QBox.Core.Translation;

public sealed partial class TranslationCoordinator(
    IEnumerable<ITranslationProvider> providers,
    Func<bool> allowOnline,
    TranslationHistoryStore history,
    Action<Exception>? log = null)
{
    private readonly Dictionary<string, ITranslationProvider> _providers =
        providers.ToDictionary(provider => provider.EngineId, StringComparer.Ordinal);
    private const string OfflineMessage = "当前为纯离线模式，请在设置中开启联网翻译。";
    private const int LocalLimit = 800;
    private const int OnlineLimit = 1200;
    private const int GoogleEncodedQueryLimit = 5400;
    public IReadOnlyCollection<ITranslationProvider> Providers => _providers.Values;
    public TranslationHistoryStore History => history;

    public Task<TranslationResult> TranslateAsync(LatestQueryGate gate, TranslationRequest request,
        Action<string>? onDelta = null, CancellationToken cancellationToken = default, Action<int, int>? onSegment = null)
    {
        return RunAsync(gate, (notify, token) => TranslateEngineAsync(request, notify, onDelta, onSegment, token), cancellationToken);
    }

    public Task<TranslationResult[]> TranslateCompareAsync(LatestQueryGate gate, TranslationRequest request, string secondaryEngine,
        Action<string>? onPrimary = null, Action<string>? onSecondary = null, CancellationToken cancellationToken = default)
    {
        // 对照的两侧共享同一输入版本，但各自按选定引擎执行。
        return RunAsync(gate, (notify, token) => Task.WhenAll(
            TranslateEngineAsync(request, notify, onPrimary, null, token),
            TranslateEngineAsync(request with { EngineId = secondaryEngine }, notify, onSecondary, null, token)),
            cancellationToken);
    }

    private static async Task<T> RunAsync<T>(LatestQueryGate gate,
        Func<Action<Action>, CancellationToken, Task<T>> run, CancellationToken externalToken)
    {
        using var version = gate.Begin();
        using var tokenSource = CancellationTokenSource.CreateLinkedTokenSource(version.Token, externalToken);
        var token = tokenSource.Token;
        var result = await run(action =>
        {
            if (gate.IsCurrent(version) && !token.IsCancellationRequested) action();
        }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return result;
    }

    private async Task<TranslationResult> TranslateEngineAsync(TranslationRequest request, Action<Action> notify,
        Action<string>? onDelta, Action<int, int>? onSegment, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var source = TranslationLanguage.Get(request.SourceLanguage).Code;
        if (source == "auto") source = LanguageDetector.Detect(request.SourceText);
        var target = LanguageDetector.ResolveTargetLanguage(source, request.TargetLanguage);
        request = request with { SourceLanguage = source, TargetLanguage = target };
        _providers.TryGetValue(request.EngineId, out var provider);
        var online = provider?.IsOnline == true;
        var name = provider?.DisplayName ?? request.EngineId;
        TranslationResult Error(string message) =>
            new(request.EngineId, name, source, target, "", clock.Elapsed, !online, message);
        TranslationResult Save(TranslationResult result)
        {
            notify(() =>
            {
                try { history.Record(request.SourceText, result); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { log?.Invoke(error); }
            });
            return result;
        }

        token.ThrowIfCancellationRequested();
        if (online && !allowOnline()) return Error(OfflineMessage);
        if (string.IsNullOrWhiteSpace(request.SourceText)) return Error("请输入要翻译的文字。");
        if (provider == null) return Error("该翻译引擎不可用。");
        if (!provider.IsConfigured)
            return Error(online ? "请先在翻译设置中配置此引擎。" : "尚未安装离线翻译模型或推理引擎。");

        var translated = new StringBuilder();
        var parts = (request.EngineId == TranslationEngineIds.OnlineGoogle && online
            ? SplitGoogleQuery(request.SourceText)
            : Split(request.SourceText, online ? OnlineLimit : LocalLimit)).ToArray();
        var totalSegments = parts.Count(part => !string.IsNullOrWhiteSpace(part));
        var currentSegment = 0;
        foreach (var part in parts)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(part))
            {
                translated.Append(part);
                notify(() => onDelta?.Invoke(part));
                continue;
            }
            if (online && !allowOnline()) return Error(OfflineMessage);

            currentSegment++;
            if (totalSegments > 1 && onSegment != null)
            {
                var segmentIndex = currentSegment;
                notify(() => onSegment(segmentIndex, totalSegments));
            }

            var emitted = false;
            var result = await provider.TranslateAsync(request with { SourceText = part }, delta =>
            {
                if (delta.Length == 0) return;
                emitted = true;
                notify(() => onDelta?.Invoke(delta));
            }, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (result.ErrorMessage != null) return Error(result.ErrorMessage);
            if (string.IsNullOrWhiteSpace(result.TranslatedText)) return Error("引擎没有返回译文。");
            translated.Append(result.TranslatedText);
            if (!emitted) notify(() => onDelta?.Invoke(result.TranslatedText));
        }
        return Save(new(request.EngineId, name, source, target, translated.ToString(), clock.Elapsed, !online));
    }

    private static IEnumerable<string> Split(string text, int limit)
    {
        if (text.Length <= limit)
        {
            yield return text;
            yield break;
        }

        // 段落空行直接转发；过长段落优先在句末断开，并避免拆散 UTF-16 代理对。
        foreach (var paragraph in ParagraphBreak().Split(text))
        {
            var remaining = paragraph;
            while (remaining.Length > limit && !string.IsNullOrWhiteSpace(remaining))
            {
                var end = remaining.AsSpan(0, limit).LastIndexOfAny(".!?。！？；;\n");
                end = end >= 0 ? end + 1 : limit;
                if (char.IsHighSurrogate(remaining[end - 1])) end--;
                yield return remaining[..end];
                remaining = remaining[end..];
                var spaces = 0;
                while (spaces < remaining.Length && char.IsWhiteSpace(remaining[spaces])) spaces++;
                if (spaces != 0)
                {
                    yield return remaining[..spaces];
                    remaining = remaining[spaces..];
                }
            }
            if (remaining.Length > 0) yield return remaining;
        }
    }

    private static IEnumerable<string> SplitGoogleQuery(string text)
    {
        for (var start = 0; start < text.Length;)
        {
            var end = GetGoogleQueryEnd(text, start);
            yield return text[start..end];
            if (end == text.Length) yield break;

            // 请求之间的换行和空格直接拼回，批次内部的段落随原文一同发送。
            var next = end;
            while (next < text.Length && char.IsWhiteSpace(text[next])) next++;
            if (next > end) yield return text[end..next];
            start = next;
        }
    }

    private static int GetGoogleQueryEnd(string text, int start)
    {
        var end = start;
        var encodedLength = 0;
        // 与 EscapeDataString 的 UTF-8 百分号编码一致，保留原来 600 个常用汉字的预算。
        foreach (var rune in text.AsSpan(start).EnumerateRunes())
        {
            var unreserved = rune.IsAscii && (char.IsAsciiLetterOrDigit((char)rune.Value) || rune.Value is '-' or '_' or '.' or '~');
            encodedLength += unreserved ? 1 : 3 * rune.Utf8SequenceLength;
            if (encodedLength > GoogleEncodedQueryLimit) break;
            end += rune.Utf16SequenceLength;
        }
        if (end == text.Length) return end;

        var batch = text.AsSpan(start, end - start);
        var paragraphEnd = 0;
        foreach (var separator in ParagraphBreak().EnumerateMatches(batch))
            paragraphEnd = separator.Index;
        if (paragraphEnd > 0) return start + paragraphEnd;

        var sentenceEnd = batch.LastIndexOfAny(".!?。！？；;\n");
        return sentenceEnd >= 0 ? start + sentenceEnd + 1 : end;
    }

    [GeneratedRegex(@"(\r?\n[ \t]*\r?\n(?:[ \t]*\r?\n)*)", RegexOptions.CultureInvariant)]
    private static partial Regex ParagraphBreak();
}
