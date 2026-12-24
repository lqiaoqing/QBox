using System.Security.Cryptography;
using System.Text;

namespace QBox.Core.Capture;

/// <summary>
/// 组合截图 OCR 原文、可选译文与防重指纹，支持英文断行整理同时保留代码换行。
/// </summary>
public static class OcrNoteComposer
{
    public static string Compose(
        string ocrText,
        string? translatedText = null,
        bool refoldEnglishLines = false,
        bool preserveCodeLines = true)
    {
        var body = (ocrText ?? "").Replace("\r\n", "\n").Trim();
        if (refoldEnglishLines && body.Length > 0)
            body = RefoldEnglishLines(body, preserveCodeLines);

        var translated = (translatedText ?? "").Replace("\r\n", "\n").Trim();
        if (translated.Length == 0) return body;
        if (body.Length == 0) return translated;
        return $"{body}\n\n### 译文\n{translated}";
    }

    public static string ComputeFingerprint(string content, byte[]? imageBytes)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(Encoding.UTF8.GetBytes(content ?? ""));
        hasher.AppendData([0]);
        if (imageBytes is { Length: > 0 })
            hasher.AppendData(imageBytes);
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private static string RefoldEnglishLines(string text, bool preserveCodeLines)
    {
        var lines = text.Split('\n');
        var result = new List<string>(lines.Length);
        var current = new StringBuilder();

        void Flush()
        {
            if (current.Length == 0) return;
            result.Add(current.ToString());
            current.Clear();
        }

        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                Flush();
                result.Add("");
                continue;
            }
            if (preserveCodeLines && LooksLikeCodeLine(raw))
            {
                Flush();
                result.Add(raw);
                continue;
            }
            if (current.Length == 0)
            {
                current.Append(trimmed);
            }
            else if (ShouldJoinAsciiWords(current.ToString(), trimmed))
            {
                current.Append(' ').Append(trimmed);
            }
            else
            {
                Flush();
                current.Append(trimmed);
            }
        }
        Flush();
        return string.Join("\n", result);
    }

    private static bool LooksLikeCodeLine(string line)
    {
        if (line.StartsWith("    ", StringComparison.Ordinal) || line.StartsWith('\t')) return true;
        var trimmed = line.Trim();
        return trimmed.EndsWith(';') || trimmed.EndsWith('{') || trimmed.EndsWith('}') ||
               trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("#include", StringComparison.Ordinal) ||
               trimmed.Contains("=>", StringComparison.Ordinal) || trimmed.Contains("==", StringComparison.Ordinal);
    }

    private static bool ShouldJoinAsciiWords(string prev, string next)
    {
        if (prev.Length == 0 || next.Length == 0) return false;
        var last = prev[^1];
        if (last is '.' or '!' or '?' or ':' or ';' or '。' or '！' or '？') return false;
        return char.IsAsciiLetterOrDigit(last) && char.IsAsciiLetterOrDigit(next[0]);
    }
}
