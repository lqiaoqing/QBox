using System.Text.RegularExpressions;

namespace QBox.Core.Translation;

public static partial class NamingConverter
{
    public static IReadOnlyDictionary<string, string> ConvertAll(string englishText, bool keepArticles = false)
    {
        var values = new Dictionary<string, string>();
        var trimmed = englishText?.Trim() ?? "";
        if (trimmed.Length == 0 || !EnglishText().IsMatch(trimmed)) return values;
        var matches = EnglishWord().Matches(trimmed);
        if (matches.Count is < 1 or > 8) return values;
        var words = matches.Select(match => match.Value.ToLowerInvariant())
            .Where(word => keepArticles || word is not ("a" or "an" or "the")).ToArray();
        if (words.Length == 0) return values;

        values["camelCase"] = words[0] + string.Concat(words.Skip(1).Select(TitleCase));
        values["PascalCase"] = string.Concat(words.Select(TitleCase));
        values["snake_case"] = string.Join('_', words);
        values["kebab-case"] = string.Join('-', words);
        values["SCREAMING_SNAKE_CASE"] = values["snake_case"].ToUpperInvariant();
        return values;
    }

    private static string TitleCase(string word) => char.ToUpperInvariant(word[0]) + word[1..];

    [GeneratedRegex(@"\A[ -~‘’“”\t]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex EnglishText();

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9]*", RegexOptions.CultureInvariant)]
    private static partial Regex EnglishWord();
}
