namespace QBox.Core.Translation;

public sealed record TranslationLanguage(string Code, string DisplayName, string PromptName)
{
    public static readonly TranslationLanguage Auto = new("auto", "自动检测", "Automatic");
    public static readonly TranslationLanguage ZhHans = new("zh-Hans", "简体中文", "Simplified Chinese");
    public static readonly TranslationLanguage En = new("en", "英语", "English");
    public static readonly TranslationLanguage Ja = new("ja", "日语", "Japanese");
    public static readonly TranslationLanguage Ko = new("ko", "韩语", "Korean");
    public static readonly TranslationLanguage Fr = new("fr", "法语", "French");
    public static readonly TranslationLanguage De = new("de", "德语", "German");
    public static readonly TranslationLanguage Es = new("es", "西班牙语", "Spanish");
    public static readonly TranslationLanguage Ru = new("ru", "俄语", "Russian");

    public static IReadOnlyList<TranslationLanguage> All { get; } =
        Array.AsReadOnly(new[] { Auto, ZhHans, En, Ja, Ko, Fr, De, Es, Ru });

    public static TranslationLanguage Get(string code) =>
        All.FirstOrDefault(language => language.Code.Equals(code, StringComparison.OrdinalIgnoreCase)) ?? Auto;
}

public static class TranslationEngineIds
{
    public const string OfflineDict = "offline-dict";
    public const string OfflineHyMt = "offline-hymt";
    public const string OnlineBing = "online-bing";
    public const string OnlineGoogle = "online-google";
    public const string OnlineDeepL = "online-deepl";
    public const string OnlineOpenAi = "online-openai";
}

public sealed record TranslationRequest(
    string SourceText, string SourceLanguage, string TargetLanguage, string EngineId, bool AllowDictionaryFastPath = true);

public sealed record DictionaryEntry(
    string Word, string Phonetic, string Translation, string Definition, string Pos, string Exchange, int Collins, bool Oxford, string Tag);

public sealed record TranslationResult(
    string EngineId, string EngineDisplayName, string DetectedSourceLanguage, string TargetLanguage,
    string TranslatedText, DictionaryEntry? Dictionary, TimeSpan Elapsed, bool IsFromOffline, string? ErrorMessage = null);

public sealed record TranslationHistoryEntry(
    string Id, string SourceText, string TranslatedText, string SourceLanguage, string TargetLanguage,
    string EngineId, DateTimeOffset CreatedAtUtc, bool IsFavorite);
