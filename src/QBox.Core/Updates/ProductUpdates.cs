using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QBox.Core.Updates;

/// <summary>更新说明中的单条摘要，标题与正文均为已清理的纯文本。</summary>
public sealed record ProductUpdateHighlight(string Title, string Description);

/// <summary>已校验的正式版本更新信息；安装包来源、长度与摘要均通过校验后才可下载。</summary>
public sealed record ProductUpdateInfo(
    Version Version,
    Uri DownloadUri,
    long Size,
    string Sha256,
    string? Title = null,
    string? PublishedAt = null,
    ProductUpdateHighlight[]? Highlights = null,
    Uri? ReleasePageUri = null)
{
    /// <summary>兼容旧调用与探针的四参数构造，附加说明字段保持为空。</summary>
    public ProductUpdateInfo(Version version, Uri downloadUri, long size, string sha256)
        : this(version, downloadUri, size, sha256, null, null, null, null)
    {
    }

    public ProductUpdateHighlight[] Notes => Highlights ?? [];
    public Uri ReleaseUri => ReleasePageUri ?? ProductUpdateReader.BuildReleasePageUri($"v{Version}");
}

/// <summary>
/// 更新清单与 GitHub Release API 的纯解析逻辑：保留旧版必需字段校验，
/// 并扩展可选的标题、发布日期与更新摘要；异常说明字段忽略，不影响合法安装包识别。
/// </summary>
public static class ProductUpdateReader
{
    public const string ReleaseDownloads = "https://github.com/lqiaoqing/QBox/releases/download/";
    public const string ReleaseTagPage = "https://github.com/lqiaoqing/QBox/releases/tag/";
    public const long MaxInstallerBytes = 100 * 1024 * 1024;
    public const int MaxHighlights = 6;
    public const int MaxHighlightTitleLength = 40;
    public const int MaxHighlightDescriptionLength = 160;
    public const int MaxTitleLength = 80;
    public const int MaxPublishedAtLength = 40;

    public static ProductUpdateInfo? ReadLatestManifest(JsonElement manifest)
    {
        if (manifest.ValueKind != JsonValueKind.Object ||
            !TryParseReleaseVersion(ReadString(manifest, "version"), out var version)) return null;

        var tagName = ReadString(manifest, "tag");
        if (string.IsNullOrEmpty(tagName)) tagName = $"v{version}";
        else if (!IsMatchingTag(tagName, version)) return null;

        var fileName = $"QBox-Setup-{version}-x64.exe";
        var declaredFile = ReadString(manifest, "file");
        if (!string.IsNullOrEmpty(declaredFile) && declaredFile != fileName) return null;

        if (!manifest.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number ||
            !size.TryGetInt64(out var bytes) || bytes is <= 0 or > MaxInstallerBytes) return null;
        if (!TryNormalizeSha256(ReadString(manifest, "sha256"), out var sha256)) return null;

        return new(version, new Uri($"{ReleaseDownloads}{tagName}/{fileName}"), bytes, sha256,
            NormalizeTitle(ReadString(manifest, "title")),
            NormalizePublishedAt(ReadString(manifest, "publishedAt")),
            ReadManifestHighlights(manifest),
            BuildReleasePageUri(tagName));
    }

    /// <summary>读取清单 highlights；逐条校验纯文本标题与正文长度，异常项忽略，最多保留六条。</summary>
    public static ProductUpdateHighlight[] ReadManifestHighlights(JsonElement manifest)
    {
        if (!manifest.TryGetProperty("highlights", out var array) || array.ValueKind != JsonValueKind.Array) return [];
        var result = new List<ProductUpdateHighlight>(MaxHighlights);
        foreach (var item in array.EnumerateArray())
        {
            if (result.Count >= MaxHighlights) break;
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!item.TryGetProperty("title", out var titleValue) || titleValue.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("description", out var descriptionValue) || descriptionValue.ValueKind != JsonValueKind.String)
                continue;
            var title = ReleaseNotesParser.NormalizePlainText(titleValue.GetString());
            var description = ReleaseNotesParser.NormalizePlainText(descriptionValue.GetString());
            if (title.Length == 0 || ReleaseNotesParser.TextLength(title) > MaxHighlightTitleLength ||
                ReleaseNotesParser.TextLength(description) > MaxHighlightDescriptionLength) continue;
            result.Add(new(title, description));
        }
        return [.. result];
    }

    public static ProductUpdateInfo? ReadPublishedUpdate(JsonElement release)
    {
        if (!TryReadPublishedRelease(release, out var version, out var tagName)) return null;
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;

        var fileName = $"QBox-Setup-{version}-x64.exe";
        var expectedUrl = $"{ReleaseDownloads}{tagName}/{fileName}";
        // 自动执行的安装包必须来自本仓库正式发布，且下载前已有可校验的长度和摘要。
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object || ReadString(asset, "name") != fileName ||
                ReadString(asset, "browser_download_url") != expectedUrl ||
                !asset.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt64(out var bytes) || bytes is <= 0 or > MaxInstallerBytes) continue;
            if (!TryNormalizeSha256(ReadString(asset, "digest"), out var sha256))
                continue;
            var notes = ReadPublishedReleaseNotes(release, version);
            return new(version, new Uri(expectedUrl), bytes, sha256, notes?.Title, null, notes?.Highlights,
                BuildReleasePageUri(tagName));
        }
        return null;
    }

    /// <summary>从 GitHub Release API 响应提取正文摘要，供静态清单缺失摘要时回退使用。</summary>
    public static (string? Title, ProductUpdateHighlight[] Highlights)? ReadPublishedReleaseNotes(JsonElement release,
        Version expectedVersion)
    {
        if (!TryReadPublishedRelease(release, out var version, out _) || version != expectedVersion) return null;
        var title = NormalizeTitle(ReadString(release, "name"));
        var body = ReadString(release, "body");
        var highlights = ReleaseNotesParser.Parse(body);
        if (title == null && highlights.Length == 0) return null;
        return (title, highlights);
    }

    public static Uri BuildReleasePageUri(string tagName)
    {
        if (string.IsNullOrWhiteSpace(tagName) || tagName.Length > 64 ||
            tagName.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_')))
            throw new ArgumentException("发布标签无效", nameof(tagName));
        return new Uri(ReleaseTagPage + tagName);
    }

    private static bool TryReadPublishedRelease(JsonElement release, out Version version, out string tagName)
    {
        version = null!;
        tagName = "";
        if (release.ValueKind != JsonValueKind.Object ||
            !release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String) return false;
        var rawTag = tag.GetString()!;
        if (!TryParseReleaseVersion(rawTag, out var parsed) || IsTrue(release, "draft") || IsTrue(release, "prerelease") ||
            !IsMatchingTag(rawTag, parsed)) return false;
        version = parsed;
        tagName = rawTag;
        return true;
    }

    private static bool TryParseReleaseVersion(string? raw, out Version version)
    {
        if (Version.TryParse(raw?.TrimStart('v', 'V'), out var parsed) &&
            parsed.Build >= 0 && parsed.Revision < 0)
        {
            version = parsed;
            return true;
        }
        version = null!;
        return false;
    }

    private static bool IsMatchingTag(string tagName, Version version) =>
        tagName == $"v{version}" || tagName == $"V{version}" || tagName == version.ToString();

    private static bool TryNormalizeSha256(string? raw, out string hex)
    {
        if (raw != null)
        {
            var value = raw.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? raw[7..] : raw;
            if (value.Length == 64 && value.All(Uri.IsHexDigit))
            {
                hex = value;
                return true;
            }
        }
        hex = "";
        return false;
    }

    private static string? NormalizeTitle(string? raw)
    {
        var value = ReleaseNotesParser.NormalizePlainText(raw);
        return value.Length == 0 || ReleaseNotesParser.TextLength(value) > MaxTitleLength ? null : value;
    }

    private static string? NormalizePublishedAt(string? raw)
    {
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > MaxPublishedAtLength ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _)) return null;
        return value;
    }

    private static bool IsTrue(JsonElement value, string key) =>
        value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.True;

    private static string? ReadString(JsonElement value, string key) =>
        value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}

/// <summary>将 GitHub Release 正文按标题分节提取为纯文本更新摘要，最多六条。</summary>
public static class ReleaseNotesParser
{
    private static readonly Regex MarkdownLink = new(@"!?\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex HtmlTag = new(@"<[^>]+>", RegexOptions.Compiled);

    public static int TextLength(string value) => new StringInfo(value).LengthInTextElements;

    public static string Truncate(string value, int maxTextElements)
    {
        if (maxTextElements <= 0) return "";
        var info = new StringInfo(value);
        return info.LengthInTextElements <= maxTextElements
            ? value
            : info.SubstringByTextElements(0, maxTextElements);
    }

    /// <summary>把任意文本归一为单行纯文本：控制字符与连续空白折叠为单个空格。</summary>
    public static string NormalizePlainText(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var builder = new StringBuilder(raw.Length);
        var pendingSpace = false;
        foreach (var character in raw)
        {
            if (char.IsWhiteSpace(character))
            {
                if (builder.Length > 0) pendingSpace = true;
                continue;
            }
            if (char.IsControl(character)) continue;
            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }
            builder.Append(character);
        }
        return builder.ToString();
    }

    public static ProductUpdateHighlight[] Parse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return [];
        var lines = body.ReplaceLineEndings("\n").Split('\n');
        var headings = new List<(int Index, int Level, string Title)>();
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].Trim();
            if (line.StartsWith('#'))
            {
                var level = 0;
                while (level < line.Length && line[level] == '#') level++;
                if (level is >= 1 and <= 6 && level < line.Length && char.IsWhiteSpace(line[level]))
                {
                    var title = StripInlineMarkdown(line[level..].Trim().TrimEnd('#'));
                    if (title.Length > 0) headings.Add((index, level, title));
                }
            }
        }
        // 存在二级及以下标题时忽略一级文档标题，按章节提取；没有标题时按列表/段落提取。
        var sections = headings.Where(item => headings.Any(other => other.Level >= 2) ? item.Level >= 2 : true).ToArray();
        if (sections.Length == 0) return ParsePlainList(lines);

        var result = new List<ProductUpdateHighlight>(ProductUpdateReader.MaxHighlights);
        for (var section = 0; section < sections.Length && result.Count < ProductUpdateReader.MaxHighlights; section++)
        {
            var (index, _, title) = sections[section];
            var end = section + 1 < sections.Length ? sections[section + 1].Index : lines.Length;
            var description = SectionDescription(lines, index + 1, end);
            Add(result, title, description);
        }
        return [.. result];
    }

    private static ProductUpdateHighlight[] ParsePlainList(string[] lines)
    {
        var result = new List<ProductUpdateHighlight>(ProductUpdateReader.MaxHighlights);
        foreach (var raw in lines)
        {
            if (result.Count >= ProductUpdateReader.MaxHighlights) break;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("```", StringComparison.Ordinal)) continue;
            line = StripBullet(line);
            var content = StripInlineMarkdown(line);
            if (content.Length == 0) continue;
            var split = SplitTitleAndDescription(content);
            if (split.HasValue) Add(result, split.Value.Title, split.Value.Description);
            else Add(result, content, "");
        }
        return [.. result];
    }

    private static string SectionDescription(string[] lines, int start, int end)
    {
        var builder = new StringBuilder();
        for (var index = start; index < end; index++)
        {
            var line = lines[index].Trim();
            if (line.Length == 0 || line.StartsWith("```", StringComparison.Ordinal)) continue;
            var isBullet = IsBullet(line);
            var content = StripInlineMarkdown(StripBullet(line));
            if (content.Length == 0) continue;
            if (isBullet && builder.Length > 0) break;
            if (builder.Length > 0) builder.Append(' ');
            builder.Append(content);
            if (isBullet) break;
            // 仅合并标题后的前两段正文，避免摘要过长或带入完整列表。
            if (TextLength(builder.ToString()) >= ProductUpdateReader.MaxHighlightDescriptionLength) break;
            if (index + 1 < end && lines[index + 1].Trim().Length == 0) break;
        }
        return Truncate(NormalizePlainText(builder.ToString()), ProductUpdateReader.MaxHighlightDescriptionLength);
    }

    private static void Add(List<ProductUpdateHighlight> result, string title, string description)
    {
        var normalizedTitle = Truncate(NormalizePlainText(title), ProductUpdateReader.MaxHighlightTitleLength);
        if (normalizedTitle.Length == 0) return;
        var normalizedDescription = Truncate(NormalizePlainText(description),
            ProductUpdateReader.MaxHighlightDescriptionLength);
        result.Add(new(normalizedTitle, normalizedDescription));
    }

    private static (string Title, string Description)? SplitTitleAndDescription(string content)
    {
        var index = content.IndexOfAny(['：', ':']);
        if (index <= 0 || index >= content.Length - 1) return null;
        var title = content[..index].Trim();
        var description = content[(index + 1)..].Trim();
        if (title.Length == 0 || description.Length == 0 ||
            TextLength(title) > ProductUpdateReader.MaxHighlightTitleLength) return null;
        return (title, description);
    }

    private static bool IsBullet(string line) => line.Length > 0 &&
        (line[0] is '-' or '*' or '+' or '•' || char.IsDigit(line[0])) && TryStripBullet(line, out _);

    private static string StripBullet(string line) => TryStripBullet(line, out var content) ? content : line;

    private static bool TryStripBullet(string line, out string content)
    {
        content = line;
        var trimmed = line.TrimStart();
        if (trimmed.Length == 0) return false;
        if (trimmed[0] is '-' or '*' or '+' or '•')
        {
            if (trimmed.Length > 1 && char.IsWhiteSpace(trimmed[1]))
            {
                content = trimmed[2..];
                return true;
            }
            return false;
        }
        var digits = 0;
        while (digits < trimmed.Length && char.IsAsciiDigit(trimmed[digits])) digits++;
        if (digits > 0 && digits + 1 < trimmed.Length && trimmed[digits] is '.' or ')' or '、' &&
            (trimmed[digits] is '、' || char.IsWhiteSpace(trimmed[digits + 1])))
        {
            content = trimmed[(digits + 1)..];
            return true;
        }
        return false;
    }

    private static string StripInlineMarkdown(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var text = MarkdownLink.Replace(value, "$1");
        text = HtmlTag.Replace(text, "");
        text = WebUtility.HtmlDecode(text);
        var builder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (character is '*' or '_' or '~' or '`') continue;
            builder.Append(character);
        }
        var normalized = NormalizePlainText(builder.ToString());
        // 去掉标题开头的 Emoji 与装饰符号，保留首个文字或数字起的内容。
        var start = 0;
        while (start < normalized.Length && !char.IsLetterOrDigit(normalized[start])) start++;
        return start < normalized.Length ? normalized[start..] : "";
    }
}

[Flags]
public enum UpdatePromptBlockers
{
    None = 0,
    Locked = 1,
    FullScreen = 2,
    Screenshot = 4,
    RadialMenu = 8,
    HotkeyCapture = 16,
    ModalOperation = 32
}

public readonly record struct UpdatePromptRect(int Left, int Top, int Right, int Bottom)
{
    public bool Covers(UpdatePromptRect monitor, int tolerance = 2) =>
        Left <= monitor.Left + tolerance && Top <= monitor.Top + tolerance &&
        Right >= monitor.Right - tolerance && Bottom >= monitor.Bottom - tolerance;
}

/// <summary>版本更新提醒策略：每个新版本自动提示一次，锁屏/全屏/忙碌期间延迟。</summary>
public static class UpdatePromptPolicy
{
    public static bool ShouldAutoPrompt(Version installed, Version latest, string? lastPromptedVersion) =>
        latest > installed && !string.Equals(lastPromptedVersion?.Trim(), latest.ToString(), StringComparison.Ordinal);

    public static bool IsBlocked(UpdatePromptBlockers blockers) => blockers != UpdatePromptBlockers.None;

    public static bool IsFullscreenWindow(UpdatePromptRect window, UpdatePromptRect monitor, string? className)
    {
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
        return window.Covers(monitor);
    }
}
