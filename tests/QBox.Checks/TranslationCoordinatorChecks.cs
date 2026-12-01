using QBox.Core.Search;
using QBox.Core.Translation;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static partial class TranslationChecks
{
    public static async Task RunCoordinatorAsync(CheckSuite checks)
    {
        await checks.RunAsync("翻译调度在纯离线模式阻止所有在线引擎", async () =>
        {
            var path = Directory.CreateTempSubdirectory("qbox-translation-").FullName;
            try
            {
                var providers = new[] { TranslationEngineIds.OnlineBing, TranslationEngineIds.OnlineDeepL,
                    TranslationEngineIds.OnlineGoogle, TranslationEngineIds.OnlineOpenAi }.Select(id =>
                    new Probe(id, true, (_, _, _) => throw new InvalidOperationException("不应调用网络"))).ToArray();
                using var gate = new LatestQueryGate();
                var coordinator = new TranslationCoordinator(providers, () => false, new(path));
                foreach (var provider in providers)
                {
                    var result = await coordinator.TranslateAsync(gate, Request("a sentence", provider.EngineId));
                    True(result.ErrorMessage?.Contains("纯离线", StringComparison.Ordinal) == true);
                }
                Equal(0, coordinator.History.Query().Count);
            }
            finally { Directory.Delete(path, recursive: true); }
        });
        await checks.RunAsync("工作台并发对照，长文顺序分段并保留空行", async () =>
        {
            var path = Directory.CreateTempSubdirectory("qbox-translation-").FullName;
            try
            {
                var counts = new List<int>();
                var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var first = new Probe("first", false, async (request, delta, token) =>
                {
                    counts.Add(request.SourceText.Length);
                    await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
                    delta?.Invoke("译");
                    delta?.Invoke("文");
                    return Success(request, "译文");
                });
                var second = new Probe("second", true, (request, _, _) =>
                {
                    secondStarted.TrySetResult();
                    return Task.FromResult(Success(request, "副"));
                });
                var coordinator = new TranslationCoordinator([first, second], () => true, new(path));
                using var gate = new LatestQueryGate();
                var raw = new string('a', 710) + "." + new string('b', 130) + "\r\n\r\n" + "last";
                var output = "";
                var segments = new List<(int Current, int Total)>();
                var results = await coordinator.TranslateCompareAsync(gate, Request(raw, "first"), "second", part => output += part);
                True(counts.SequenceEqual([711, 130, 4]));
                Equal("译文译文\r\n\r\n译文", results[0].TranslatedText);
                Equal(output, results[0].TranslatedText);
                Equal("副", results[1].TranslatedText);
                Equal(2, coordinator.History.Query().Count);
                _ = await coordinator.TranslateAsync(gate, Request(raw, "first"), null, default, (c, t) => segments.Add((c, t)));
                True(segments.SequenceEqual([(1, 3), (2, 3), (3, 3)]));
            }
            finally { Directory.Delete(path, recursive: true); }
        });
        await checks.RunAsync("Google 合并英文短段并按网址编码长度拆分长文", async () =>
        {
            var path = Directory.CreateTempSubdirectory("qbox-translation-").FullName;
            try
            {
                var requests = new List<string>();
                var provider = new Probe(TranslationEngineIds.OnlineGoogle, true, (request, _, _) =>
                {
                    requests.Add(request.SourceText);
                    return Task.FromResult(Success(request, request.SourceText));
                });
                var coordinator = new TranslationCoordinator([provider], () => true, new(path));
                using var gate = new LatestQueryGate();
                var paragraphs = string.Join("\r\n\r\n", Enumerable.Repeat(new string('a', 90), 8));
                var result = await coordinator.TranslateAsync(gate, Request(paragraphs, provider.EngineId));
                True(requests.SequenceEqual([paragraphs]));
                Equal(paragraphs, result.TranslatedText);

                requests.Clear();
                var longText = new string('中', 400) + "\r\n\r\n" + new string('文', 400);
                result = await coordinator.TranslateAsync(gate, Request(longText, provider.EngineId));
                True(requests.SequenceEqual([new string('中', 400), new string('文', 400)]));
                Equal(longText, result.TranslatedText);

                requests.Clear();
                var emojiAtLimit = new string('中', 599) + "😀后";
                result = await coordinator.TranslateAsync(gate, Request(emojiAtLimit, provider.EngineId));
                True(requests.SequenceEqual([new string('中', 599), "😀后"]));
                True(requests.All(text => Uri.EscapeDataString(text).Length <= 5400));
                Equal(emojiAtLimit, result.TranslatedText);
            }
            finally { Directory.Delete(path, recursive: true); }
        });
        await checks.RunAsync("连续翻译取消旧请求 并忽略迟到的流式结果", async () =>
        {
            var path = Directory.CreateTempSubdirectory("qbox-translation-").FullName;
            try
            {
                var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var oldRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var sawCancellation = false;
                var provider = new Probe("local", false, async (request, delta, token) =>
                {
                    if (request.SourceText == "old")
                    {
                        oldStarted.SetResult();
                        await oldRelease.Task.WaitAsync(TimeSpan.FromSeconds(3));
                        sawCancellation = token.IsCancellationRequested;
                        delta?.Invoke("旧译文");
                    }
                    return Success(request, "完成");
                });
                var coordinator = new TranslationCoordinator([provider], () => false, new(path));
                using var gate = new LatestQueryGate();
                var stale = "";
                var old = coordinator.TranslateAsync(gate, Request("old", "local"), text => stale += text);
                await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                var current = await coordinator.TranslateAsync(gate, Request("new", "local"));
                oldRelease.SetResult();
                try { await old; throw new InvalidOperationException("旧请求应取消"); }
                catch (OperationCanceledException) { }
                True(sawCancellation);
                Equal("", stale);
                Equal("完成", current.TranslatedText);
                Equal("new", coordinator.History.Query().Single().SourceText);
            }
            finally { Directory.Delete(path, recursive: true); }
        });
        await checks.RunAsync("离线与在线引擎按选定方向独立执行", async () =>
        {
            var path = Directory.CreateTempSubdirectory("qbox-translation-").FullName;
            try
            {
                var offline = new Probe("local", false, (request, _, _) => Task.FromResult(Success(request, "离线译文")));
                var online = new Probe("online", true, (request, _, _) => Task.FromResult(Success(request, "在线译文")));
                var coordinator = new TranslationCoordinator([offline, online], () => true, new(path));
                using var gate = new LatestQueryGate();
                Equal("离线译文", (await coordinator.TranslateAsync(gate, Request("test", "local"))).TranslatedText);
                Equal("在线译文", (await coordinator.TranslateAsync(gate, Request("test", "online"))).TranslatedText);
                var spanish = Request("test", "local") with { TargetLanguage = "es" };
                Equal("离线译文", (await coordinator.TranslateAsync(gate, spanish)).TranslatedText);
            }
            finally { Directory.Delete(path, recursive: true); }
        });
    }

    private static TranslationRequest Request(string text, string engine) => new(text, "en", "auto", engine);
    private static TranslationResult Success(TranslationRequest request, string text) =>
        new(request.EngineId, request.EngineId, request.SourceLanguage, request.TargetLanguage, text, TimeSpan.Zero, true);

    private sealed class Probe(string id, bool online,
        Func<TranslationRequest, Action<string>?, CancellationToken, Task<TranslationResult>> translate) : ITranslationProvider
    {
        public string EngineId => id;
        public string DisplayName => id;
        public bool IsOnline => online;
        public bool IsConfigured => true;
        public Task<TranslationResult> TranslateAsync(TranslationRequest request, Action<string>? onDelta, CancellationToken cancellationToken) =>
            translate(request, onDelta, cancellationToken);
    }
}
