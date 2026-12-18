using System.Text;
using System.Text.RegularExpressions;

namespace QBox.Core.Notes;

public sealed record NoteExportResult(bool Success, string? Error, string? DocumentPath, string? AssetsDirectory, int CopiedAssets);

/// <summary>
/// 将速记卡片导出为标准 Markdown 文档，并把正文引用的本地图片复制到同名 .assets 目录。
/// </summary>
public static partial class NoteMarkdownExporter
{
    private const int MaxFileNameLength = 60;
    private static readonly char[] InvalidFileNameChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    [GeneratedRegex(@"!\[([^\]]*)\]\((assets/[A-Za-z0-9_\-./]+)\)")]
    private static partial Regex LocalImageRegex();

    [GeneratedRegex(@"^(#{1,6}\s+|>\s*|[-*+]\s+\[[ xX]\]\s+|[-*+]\s+|\d+\.\s+)")]
    private static partial Regex BlockPrefixRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    public static string BuildDefaultFileName(NoteCard card, DateTimeOffset now)
    {
        var title = ExtractTitle(card.Content);
        var stem = string.IsNullOrWhiteSpace(title) ? $"速记_{now:yyyyMMdd_HHmmss}" : title;
        return stem + ".md";
    }

    public static string? ExtractTitle(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return null;
        var lines = NoteMarkdownParser.NormalizeLineEndings(markdown).Split('\n');
        var inCode = false;
        foreach (var line in lines)
        {
            if (IsFenceLine(line))
            {
                inCode = !inCode;
                continue;
            }
            if (inCode) continue;
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed is "---" or "***" or "___") continue;
            if (trimmed.StartsWith("![", StringComparison.Ordinal) && trimmed.EndsWith(')')) continue;
            if (trimmed.StartsWith('|') && trimmed.Trim('|', '-', ':', ' ').Length == 0) continue;

            var text = BlockPrefixRegex().Replace(trimmed, "", 1);
            text = StripInlineFormatting(text);
            var stem = SanitizeFileNameStem(text);
            if (stem.Length > 0) return stem;
        }
        return null;
    }

    public static string SanitizeFileNameStem(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var builder = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsWhiteSpace(ch)) { builder.Append(' '); continue; }
            if (ch < 32) continue;
            builder.Append(Array.IndexOf(InvalidFileNameChars, ch) >= 0 ? ' ' : ch);
        }
        var text = WhitespaceRegex().Replace(builder.ToString(), " ").Trim();
        if (text.Length == 0) return "";
        var baseName = text.Split('.')[0].Trim();
        if (ReservedDeviceNames.Contains(baseName)) text = "_" + text;
        text = text.TrimEnd(' ', '.');
        if (text.Length > MaxFileNameLength) text = text[..MaxFileNameLength].TrimEnd(' ', '.');
        return text;
    }

    /// <summary>提取正文中位于代码块与行内代码之外的本地图片引用（按出现顺序去重）。</summary>
    public static string[] FindReferencedAssets(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown) || !markdown.Contains("assets/", StringComparison.Ordinal)) return [];
        var lines = NoteMarkdownParser.NormalizeLineEndings(markdown).Split('\n');
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inCode = false;
        foreach (var line in lines)
        {
            if (IsFenceLine(line)) { inCode = !inCode; continue; }
            if (inCode) continue;
            foreach (var segment in NonCodeSegments(line))
            {
                foreach (Match match in LocalImageRegex().Matches(segment))
                {
                    var relative = match.Groups[2].Value.Trim().Replace('\\', '/');
                    if (relative.Length > 7 && !relative.Contains("..", StringComparison.Ordinal) && seen.Add(relative))
                        result.Add(relative);
                }
            }
        }
        return [.. result];
    }

    /// <summary>将代码块与行内代码之外的 assets/ 图片链接改写为导出目录中的相对链接。</summary>
    public static string RewriteImageLinks(string? markdown, string assetsFolderName)
    {
        if (string.IsNullOrEmpty(markdown) || string.IsNullOrEmpty(assetsFolderName)) return markdown ?? "";
        var normalized = NoteMarkdownParser.NormalizeLineEndings(markdown);
        if (!normalized.Contains("assets/", StringComparison.Ordinal)) return normalized;
        var lines = normalized.Split('\n');
        var inCode = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (IsFenceLine(line)) { inCode = !inCode; continue; }
            if (inCode || !line.Contains("assets/", StringComparison.Ordinal)) continue;
            lines[i] = RewriteLine(line, assetsFolderName);
        }
        return string.Join('\n', lines);
    }

    public static NoteExportResult Export(NotesStore store, NoteCard card, string targetPath, bool overwrite = true)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(card);
        if (string.IsNullOrWhiteSpace(targetPath)) return Failure("导出路径不能为空。");
        var fullPath = Path.GetFullPath(targetPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return Failure("目标目录不存在。");
        if (store.IsCardStoragePath(fullPath))
            return Failure("不能覆盖速记原始卡片文件，请选择其他位置。");
        if (!overwrite && File.Exists(fullPath))
            return Failure("目标文件已存在。");

        var referenced = FindReferencedAssets(card.Content);
        var referencedSet = new HashSet<string>(referenced, StringComparer.OrdinalIgnoreCase);
        var legacy = new List<string>();
        foreach (var attachment in card.Attachments)
        {
            var normalized = attachment.Trim().Replace('\\', '/');
            if (normalized.Length == 0 || referencedSet.Contains(normalized)) continue;
            if (legacy.Contains(normalized, StringComparer.OrdinalIgnoreCase)) continue;
            legacy.Add(normalized);
        }
        var allAssets = new List<string>(referenced);
        allAssets.AddRange(legacy);

        var assetsRoot = Path.GetFullPath(store.AssetsDirectoryPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var sources = new List<(string Relative, string FullPath)>(allAssets.Count);
        foreach (var relative in allAssets)
        {
            if (!relative.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) || relative.Length <= 7 ||
                relative.Contains("..", StringComparison.Ordinal))
                return Failure($"附件路径无效：{relative}");
            string source;
            try { source = Path.GetFullPath(store.ResolveAttachmentPath(relative)); }
            catch (Exception error) when (error is InvalidDataException or ArgumentException or NotSupportedException)
            {
                return Failure($"附件路径无效：{relative}");
            }
            if (!source.StartsWith(assetsRoot, StringComparison.OrdinalIgnoreCase))
                return Failure($"附件路径无效：{relative}");
            if (!File.Exists(source))
                return Failure($"缺少附件：{relative}");
            sources.Add((relative, source));
        }

        var documentStem = Path.GetFileNameWithoutExtension(fullPath);
        if (string.IsNullOrWhiteSpace(documentStem)) documentStem = "速记";
        string? assetsFolder = null;
        string? assetsDirectory = null;
        string? temporaryDocument = null;
        var copied = 0;
        var assetsCreated = false;
        try
        {
            if (sources.Count > 0)
            {
                var baseName = documentStem + ".assets";
                assetsFolder = baseName;
                var suffix = 2;
                while (Directory.Exists(Path.Combine(directory, assetsFolder)) || File.Exists(Path.Combine(directory, assetsFolder)))
                    assetsFolder = $"{baseName}-{suffix++}";
                assetsDirectory = Path.Combine(directory, assetsFolder);
                Directory.CreateDirectory(assetsDirectory);
                assetsCreated = true;
                foreach (var (relative, source) in sources)
                {
                    var subPath = relative["assets/".Length..].Replace('/', Path.DirectorySeparatorChar);
                    var destination = Path.Combine(assetsDirectory, subPath);
                    var destinationFolder = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(destinationFolder)) Directory.CreateDirectory(destinationFolder);
                    var temporaryAsset = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.Copy(source, temporaryAsset, overwrite: true);
                        File.Move(temporaryAsset, destination, overwrite: true);
                    }
                    finally { if (File.Exists(temporaryAsset)) File.Delete(temporaryAsset); }
                    copied++;
                }
            }

            var body = RewriteImageLinks(card.Content, assetsFolder ?? "");
            if (legacy.Count > 0)
            {
                var builder = new StringBuilder(body);
                if (builder.Length > 0 && builder[^1] != '\n') builder.Append('\n');
                if (builder.Length > 0) builder.Append('\n');
                foreach (var relative in legacy)
                {
                    var link = (assetsFolder ?? "") + "/" + relative["assets/".Length..];
                    builder.Append("![](").Append(link).Append(")\n");
                }
                body = builder.ToString();
            }

            temporaryDocument = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporaryDocument, body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporaryDocument, fullPath, overwrite: true);
            temporaryDocument = null;
            return new NoteExportResult(true, null, fullPath, assetsDirectory, copied);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or InvalidDataException)
        {
            if (temporaryDocument != null)
            {
                try { if (File.Exists(temporaryDocument)) File.Delete(temporaryDocument); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
            if (assetsCreated && assetsDirectory != null)
            {
                try { if (Directory.Exists(assetsDirectory)) Directory.Delete(assetsDirectory, recursive: true); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
            return Failure("导出失败：" + error.Message);
        }
    }

    private static NoteExportResult Failure(string message) => new(false, message, null, null, 0);

    private static string RewriteLine(string line, string assetsFolder)
    {
        if (!line.Contains("assets/", StringComparison.Ordinal)) return line;
        var builder = new StringBuilder(line.Length + 16);
        var index = 0;
        while (index < line.Length)
        {
            if (line[index] == '`')
            {
                var run = 1;
                while (index + run < line.Length && line[index + run] == '`') run++;
                var close = FindClosingBackticks(line, index + run, run);
                if (close >= 0)
                {
                    builder.Append(line, index, close + run - index);
                    index = close + run;
                    continue;
                }
                builder.Append(line, index, run);
                index += run;
                continue;
            }
            if (line[index] == '!' && index + 1 < line.Length && line[index + 1] == '[')
            {
                var match = LocalImageRegex().Match(line, index);
                if (match.Success && match.Index == index)
                {
                    var relative = match.Groups[2].Value;
                    builder.Append("![").Append(match.Groups[1].Value).Append("](")
                        .Append(assetsFolder).Append('/').Append(relative["assets/".Length..]).Append(')');
                    index += match.Length;
                    continue;
                }
            }
            builder.Append(line[index]);
            index++;
        }
        return builder.ToString();
    }

    private static IEnumerable<string> NonCodeSegments(string line)
    {
        var start = 0;
        var index = 0;
        while (index < line.Length)
        {
            if (line[index] != '`') { index++; continue; }
            var run = 1;
            while (index + run < line.Length && line[index + run] == '`') run++;
            var close = FindClosingBackticks(line, index + run, run);
            if (close < 0) { index += run; continue; }
            if (index > start) yield return line[start..index];
            index = close + run;
            start = index;
        }
        if (start < line.Length) yield return line[start..];
    }

    private static int FindClosingBackticks(string line, int from, int run)
    {
        var index = from;
        while (index < line.Length)
        {
            if (line[index] != '`') { index++; continue; }
            var length = 1;
            while (index + length < line.Length && line[index + length] == '`') length++;
            if (length == run) return index;
            index += length;
        }
        return -1;
    }

    private static string StripInlineFormatting(string text)
    {
        // 先保留命名链接的文字部分，再移除常见行内标记。
        text = Regex.Replace(text, @"\[([^\]]+)\]\([^)]+\)", "$1");
        text = text.Replace("**", "", StringComparison.Ordinal)
            .Replace("__", "", StringComparison.Ordinal)
            .Replace("~~", "", StringComparison.Ordinal)
            .Replace("==", "", StringComparison.Ordinal)
            .Replace("<u>", "", StringComparison.OrdinalIgnoreCase)
            .Replace("</u>", "", StringComparison.OrdinalIgnoreCase)
            .Replace("`", "", StringComparison.Ordinal);
        return text.Trim();
    }

    private static bool IsFenceLine(string line) =>
        line.TrimStart().StartsWith("```", StringComparison.Ordinal);
}
