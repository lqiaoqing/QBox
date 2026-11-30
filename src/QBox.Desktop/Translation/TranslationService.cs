using QBox.Core.Translation;

namespace QBox.Desktop.Translation;

internal sealed class TranslationService : IDisposable
{
    private readonly LocalLlmTranslationProvider _local;

    internal TranslationService(string stateDirectory, Func<bool> allowOnline, Func<int> idleMinutes,
        Func<string> deepLKey, Func<OpenAiTranslationOptions> openAi, Action<Exception> log)
    {
        var directory = Path.Combine(stateDirectory, "translation");
        Installer = new(directory);
        _local = new(Installer, idleMinutes, log);
        Coordinator = new(
            [_local, new BingTranslationProvider(allowOnline), new GoogleTranslationProvider(allowOnline),
                new DeepLTranslationProvider(allowOnline, deepLKey), new OpenAiCompatibleTranslationProvider(allowOnline, openAi)],
            allowOnline, TryLookup, new TranslationHistoryStore(directory), log);
        if (Installer.HasModel && Installer.HasCachedPackage(TranslationComponent.Model))
        {
            _ = Task.Run(() =>
            {
                try { Installer.RemoveInstalledModelCache(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { log(error); }
            });
        }
    }

    internal TranslationModelInstaller Installer { get; }
    internal TranslationCoordinator Coordinator { get; }

    private DictionaryEntry? TryLookup(string word)
    {
        if (!Installer.HasDictionary) return null;
        using var index = new EcdictIndex(Installer.DictionaryPath);
        return index.TryLookup(word, out var entry) ? entry : null;
    }

    internal void WarmDictionary()
    {
        if (!Installer.HasDictionary) return;
        _ = Task.Run(() =>
        {
            try
            {
                // 把词典文件头、二分路径和短词判定的首次开销移到后台。
                _ = LanguageDetector.IsSingleWordOrShortPhrase("study");
                _ = TryLookup("study");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // 实际查词遇到同一错误时再按服务规则回退或提示。
            }
        });
    }

    internal Task ChangeRuntimeAsync(Func<CancellationToken, Task> action, CancellationToken token = default) =>
        _local.RunExclusiveAsync(action, stopServer: true, token);

    public void Dispose() => _local.Dispose();
}
