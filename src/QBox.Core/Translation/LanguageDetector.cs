using System.Text;
using System.Text.RegularExpressions;

namespace QBox.Core.Translation;

public static partial class LanguageDetector
{
    private static readonly (string Code, string Accents, HashSet<string> Words)[] Latin =
    [
        ("fr", "àâçéèêëîïôùûüÿœæ", Words("le la les des du une est sont avec dans pour nous vous bonjour français merci comment")),
        ("de", "äöüß", Words("der die das ist sind und ich wir sie nicht mit für auf einen guten danke hallo deutsch")),
        ("es", "ñáéíóúü¿¡", Words("el la los las una del que soy eres gracias hola buenos días español para como cómo")),
        ("en", "", Words("the is are and this that with for from you your have hello thank english good not"))
    ];

    public static string Detect(string text)
    {
        var han = 0;
        var kana = 0;
        var hangul = 0;
        var cyrillic = 0;
        var latin = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            switch (rune.Value)
            {
                case >= 0x3040 and <= 0x30FF or >= 0xFF66 and <= 0xFF9D: kana++; break;
                case >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F or >= 0xAC00 and <= 0xD7AF: hangul++; break;
                case >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x323AF: han++; break;
                case >= 0x0400 and <= 0x052F: cyrillic++; break;
                case >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= 0x00C0 and <= 0x024F: latin++; break;
            }
        }

        // 单个汉字/假名/谚文的信息量相当于约 3~4 个拉丁字母，加权避免中英混排技术文档被误判为英语。
        var japanese = kana == 0 ? 0 : (kana + han) * 3;
        var chinese = kana == 0 ? han * 3 : 0;
        var korean = hangul * 3;
        var maximum = Math.Max(latin, Math.Max(cyrillic, Math.Max(korean, Math.Max(japanese, chinese))));
        if (maximum == 0) return "en";
        if (japanese == maximum) return "ja";
        if (korean == maximum) return "ko";
        if (chinese == maximum) return "zh-Hans";
        if (cyrillic == maximum) return "ru";

        var lower = text.ToLowerInvariant();
        var words = LatinWords().Matches(lower).Select(match => match.Value).ToArray();
        var best = 0;
        var code = "en";
        foreach (var candidate in Latin)
        {
            var score = lower.Count(candidate.Accents.Contains) * 2 + words.Count(candidate.Words.Contains) * 3;
            if (score > best)
            {
                best = score;
                code = candidate.Code;
            }
            else if (score == best && candidate.Code == "en") code = "en";
        }
        return code;
    }

    public static string ResolveTargetLanguage(string detectedSource, string preferredTarget)
    {
        var target = TranslationLanguage.Get(preferredTarget).Code;
        if (target == "auto" || target.Equals(detectedSource, StringComparison.OrdinalIgnoreCase))
            return detectedSource.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase) ? "en" : "zh-Hans";
        return target;
    }

    public static bool IsSingleWordOrShortPhrase(string text)
    {
        var candidate = text.Trim(' ', '\t');
        return candidate.Length is > 0 and <= 40 && DictionaryPhrase().IsMatch(candidate);
    }

    public static string MergePdfLineBreaks(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var merged = new StringBuilder(text.Length);
        for (var index = 0; index < lines.Length; index++)
        {
            var current = lines[index].Trim();
            merged.Append(current);
            if (index == lines.Length - 1) break;
            var next = lines[index + 1].Trim();
            if (current.Length == 0 || next.Length == 0 || ListMarker().IsMatch(next)
                || ".?!。？！:：".Contains(current[^1]) || IsLikelyHeading(current) || IsLikelyHeading(next))
            {
                merged.Append('\n');
            }
            else if (current.Length >= 2 && current[^1] == '-' && char.IsAsciiLetter(current[^2])
                && char.IsAsciiLetterLower(next[0]))
            {
                merged.Length--;
            }
            else if ((char.IsAsciiLetterOrDigit(current[^1]) && char.IsAsciiLetterOrDigit(next[0]))
                || (",;)]".Contains(current[^1]) && IsLatinLetter(next[0])))
            {
                merged.Append(' ');
            }
        }
        return merged.ToString();
    }

    private static bool IsLatinLetter(char character) =>
        char.IsAsciiLetter(character) || (character is >= '\u00C0' and <= '\u024F' && char.IsLetter(character));

    private static bool IsLikelyHeading(string line) =>
        line.Length is >= 2 and <= 48 && line.Any(char.IsAsciiLetterUpper)
        && line.All(character => char.IsAsciiLetterUpper(character) || char.IsAsciiDigit(character) || character == ' ');

    private static HashSet<string> Words(string words) => new(words.Split(' '), StringComparer.Ordinal);

    [GeneratedRegex(@"\p{L}+", RegexOptions.CultureInvariant)]
    private static partial Regex LatinWords();

    [GeneratedRegex(@"\A[A-Za-z]+(?:['’-][A-Za-z]+)*(?:[ \t]+[A-Za-z]+(?:['’-][A-Za-z]+)*){0,2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex DictionaryPhrase();

    [GeneratedRegex(@"^(?:[-•]\s|\d+[.)]\s)", RegexOptions.CultureInvariant)]
    private static partial Regex ListMarker();
}
