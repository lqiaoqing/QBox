namespace QBox.Core.Translation;

public interface ITranslationProvider
{
    string EngineId { get; }
    string DisplayName { get; }
    bool IsOnline { get; }
    bool IsConfigured { get; }

    /// <summary>按生成顺序传递新增译文片段，完成时返回完整结果。</summary>
    Task<TranslationResult> TranslateAsync(
        TranslationRequest request, Action<string>? onDelta, CancellationToken cancellationToken);
}
