using QBox.Core.Translation;

namespace QBox.Desktop.Translation;

internal sealed class TranslationService : IDisposable
{
    private readonly LocalLlmTranslationProvider _local;

    internal TranslationService(string stateDirectory, Func<bool> allowOnline, Func<int> idleMinutes,
        Func<bool> isUiActive, Func<string> deepLKey, Func<OpenAiTranslationOptions> openAi, Action<Exception> log)
    {
        var directory = Path.Combine(stateDirectory, "translation");
        Installer = new(directory);
        _local = new(Installer, idleMinutes, isUiActive, log);
        Coordinator = new(
            [_local, new BingTranslationProvider(allowOnline), new GoogleTranslationProvider(allowOnline),
                new DeepLTranslationProvider(allowOnline, deepLKey), new OpenAiCompatibleTranslationProvider(allowOnline, openAi)],
            allowOnline, new TranslationHistoryStore(directory), log);
        _ = Task.Run(() =>
        {
            try
            {
                if (Installer.HasModel && Installer.HasCachedPackage(TranslationComponent.Model))
                    Installer.RemoveInstalledModelCache();
                Installer.RemoveLegacyDictionaryArtifacts();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { log(error); }
        });
    }

    internal TranslationModelInstaller Installer { get; }
    internal TranslationCoordinator Coordinator { get; }

    internal void NotifyUiVisibilityChanged() => _local.NotifyUiVisibilityChanged();

    internal Task ChangeRuntimeAsync(Func<CancellationToken, Task> action, CancellationToken token = default) =>
        _local.RunExclusiveAsync(action, stopServer: true, token);

    public void Dispose() => _local.Dispose();
}
