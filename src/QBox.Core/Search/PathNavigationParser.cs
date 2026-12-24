using System.Text.RegularExpressions;

namespace QBox.Core.Search;

/// <summary>
/// 路径导航解析结果：仅识别明确的绝对路径、引号路径、UNC 与环境变量路径，绝不干扰普通搜索或执行命令。
/// </summary>
public sealed record PathNavigationTarget(
    bool IsPathQuery,
    string RawPath,
    string ExpandedPath,
    string? DirectoryToList,
    string? FilterPrefix,
    int? LineNumber,
    int? ColumnNumber,
    bool ExistsAsDirectory,
    bool ExistsAsFile)
{
    public static readonly PathNavigationTarget NotPath = new(false, "", "", null, null, null, null, false, false);
}

public static partial class PathNavigationParser
{
    [GeneratedRegex(@"^(?<path>.+?):(?<line>\d+)(?::(?<col>\d+))?$")]
    private static partial Regex LineSuffixRegex();

    [GeneratedRegex(@"^[A-Za-z]:[\\/]")]
    private static partial Regex DriveRootRegex();

    [GeneratedRegex(@"^%[^%]+%[\\/]")]
    private static partial Regex EnvPrefixRegex();

    public static PathNavigationTarget TryParse(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return PathNavigationTarget.NotPath;
        var input = rawInput.Trim();

        // 处理带引号路径："D:\My Dir\file.c":1280 或 "D:\My Dir\sub"
        string rawPath;
        string trailingSuffix = "";
        if (input.StartsWith('"'))
        {
            var closeQuote = input.IndexOf('"', 1);
            if (closeQuote <= 1) return PathNavigationTarget.NotPath;
            rawPath = input[1..closeQuote];
            trailingSuffix = input[(closeQuote + 1)..].Trim();
        }
        else
        {
            rawPath = input;
        }

        int? line = null;
        int? col = null;
        if (trailingSuffix.Length > 0)
        {
            var suffixMatch = LineSuffixRegex().Match("x" + trailingSuffix);
            if (suffixMatch.Success && int.TryParse(suffixMatch.Groups["line"].Value, out var parsedLine) && parsedLine > 0)
            {
                line = parsedLine;
                if (suffixMatch.Groups["col"].Success && int.TryParse(suffixMatch.Groups["col"].Value, out var parsedCol) && parsedCol > 0)
                    col = parsedCol;
            }
            else
            {
                return PathNavigationTarget.NotPath;
            }
        }
        else if (rawPath.Length > 3)
        {
            // 仅在绝对路径末尾出现 :行号 或 :行号:列号 时解析（避开盘符冒号）。
            var tail = rawPath[2..];
            var match = LineSuffixRegex().Match(tail);
            if (match.Success && int.TryParse(match.Groups["line"].Value, out var parsedLine) && parsedLine > 0)
            {
                rawPath = rawPath[..2] + match.Groups["path"].Value;
                line = parsedLine;
                if (match.Groups["col"].Success && int.TryParse(match.Groups["col"].Value, out var parsedCol) && parsedCol > 0)
                    col = parsedCol;
            }
        }

        var isExplicit = DriveRootRegex().IsMatch(rawPath)
                         || rawPath.StartsWith(@"\\", StringComparison.Ordinal)
                         || EnvPrefixRegex().IsMatch(rawPath);
        if (!isExplicit) return PathNavigationTarget.NotPath;

        string expanded;
        try
        {
            expanded = Environment.ExpandEnvironmentVariables(rawPath).Replace('/', '\\');
        }
        catch (ArgumentException)
        {
            return PathNavigationTarget.NotPath;
        }

        // 避免把未展开且仍含 %VAR% 的输入当成已存在路径，但仍保持路径模式以便提示不存在。
        var existsFile = false;
        var existsDir = false;
        try
        {
            existsFile = File.Exists(expanded);
            existsDir = !existsFile && Directory.Exists(expanded);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }

        string? dirToList = null;
        string? filterPrefix = null;
        if (existsDir)
        {
            dirToList = expanded;
            filterPrefix = "";
        }
        else if (!existsFile)
        {
            var lastSep = expanded.LastIndexOf('\\');
            if (lastSep >= 2)
            {
                var parent = expanded[..(lastSep == 2 && expanded[1] == ':' ? 3 : lastSep)];
                filterPrefix = expanded[(lastSep + 1)..];
                try
                {
                    if (Directory.Exists(parent)) dirToList = parent;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                }
            }
        }

        return new PathNavigationTarget(
            IsPathQuery: true,
            RawPath: rawPath,
            ExpandedPath: expanded,
            DirectoryToList: dirToList,
            FilterPrefix: filterPrefix,
            LineNumber: existsDir ? null : line,
            ColumnNumber: existsDir ? null : col,
            ExistsAsDirectory: existsDir,
            ExistsAsFile: existsFile);
    }

    public static string? GetParentDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim().TrimEnd('\\', '/');
        if (trimmed.Length <= 2 || (trimmed.Length == 2 && trimmed[1] == ':')) return null;
        var parent = Path.GetDirectoryName(trimmed);
        if (string.IsNullOrEmpty(parent)) return null;
        return parent.EndsWith('\\') ? parent : parent + "\\";
    }
}
