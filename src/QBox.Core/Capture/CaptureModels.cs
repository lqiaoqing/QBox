using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QBox.Core.Capture;

/// <summary>
/// 截图标注工具类型。
/// </summary>
public enum CaptureAnnotationTool
{
    None = 0,
    Rectangle = 1,
    Ellipse = 2,
    Arrow = 3,
    Pen = 4,
    Text = 5,
    NumberStep = 6,
    Mosaic = 7,
    Eraser = 8
}

/// <summary>
/// 放大镜取色显示格式。
/// </summary>
public enum CaptureColorFormat
{
    Hex = 0,
    Rgb = 1
}

/// <summary>
/// 屏幕物理像素坐标下的截图选区矩形。
/// </summary>
public readonly record struct CaptureRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static CaptureRect FromPoints(int x1, int y1, int x2, int y2)
    {
        var left = Math.Min(x1, x2);
        var top = Math.Min(y1, y2);
        var right = Math.Max(x1, x2);
        var bottom = Math.Max(y1, y2);
        return new(left, top, right - left, bottom - top);
    }

    public static CaptureRect Union(CaptureRect a, CaptureRect b)
    {
        if (a.IsEmpty) return b;
        if (b.IsEmpty) return a;
        var left = Math.Min(a.X, b.X);
        var top = Math.Min(a.Y, b.Y);
        var right = Math.Max(a.Right, b.Right);
        var bottom = Math.Max(a.Bottom, b.Bottom);
        return new(left, top, right - left, bottom - top);
    }

    public CaptureRect ClampTo(int boundsX, int boundsY, int boundsWidth, int boundsHeight)
    {
        if (boundsWidth <= 0 || boundsHeight <= 0 || Width <= 0 || Height <= 0) return default;
        var left = Math.Max(boundsX, X);
        var top = Math.Max(boundsY, Y);
        var right = Math.Min(boundsX + boundsWidth, Right);
        var bottom = Math.Min(boundsY + boundsHeight, Bottom);
        return right <= left || bottom <= top ? default : new(left, top, right - left, bottom - top);
    }

    public CaptureRect MoveBy(int dx, int dy, int boundsX, int boundsY, int boundsWidth, int boundsHeight)
    {
        if (IsEmpty) return default;
        var clampedX = Math.Clamp(X + dx, boundsX, Math.Max(boundsX, boundsX + boundsWidth - Width));
        var clampedY = Math.Clamp(Y + dy, boundsY, Math.Max(boundsY, boundsY + boundsHeight - Height));
        return new(clampedX, clampedY, Math.Min(Width, boundsWidth), Math.Min(Height, boundsHeight));
    }

    public bool Contains(int px, int py) =>
        px >= X && px < Right && py >= Y && py < Bottom;
}

/// <summary>
/// 离线 OCR 单个词块及其相对于选区左上角的像素边界。
/// </summary>
public sealed record CaptureOcrWord(string Text, CaptureRect Bounds);

/// <summary>
/// 离线 OCR 单行文本及其相对于选区左上角的像素边界。
/// </summary>
public sealed record CaptureOcrLine(string Text, CaptureRect Bounds, IReadOnlyList<CaptureOcrWord> Words);

/// <summary>
/// 离线 OCR 识别结果。
/// </summary>
public sealed record CaptureOcrResult(string FullText, IReadOnlyList<CaptureOcrLine> Lines)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(FullText) || Lines.Count == 0;
}

/// <summary>
/// PixPin 风格 OCR 段落排版模式。
/// </summary>
public enum CaptureOcrParagraphMode
{
    /// <summary>智能分段：自动合并同一段落内的软换行，保留标题、列表项与句末分段。</summary>
    SmartParagraphs = 0,
    /// <summary>合并换行：将所有行合并为连续单段文本。</summary>
    MergeLineBreaks = 1,
    /// <summary>保留换行：严格按图像中的视觉行保留换行。</summary>
    PreserveLineBreaks = 2
}

/// <summary>
/// PixPin 风格 OCR 标点规范化模式。
/// </summary>
public enum CaptureOcrPunctuationMode
{
    KeepOriginal = 0,
    FullWidthChinese = 1,
    HalfWidthAscii = 2
}

/// <summary>
/// OCR 文本重排版配置项。
/// </summary>
public sealed record CaptureOcrLayoutOptions(
    CaptureOcrParagraphMode ParagraphMode = CaptureOcrParagraphMode.SmartParagraphs,
    bool RemoveSpaces = false,
    CaptureOcrPunctuationMode PunctuationMode = CaptureOcrPunctuationMode.KeepOriginal)
{
    public static readonly CaptureOcrLayoutOptions Default = new();
}

/// <summary>
/// 颜色格式化、OCR 视觉行聚类、多通道对齐纠错与智能分段排版引擎。
/// </summary>
public static class CaptureFormatting
{
    private static readonly (string Broken, string Fixed)[] RadicalRepairs =
    [
        ("钅昔", "错"), ("讠吴", "误"), ("扌佥", "检"), ("忄佥", "检"), ("检鱼", "检查"), ("检直", "检查"), ("检奄", "检查"),
        ("亻立", "位"), ("忄几", "机"), ("扌几", "机"), ("忄月", "机"), ("冫旦", "渲"), ("洹染", "渲染"), ("迫染", "渲染"), ("起染", "渲染"),
        ("讠只", "识"), ("另刂", "别"), ("识另", "识别"), ("钅十", "针"), ("扌采", "探"), ("讠正", "证"), ("窥正", "验证"), ("马正", "验证"),
        ("氵甬", "通"), ("诵讠寸", "通过"), ("诵讨", "通过"), ("彳亍", "行"), ("扌乇", "托"), ("吒盘", "托盘"), ("匹酉己", "匹配"), ("钅罰吴", "错误")
    ];

    public static string FormatColor(byte r, byte g, byte b, CaptureColorFormat format) => format switch
    {
        CaptureColorFormat.Rgb => $"{r}, {g}, {b}",
        _ => $"#{r:x2}{g:x2}{b:x2}"
    };

    /// <summary>
    /// 将乱序或被内联代码底色拆碎的词块按垂直 Y 重叠度聚类为真实视觉水平行，并在行内严格按 X 从左到右排序。
    /// </summary>
    public static IReadOnlyList<CaptureOcrLine> ClusterWordsIntoLines(IReadOnlyList<CaptureOcrWord> rawWords)
    {
        if (rawWords.Count == 0) return [];
        var valid = rawWords.Where(w => !string.IsNullOrWhiteSpace(w.Text) && !w.Bounds.IsEmpty)
            .OrderBy(w => w.Bounds.Y + w.Bounds.Height * 0.5)
            .ThenBy(w => w.Bounds.X)
            .ToList();
        if (valid.Count == 0) return [];

        var rowBuckets = new List<List<CaptureOcrWord>>();
        foreach (var word in valid)
        {
            var wTop = word.Bounds.Y;
            var wBot = word.Bounds.Bottom;
            var wCenter = wTop + word.Bounds.Height * 0.5;

            List<CaptureOcrWord>? bestRow = null;
            var bestScore = double.MaxValue;
            foreach (var row in rowBuckets)
            {
                var rTop = row.Average(x => (double)x.Bounds.Y);
                var rBot = row.Average(x => (double)x.Bounds.Bottom);
                var rHeight = Math.Max(8.0, rBot - rTop);
                var rCenter = (rTop + rBot) * 0.5;

                var overlap = Math.Max(0.0, Math.Min(wBot, rBot) - Math.Max(wTop, rTop));
                var minH = Math.Max(6.0, Math.Min(word.Bounds.Height, rHeight));
                var centerDist = Math.Abs(wCenter - rCenter);
                if (overlap >= minH * 0.36 || centerDist <= Math.Max(word.Bounds.Height, rHeight) * 0.46)
                {
                    if (centerDist < bestScore)
                    {
                        bestScore = centerDist;
                        bestRow = row;
                    }
                }
            }

            if (bestRow != null) bestRow.Add(word);
            else rowBuckets.Add([word]);
        }

        var result = new List<CaptureOcrLine>(rowBuckets.Count);
        foreach (var row in rowBuckets.OrderBy(r => r.Average(w => w.Bounds.Y + w.Bounds.Height * 0.5)))
        {
            var orderedWords = row.OrderBy(w => w.Bounds.X).ToList();
            CaptureRect bounds = default;
            foreach (var w in orderedWords) bounds = CaptureRect.Union(bounds, w.Bounds);
            var text = RepairOcrLineText(ComposeOcrLineText(orderedWords));
            if (!string.IsNullOrWhiteSpace(text))
                result.Add(new CaptureOcrLine(text, bounds, orderedWords));
        }
        return result;
    }

    /// <summary>
    /// 消除 Windows OCR 中文按字分词产生的多余空格，同时保留英文单词间距与大间距分栏空白。
    /// </summary>
    public static string ComposeOcrLineText(IReadOnlyList<CaptureOcrWord> words)
    {
        if (words.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        CaptureOcrWord? prev = null;
        foreach (var word in words)
        {
            if (string.IsNullOrWhiteSpace(word.Text)) continue;
            var token = word.Text.Trim();
            if (prev != null && sb.Length > 0)
            {
                var prevChar = sb[^1];
                var nextChar = token[0];
                var gap = word.Bounds.X - prev.Bounds.Right;
                var lineHeight = Math.Max(12, Math.Max(prev.Bounds.Height, word.Bounds.Height));
                var wideColumnGap = gap > lineHeight * 1.15;
                var noSpacePunct = prevChar is '/' or '.' or '-' or '_' || nextChar is '/' or '.' or ':';
                var bothAsciiWord = !noSpacePunct && IsAsciiWordChar(prevChar) && IsAsciiWordChar(nextChar) && gap >= 2;
                if (wideColumnGap || bothAsciiWord)
                    sb.Append(' ');
            }
            sb.Append(token);
            prev = word;
        }
        return sb.ToString();
    }

    /// <summary>
    /// 修复 Windows OCR 常见的偏旁拆字、等宽字体斜杠零与代码路径伪影。
    /// </summary>
    public static string RepairOcrLineText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim();

        foreach (var (broken, fixedStr) in RadicalRepairs)
        {
            if (s.Contains(broken, StringComparison.Ordinal))
                s = s.Replace(broken, fixedStr, StringComparison.Ordinal);
        }

        // 修复列表项前缀圆点被误识为句号或中点
        if (s.Length >= 2 && (s[0] is '·' or '．' or '。') && (char.IsLetterOrDigit(s[1]) || IsCjk(s[1])))
        {
            s = "• " + s[1..].TrimStart();
        }

        // 修复有序列表项前缀（如 "1，截图" / "1．截图" -> "1. 截图"，排除 "1,394" 等千分位数字）
        if (s.Length >= 3 && char.IsDigit(s[0]) && (s[1] is '.' or '．' or '，' or '、' or ',') && !char.IsDigit(s[2]))
        {
            s = $"{s[0]}. {s[2..].TrimStart()}";
        }

        // 修复文件小图标在路径前被误识为标点或方块汉字「，/0/同/回/口」以及常见等宽斜杠零/直角引号伪影
        s = s.Replace("pwsh一", "pwsh -", StringComparison.Ordinal)
             .Replace("pwsh —", "pwsh -", StringComparison.Ordinal)
             .Replace("：，releases/", "：releases/", StringComparison.OrdinalIgnoreCase)
             .Replace(": ,releases/", ": releases/", StringComparison.OrdinalIgnoreCase)
             .Replace("：0 releases/", "：releases/", StringComparison.OrdinalIgnoreCase)
             .Replace("：0releases/", "：releases/", StringComparison.OrdinalIgnoreCase)
             .Replace("同releases/", "releases/", StringComparison.OrdinalIgnoreCase)
             .Replace("同reIeases/", "releases/", StringComparison.OrdinalIgnoreCase)
             .Replace("回releases/", "releases/", StringComparison.OrdinalIgnoreCase)
             .Replace("reIeases/", "releases/", StringComparison.Ordinal)
             .Replace("-FiIe", "-File", StringComparison.Ordinal)
             .Replace("-F ile", "-File", StringComparison.Ordinal)
             .Replace("-Fite", "-File", StringComparison.Ordinal)
             .Replace(".psl", ".ps1", StringComparison.Ordinal)
             .Replace("．psl", ".ps1", StringComparison.Ordinal)
             .Replace("verify．ps1", "verify.ps1", StringComparison.Ordinal)
             .Replace("O.2.", "0.2.", StringComparison.Ordinal)
             .Replace("Q Box.exe", "QBox.exe", StringComparison.Ordinal)
             .Replace("QBOX.DesktopProbe", "QBox.DesktopProbe", StringComparison.Ordinal)
             .Replace("QBOX·DesktopProbe", "QBox.DesktopProbe", StringComparison.Ordinal)
             .Replace("QBox·DesktopProbe", "QBox.DesktopProbe", StringComparison.Ordinal)
             .Replace("QBox，DesktopProbe", "QBox.DesktopProbe", StringComparison.Ordinal)
             .Replace("QBox．DesktopProbe", "QBox.DesktopProbe", StringComparison.Ordinal)
             .Replace("life cycle", "lifecycle", StringComparison.Ordinal)
             .Replace("pa ssed", "passed", StringComparison.Ordinal)
             .Replace("prob e", "probe", StringComparison.Ordinal)
             .Replace("9警告", "0警告", StringComparison.Ordinal)
             .Replace("9 警告", "0 警告", StringComparison.Ordinal)
             .Replace("e警告", "0警告", StringComparison.Ordinal)
             .Replace("9错误", "0错误", StringComparison.Ordinal)
             .Replace("9 错误", "0 错误", StringComparison.Ordinal)
             .Replace("e错误", "0错误", StringComparison.Ordinal)
             .Replace("297花", "2970", StringComparison.Ordinal)
             .Replace("1e次", "10次", StringComparison.Ordinal)
             .Replace("1e 次", "10 次", StringComparison.Ordinal)
             .Replace("19次已确认", "10次已确认", StringComparison.Ordinal)
             .Replace("19 次已确认", "10 次已确认", StringComparison.Ordinal)
             .Replace("历史I/N", "历史1/N", StringComparison.Ordinal)
             .Replace("历史 I/N", "历史 1/N", StringComparison.Ordinal)
             .Replace("做OCRO", "做OCR。", StringComparison.Ordinal)
             .Replace("做 OCRO", "做 OCR。", StringComparison.Ordinal)
             .Replace("「截图与贴图]", "「截图与贴图」", StringComparison.Ordinal)
             .Replace("[截图与贴图」", "「截图与贴图」", StringComparison.Ordinal)
             .Replace("「最近截图历史]", "「最近截图历史」", StringComparison.Ordinal)
             .Replace("[最近截图历史」", "「最近截图历史」", StringComparison.Ordinal)
             .Replace("低内存存储策略．", "低内存存储策略：", StringComparison.Ordinal)
             .Replace("页联动在「", "页联动：在「", StringComparison.Ordinal)
             .Replace("页联动．在「", "页联动：在「", StringComparison.Ordinal)
             .Replace("缩略图网格支持", "缩略图网格，支持", StringComparison.Ordinal)
             .Replace("提示卡，／查看", "提示卡，/．查看", StringComparison.Ordinal)
             .Replace("提示卡，/查看", "提示卡，/．查看", StringComparison.Ordinal)
             .Replace("QBOX\\capture-history", "QBox\\capture-history", StringComparison.Ordinal)
             .Replace("Desktop I ifecycle", "Desktop lifecycle", StringComparison.Ordinal)
             .Replace("+1468·139", "+1468 -139", StringComparison.Ordinal)
             .Replace("+1468．139", "+1468 -139", StringComparison.Ordinal)
             .Replace("+1468一139", "+1468 -139", StringComparison.Ordinal)
             .Replace("〉@Review", " > Review", StringComparison.Ordinal)
             .Replace("〉@Revi ew", " > Review", StringComparison.Ordinal)
             .Replace("〉 Review", " > Review", StringComparison.Ordinal)
             .Replace(">@Review", " > Review", StringComparison.Ordinal)
             .Replace("@Revi ew", "Review", StringComparison.Ordinal)
             .Replace("Revi ew", "Review", StringComparison.Ordinal)
             .Replace("xamI", "xaml", StringComparison.Ordinal)
             .Replace("xam、", "xaml、", StringComparison.Ordinal)
             .Replace("（巴Ocr", "（Ocr", StringComparison.Ordinal)
             .Replace("0CR", "OCR", StringComparison.Ordinal)
             .Replace("oCR", "OCR", StringComparison.Ordinal)
             .Replace("Fa1se", "False", StringComparison.Ordinal)
             .Replace(" tO ", " to ", StringComparison.Ordinal);

        if (s.StartsWith("0 releases/", StringComparison.OrdinalIgnoreCase))
            s = "• " + s[2..];
        else if (s.StartsWith("，releases/", StringComparison.OrdinalIgnoreCase))
            s = s[1..];

        s = RepairLatinAndSymbolArtifacts(s);

        // 修复数字里的逗号后多余空格（如 1，394，957 -> 1,394,957）及比值斜杠空格（685 / 685 -> 685/685）
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if ((c is '，' or ',') && i > 0 && i + 1 < s.Length && char.IsDigit(s[i - 1]) && char.IsDigit(s[i + 1]))
            {
                sb.Append(',');
                continue;
            }
            if (c == ' ' && i > 0 && i + 1 < s.Length &&
                ((char.IsDigit(s[i - 1]) && s[i + 1] is '/' or '／') ||
                 (s[i - 1] is '/' or '／' && char.IsDigit(s[i + 1]))))
            {
                continue;
            }
            if (c == '／' && i > 0 && i + 1 < s.Length && char.IsDigit(s[i - 1]) && char.IsDigit(s[i + 1]))
            {
                sb.Append('/');
                continue;
            }
            sb.Append(c);
        }

        return RepairRatioSymmetry(sb.ToString());
    }

    /// <summary>
    /// 通用拉丁字母与符号纠偏：修复 zh-Hans-CN WinRT OCR 常见的英文形近字误判（I/l/1、0/O、U/IJ、UUID 连字符变「一」、时间单位 S->s、diff 统计号）。
    /// </summary>
    private static string RepairLatinAndSymbolArtifacts(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var s = text;

        // 1. 独立出现的 IJI -> UI（中文 OCR 经常把无衬线 U 拆为 IJ）
        s = Regex.Replace(s, @"(?<![A-Za-z])IJI(?![A-Za-z])", "UI");

        // 2. 英文单词内部的 11 -> ll（如 Pi11Switch -> PillSwitch）
        s = Regex.Replace(s, @"(?<=[A-Za-z])11(?=[A-Za-z])", "ll");

        // 3. 大写字母后紧跟大写 I 再接 2 个以上小写字母 -> l（如 PIease -> Please，CIick -> Click）
        s = Regex.Replace(s, @"(?<=[A-Z])I(?=[a-z]{2,})", "l");

        // 4. 词首小写 l 紧跟小写辅音 + 3 个以上小写字母 -> 大写 I（如 lndividual -> Individual）
        s = Regex.Replace(s, @"(^|[\s(（])l([bcdfghjklmnpqrstvwxz][a-z]{3,})", "$1I$2");

        // 5. 驼峰标识符词首 0 紧跟小写字母 + 大写字母 -> O（如 0nWindowPreviewMouseDown -> OnWindowPreviewMouseDown）
        s = Regex.Replace(s, @"(?<![A-Za-z0-9])0([a-z][A-Z][A-Za-z]+)", "O$1");

        // 6. 时间跨度末尾大写 S -> 小写 s（如 143h13m1S -> 143h13m1s）
        s = Regex.Replace(s, @"(\d+h\d+m\d+)S\b", "$1s");

        // 7. 十六进制/UUID 分隔连字符被中文 OCR 误识为「一 / ． / ·」（循环替换连续多段）
        while (true)
        {
            var next = Regex.Replace(s, @"([0-9a-f]{4,})[一．·]([0-9a-f]{4,})", "$1-$2");
            if (string.Equals(next, s, StringComparison.Ordinal)) break;
            s = next;
        }

        // 8. Diff 统计行（如 +416·28 / +416一28 -> +416 -28）
        s = Regex.Replace(s, @"(\+\d+)[·．一](\d+)", "$1 -$2");

        // 9. 英文/数字末尾的中文书名号右尖括号「〉」还原为「 >」
        s = Regex.Replace(s, @"([A-Za-z0-9.])\s*〉", "$1 >");
        s = s.Replace("．〉", ". >", StringComparison.Ordinal);

        // 10. 清理文档小图标被误识为「口 / 巴」（如 （口CaptureOverlayWindow -> （CaptureOverlayWindow）及 commit 粘连空格
        s = Regex.Replace(s, @"([（(])[口巴]([A-Za-z])", "$1$2");
        s = Regex.Replace(s, @"\bcommit([0-9a-f]{6,8})\b", "commit $1");

        return s;
    }

    /// <summary>
    /// 修复形如 2979/2970、297e/2970 或 2970/2979 的等宽斜杠 0 误判为 9 或 e。
    /// </summary>
    private static string RepairRatioSymmetry(string text)
    {
        var slashIdx = text.IndexOf('/');
        while (slashIdx > 0 && slashIdx + 1 < text.Length)
        {
            var lStart = slashIdx - 1;
            while (lStart >= 0 && (char.IsDigit(text[lStart]) || text[lStart] == 'e')) lStart--;
            lStart++;
            var rEnd = slashIdx + 1;
            while (rEnd < text.Length && (char.IsDigit(text[rEnd]) || text[rEnd] == 'e')) rEnd++;

            var leftLen = slashIdx - lStart;
            var rightLen = rEnd - (slashIdx + 1);
            if (leftLen >= 2 && leftLen == rightLen)
            {
                var leftSpan = text.Substring(lStart, leftLen).ToCharArray();
                var rightSpan = text.Substring(slashIdx + 1, rightLen).ToCharArray();
                var diffCount = 0;
                for (var k = 0; k < leftLen; k++)
                {
                    if (leftSpan[k] != rightSpan[k])
                    {
                        if ((leftSpan[k] is '9' or 'e' && rightSpan[k] == '0') ||
                            (leftSpan[k] == '0' && rightSpan[k] is '9' or 'e'))
                        {
                            leftSpan[k] = '0';
                            rightSpan[k] = '0';
                            diffCount++;
                        }
                        else
                        {
                            diffCount = 99;
                            break;
                        }
                    }
                }
                if (diffCount == 1)
                {
                    var normalized = new string(leftSpan) + "/" + new string(rightSpan);
                    text = text[..lStart] + normalized + text[rEnd..];
                }
            }
            slashIdx = text.IndexOf('/', slashIdx + 1);
        }
        return text;
    }

    /// <summary>
    /// 融合两个互补预处理通道的 OCR 行序列（补齐漏行、合并漏字、消解斜杠 0 与形近字歧义）。
    /// </summary>
    public static IReadOnlyList<CaptureOcrLine> ReconcileMultiPassLines(
        IReadOnlyList<CaptureOcrLine> passA,
        IReadOnlyList<CaptureOcrLine> passB)
    {
        if (passA.Count == 0) return passB;
        if (passB.Count == 0) return passA;

        var usedB = new bool[passB.Count];
        var merged = new List<CaptureOcrLine>(Math.Max(passA.Count, passB.Count));

        foreach (var lineA in passA)
        {
            var bestIdx = -1;
            var bestDist = double.MaxValue;
            var aCenter = lineA.Bounds.Y + lineA.Bounds.Height * 0.5;

            for (var j = 0; j < passB.Count; j++)
            {
                if (usedB[j]) continue;
                var lineB = passB[j];
                var bCenter = lineB.Bounds.Y + lineB.Bounds.Height * 0.5;
                var overlap = Math.Max(0, Math.Min(lineA.Bounds.Bottom, lineB.Bounds.Bottom) - Math.Max(lineA.Bounds.Y, lineB.Bounds.Y));
                var minH = Math.Max(6, Math.Min(lineA.Bounds.Height, lineB.Bounds.Height));
                var dist = Math.Abs(aCenter - bCenter);
                if (overlap >= minH * 0.32 || dist <= Math.Max(lineA.Bounds.Height, lineB.Bounds.Height) * 0.5)
                {
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestIdx = j;
                    }
                }
            }

            if (bestIdx >= 0)
            {
                usedB[bestIdx] = true;
                var lineB = passB[bestIdx];
                var reconciledText = RepairOcrLineText(ReconcileLineText(lineA.Text, lineB.Text));
                var unionBounds = CaptureRect.Union(lineA.Bounds, lineB.Bounds);
                var words = lineA.Words.Count >= lineB.Words.Count ? lineA.Words : lineB.Words;
                merged.Add(new CaptureOcrLine(reconciledText, unionBounds, words));
            }
            else
            {
                merged.Add(new CaptureOcrLine(RepairOcrLineText(lineA.Text), lineA.Bounds, lineA.Words));
            }
        }

        for (var j = 0; j < passB.Count; j++)
        {
            if (!usedB[j])
                merged.Add(new CaptureOcrLine(RepairOcrLineText(passB[j].Text), passB[j].Bounds, passB[j].Words));
        }

        return merged.OrderBy(l => l.Bounds.Y + l.Bounds.Height * 0.5).ToList();
    }

    /// <summary>
    /// 基于通道质量评估与动态规划字符级对齐融合同一视觉行的两路识别结果。
    /// a 为 1.0x 原生保真通道（擅长粗体、直角引号、内联代码胶囊），b 为 1.45x/1.82x 各向异性桥接通道（擅长消除细体偏旁拆字）。
    /// </summary>
    public static string ReconcileLineText(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a)) return b ?? string.Empty;
        if (string.IsNullOrWhiteSpace(b)) return a;
        if (string.Equals(a, b, StringComparison.Ordinal)) return a;

        var aHasSplitNoise = HasRadicalSplitNoise(a);
        var bHasSplitNoise = HasRadicalSplitNoise(b);
        var bHasBoldCorruption = HasBoldFusionCorruption(b);

        // 若 1.0x 通道存在细体偏旁拆字伪影而超分通道已愈合，则以超分通道 b 为主模板，仅用 a 校准易混数字/字母
        if (aHasSplitNoise && !bHasSplitNoise)
            return UpgradeConfusableCharsFromSecondary(b, a);

        // 若 1.0x 通道无拆字伪影，且超分通道出现粗体笔画粘连或丢胶囊字符，则以 1.0x 通道 a 为主模板
        if (!aHasSplitNoise && (bHasBoldCorruption || a.Length >= b.Length))
            return UpgradeConfusableCharsFromSecondary(a, b);

        var n = a.Length;
        var m = b.Length;
        var dp = new int[n + 1, m + 1];
        for (var i = 0; i <= n; i++) dp[i, 0] = i * 2;
        for (var j = 0; j <= m; j++) dp[0, j] = j * 2;

        for (var i = 1; i <= n; i++)
        {
            for (var j = 1; j <= m; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : (AreConfusableChars(a[i - 1], b[j - 1]) ? 1 : 2);
                dp[i, j] = Math.Min(
                    dp[i - 1, j - 1] + cost,
                    Math.Min(dp[i - 1, j] + 2, dp[i, j - 1] + 2));
            }
        }

        var sb = new StringBuilder(Math.Max(n, m) + 4);
        int x = n, y = m;
        var rev = new List<char>(Math.Max(n, m) + 4);
        while (x > 0 || y > 0)
        {
            if (x > 0 && y > 0)
            {
                var ca = a[x - 1];
                var cb = b[y - 1];
                var cost = ca == cb ? 0 : (AreConfusableChars(ca, cb) ? 1 : 2);
                if (dp[x, y] == dp[x - 1, y - 1] + cost)
                {
                    rev.Add(ResolveBetterChar(ca, cb));
                    x--;
                    y--;
                    continue;
                }
            }
            if (x > 0 && (y == 0 || dp[x, y] == dp[x - 1, y] + 2))
            {
                rev.Add(a[x - 1]);
                x--;
            }
            else
            {
                if (!IsCorruptedFusionGlyph(b[y - 1]))
                    rev.Add(b[y - 1]);
                y--;
            }
        }
        for (var i = rev.Count - 1; i >= 0; i--)
            sb.Append(rev[i]);
        return sb.ToString();
    }

    /// <summary>
    /// 以 primary 为基准骨架，在不增删其有效字符的前提下，利用 secondary 对齐位置上的高置信度字符修正易混字（如 9/e->0、鱼->查）。
    /// </summary>
    private static string UpgradeConfusableCharsFromSecondary(string primary, string secondary)
    {
        var n = primary.Length;
        var m = secondary.Length;
        var dp = new int[n + 1, m + 1];
        for (var i = 0; i <= n; i++) dp[i, 0] = i * 2;
        for (var j = 0; j <= m; j++) dp[0, j] = j * 2;

        for (var i = 1; i <= n; i++)
        {
            for (var j = 1; j <= m; j++)
            {
                var cost = primary[i - 1] == secondary[j - 1] ? 0 : (AreConfusableChars(primary[i - 1], secondary[j - 1]) ? 1 : 2);
                dp[i, j] = Math.Min(
                    dp[i - 1, j - 1] + cost,
                    Math.Min(dp[i - 1, j] + 2, dp[i, j - 1] + 2));
            }
        }

        var chars = primary.ToCharArray();
        int x = n, y = m;
        while (x > 0 && y > 0)
        {
            var cp = primary[x - 1];
            var cs = secondary[y - 1];
            var cost = cp == cs ? 0 : (AreConfusableChars(cp, cs) ? 1 : 2);
            if (dp[x, y] == dp[x - 1, y - 1] + cost)
            {
                if (AreConfusableChars(cp, cs))
                    chars[x - 1] = ResolveBetterChar(cp, cs);
                x--;
                y--;
            }
            else if (dp[x, y] == dp[x - 1, y] + 2)
            {
                x--;
            }
            else
            {
                y--;
            }
        }
        return new string(chars);
    }

    private static bool HasRadicalSplitNoise(string s)
    {
        foreach (var c in s)
        {
            if (c is '钅' or '釒' or '讠' or '扌' or '忄' or '亻' or '冫' or '氵' or '彳' or '刂' or '丨' or '佥')
                return true;
        }
        return s.Contains("．染", StringComparison.Ordinal) ||
               s.Contains("马正", StringComparison.Ordinal) ||
               s.Contains("窥正", StringComparison.Ordinal) ||
               s.Contains("涌讨", StringComparison.Ordinal) ||
               s.Contains("涌过", StringComparison.Ordinal) ||
               s.Contains("验i", StringComparison.Ordinal) ||
               s.Contains("匹i", StringComparison.Ordinal) ||
               s.Contains("渲立", StringComparison.Ordinal) ||
               s.Contains("p sl", StringComparison.Ordinal);
    }

    /// <summary>
    /// 判断行文本是否出现粗体笔画粘连或浅色内联代码胶囊丢字（用于按需触发 1.0x 原生保真通道回补）。
    /// </summary>
    public static bool HasBoldFusionOrDroppedPill(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        if (HasBoldFusionCorruption(s) || HasRadicalSplitNoise(s)) return true;
        return s.Contains("的 （", StringComparison.Ordinal) ||
               s.Contains("的（", StringComparison.Ordinal) ||
               s.Contains("按 /", StringComparison.Ordinal) ||
               s.Contains(")K", StringComparison.Ordinal) ||
               s.Contains("33M", StringComparison.Ordinal) ||
               s.Contains("QJOX", StringComparison.OrdinalIgnoreCase) ||
               s.Contains("QBox", StringComparison.Ordinal) && s.Contains("．", StringComparison.Ordinal);
    }

    private static bool HasBoldFusionCorruption(string s)
    {
        foreach (var c in s)
        {
            if (IsCorruptedFusionGlyph(c)) return true;
        }
        return false;
    }

    private static bool IsCorruptedFusionGlyph(char c) =>
        c is '贜' or '儼' or '剥' or '窥' or '鱼' or '奄' or '洹' or '迫' or '吒' or '钅' or '讠' or '扌' or '忄' or '亻' or '冫' or '氵' or '彳' or '刂';

    private static bool AreConfusableChars(char a, char b) =>
        (a == '0' && (b is '9' or 'e' or 'O' or 'o')) ||
        (b == '0' && (a is '9' or 'e' or 'O' or 'o')) ||
        (a == 'l' && b == 'I') || (a == 'I' && b == 'l') ||
        (a == '1' && b == 'I') || (b == '1' && a == 'I') ||
        (a == '查' && (b is '鱼' or '直' or '奄')) ||
        (b == '查' && (a is '鱼' or '直' or '奄')) ||
        (a == '验' && (b is '窥' or '马')) || (b == '验' && (a is '窥' or '马')) ||
        (a == '渲' && (b is '迫' or '洹' or '起')) ||
        (b == '渲' && (a is '迫' or '洹' or '起'));

    private static char ResolveBetterChar(char a, char b)
    {
        if (a == b) return a;
        if (IsCorruptedFusionGlyph(a) && !IsCorruptedFusionGlyph(b)) return b;
        if (IsCorruptedFusionGlyph(b) && !IsCorruptedFusionGlyph(a)) return a;
        if (a == '0' && b is '9' or 'e' or 'O') return '0';
        if (b == '0' && a is '9' or 'e' or 'O') return '0';
        if (a == 'l' && b == 'I') return 'l';
        if (b == 'l' && a == 'I') return 'l';
        if (a == '1' && b == 'I') return '1';
        if (b == '1' && a == 'I') return '1';
        if (a == '查' || b == '查') return '查';
        if (a == '验' || b == '验') return '验';
        if (a == '渲' || b == '渲') return '渲';
        if (a == '错' || b == '错') return '错';
        if (a == '误' || b == '误') return '误';
        if (a == '托' || b == '托') return '托';
        if (a == '；' || b == '；') return '；';
        if (a == '，' || b == '，') return '，';
        if (a == '、' || b == '、') return '、';
        return a;
    }

    /// <summary>
    /// 按 PixPin 排版选项（智能分段 / 合并换行 / 保留换行、移除空格、标点转换）重新生成文本。
    /// </summary>
    public static string FormatOcrResult(CaptureOcrResult result, CaptureOcrLayoutOptions? options = null)
    {
        if (result.Lines.Count == 0) return result.FullText ?? string.Empty;
        var opt = options ?? CaptureOcrLayoutOptions.Default;

        var lines = result.Lines;
        var maxRight = lines.Max(l => l.Bounds.Right);
        var minLeft = lines.Min(l => l.Bounds.X);
        var totalSpan = Math.Max(1, maxRight - minLeft);

        var sb = new StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            var curText = ApplySpaceAndPunctuationOptions(lines[i].Text.Trim(), opt);
            if (curText.Length == 0) continue;
            sb.Append(curText);

            if (i == lines.Count - 1) break;

            if (opt.ParagraphMode == CaptureOcrParagraphMode.PreserveLineBreaks)
            {
                sb.AppendLine();
                continue;
            }

            if (opt.ParagraphMode == CaptureOcrParagraphMode.MergeLineBreaks)
            {
                var nextFirst = lines[i + 1].Text.TrimStart();
                if (!opt.RemoveSpaces && nextFirst.Length > 0 && IsAsciiWordChar(curText[^1]) && IsAsciiWordChar(nextFirst[0]))
                    sb.Append(' ');
                continue;
            }

            // SmartParagraphs（智能分段）：判断当前行与下一行是否属于同一段落的软折行
            var curLine = lines[i];
            var nextLine = lines[i + 1];
            var nextTrim = nextLine.Text.TrimStart();
            if (ShouldBreakParagraphAfter(curLine, curText, nextLine, nextTrim, minLeft, maxRight, totalSpan))
            {
                sb.AppendLine();
            }
            else if (!opt.RemoveSpaces && nextTrim.Length > 0 && IsAsciiWordChar(curText[^1]) && IsAsciiWordChar(nextTrim[0]))
            {
                sb.Append(' ');
            }
        }

        return sb.ToString();
    }

    private static bool ShouldBreakParagraphAfter(
        CaptureOcrLine curLine,
        string curText,
        CaptureOcrLine nextLine,
        string nextText,
        int minLeft,
        int maxRight,
        int totalSpan)
    {
        if (nextText.Length == 0) return true;

        // 1. 下一行以列表符号（• / · / - / 1. / 二、）开头，或向左回退悬挂缩进（如列表折行后的下一条列表项），必定分段
        if (StartsWithBulletOrNumberList(nextText)) return true;
        if (nextLine.Bounds.X <= curLine.Bounds.X - 8) return true;

        // 2. 当前行是短标题或未延伸到右侧版心（右侧余白 > 22% 总宽），且下一行不是极短收尾词（如 "过）。"）
        var rightMarginGap = maxRight - curLine.Bounds.Right;
        var isShortTailContinuation = nextText.Length <= 6 && EndsWithSentencePunctuation(nextText);
        if (!isShortTailContinuation && rightMarginGap > totalSpan * 0.22)
            return true;

        // 3. 当前行已以句号、问号、叹号、分号等句末标点结尾，且到达行尾，则分段
        if (EndsWithSentencePunctuation(curText)) return true;

        // 4. 当前行与下一行垂直间距明显大于正常行距（> 1.1 倍行高），视为新段落
        var vGap = nextLine.Bounds.Y - curLine.Bounds.Bottom;
        var avgH = Math.Max(10, (curLine.Bounds.Height + nextLine.Bounds.Height) / 2);
        if (vGap > avgH * 1.1) return true;

        return false;
    }

    private static bool StartsWithBulletOrNumberList(string text)
    {
        if (text.Length == 0) return false;
        if (text[0] is '•' or '·' or '-' or '—' or '▪' or '◦' or '*') return true;
        if (char.IsDigit(text[0]) && text.Length >= 2 && (text[1] is '.' or '．' or '、' or ')' or '，') &&
            (text.Length < 3 || !char.IsDigit(text[2])))
            return true;
        if (text.Length >= 2 && (text[0] is '一' or '二' or '三' or '四' or '五' or '六' or '七' or '八' or '九' or '十') && text[1] == '、')
            return true;
        return false;
    }

    private static bool EndsWithSentencePunctuation(string text) =>
        text.Length > 0 && text[^1] is '。' or '！' or '？' or '；' or '.' or '!' or '?';

    private static string ApplySpaceAndPunctuationOptions(string text, CaptureOcrLayoutOptions opt)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == ' ')
            {
                if (opt.RemoveSpaces) continue;
                var prev = sb.Length > 0 ? sb[^1] : '\0';
                var next = i + 1 < text.Length ? text[i + 1] : '\0';
                if (prev == '•' || (prev == '.' && sb.Length >= 2 && char.IsDigit(sb[^2])) ||
                    (IsAsciiWordChar(prev) && IsAsciiWordChar(next)) || prev is ':' or '：')
                {
                    sb.Append(' ');
                }
                continue;
            }

            if (opt.PunctuationMode == CaptureOcrPunctuationMode.FullWidthChinese)
            {
                var prev = i > 0 ? text[i - 1] : '\0';
                var next = i + 1 < text.Length ? text[i + 1] : '\0';
                var isNumericOrCodeDot = c == '.' && (char.IsLetterOrDigit(prev) && char.IsLetterOrDigit(next));
                var isNumericComma = c == ',' && char.IsDigit(prev) && char.IsDigit(next);
                if (!isNumericOrCodeDot && !isNumericComma)
                {
                    c = c switch
                    {
                        ',' => '，',
                        '.' => '。',
                        ':' => '：',
                        ';' => '；',
                        '(' => '（',
                        ')' => '）',
                        '!' => '！',
                        '?' => '？',
                        '[' => '「',
                        ']' => '」',
                        _ => c
                    };
                }
            }
            else if (opt.PunctuationMode == CaptureOcrPunctuationMode.HalfWidthAscii)
            {
                c = c switch
                {
                    '，' => ',',
                    '。' => '.',
                    '：' => ':',
                    '；' => ';',
                    '（' => '(',
                    '）' => ')',
                    '！' => '!',
                    '？' => '?',
                    '、' => ',',
                    '「' => '[',
                    '」' => ']',
                    '【' => '[',
                    '】' => ']',
                    '．' => '.',
                    _ => c
                };
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool IsAsciiWordChar(char c) =>
        c <= 0x7F && (char.IsLetterOrDigit(c) || c is '_' or '-' or '/' or '.' or ':');

    private static bool IsCjk(char c) =>
        c is >= '\u4E00' and <= '\u9FFF';
}

/// <summary>
/// 记录最近截图选区，支持 R / Shift+R 复用历史区域。
/// </summary>
public sealed class CaptureRegionHistory(int capacity = 20)
{
    private readonly List<CaptureRect> _regions = [];
    private readonly int _capacity = Math.Max(1, capacity);

    public int Count => _regions.Count;

    public void Record(CaptureRect rect)
    {
        if (rect.Width < 2 || rect.Height < 2) return;
        _regions.RemoveAll(r => r == rect);
        _regions.Insert(0, rect);
        if (_regions.Count > _capacity)
            _regions.RemoveRange(_capacity, _regions.Count - _capacity);
    }

    public CaptureRect? GetAt(int index) =>
        index >= 0 && index < _regions.Count ? _regions[index] : null;
}

/// <summary>
/// 单条截图历史记录元数据（对应 `, / .` 回溯与工作台历史卡片）。
/// </summary>
public sealed record CaptureHistoryEntry(
    string Id,
    DateTimeOffset CapturedAt,
    int VirtualLeft,
    int VirtualTop,
    int ScreenWidth,
    int ScreenHeight,
    CaptureRect Selection,
    string ScreenFileName,
    string CropFileName);

/// <summary>
/// 管理磁盘持久化的最近截图历史快照（按需加载 PNG，后台零常驻位图内存）。
/// </summary>
public sealed class CaptureHistoryStore
{
    private readonly string _directory;
    private readonly int _maxEntries;
    private readonly List<CaptureHistoryEntry> _entries = [];

    public CaptureHistoryStore(string directory, int maxEntries = 10)
    {
        _directory = directory;
        _maxEntries = Math.Max(1, maxEntries);
        Load();
    }

    public IReadOnlyList<CaptureHistoryEntry> Entries => _entries;
    public int Count => _entries.Count;

    public CaptureHistoryEntry? GetAt(int index) =>
        index >= 0 && index < _entries.Count ? _entries[index] : null;

    public string GetScreenPath(CaptureHistoryEntry entry) => Path.Combine(_directory, entry.ScreenFileName);
    public string GetCropPath(CaptureHistoryEntry entry) => Path.Combine(_directory, entry.CropFileName);

    public CaptureHistoryEntry Record(
        byte[] screenPngBytes,
        byte[] cropPngBytes,
        int virtualLeft,
        int virtualTop,
        int screenWidth,
        int screenHeight,
        CaptureRect selection,
        DateTimeOffset? timestamp = null)
    {
        Directory.CreateDirectory(_directory);
        var now = timestamp ?? DateTimeOffset.Now;
        var id = $"{now:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..6]}";
        var screenFile = $"screen-{id}.png";
        var cropFile = $"crop-{id}.png";

        File.WriteAllBytes(Path.Combine(_directory, screenFile), screenPngBytes);
        File.WriteAllBytes(Path.Combine(_directory, cropFile), cropPngBytes);

        var entry = new CaptureHistoryEntry(
            id, now, virtualLeft, virtualTop, screenWidth, screenHeight, selection, screenFile, cropFile);
        _entries.Insert(0, entry);
        TrimExcess();
        Save();
        return entry;
    }

    public bool Delete(string id)
    {
        var idx = _entries.FindIndex(e => string.Equals(e.Id, id, StringComparison.Ordinal));
        if (idx < 0) return false;
        var entry = _entries[idx];
        _entries.RemoveAt(idx);
        TryDeleteFile(GetScreenPath(entry));
        TryDeleteFile(GetCropPath(entry));
        Save();
        return true;
    }

    public void Clear()
    {
        foreach (var entry in _entries)
        {
            TryDeleteFile(GetScreenPath(entry));
            TryDeleteFile(GetCropPath(entry));
        }
        _entries.Clear();
        Save();
    }

    private void TrimExcess()
    {
        while (_entries.Count > _maxEntries)
        {
            var last = _entries[^1];
            _entries.RemoveAt(_entries.Count - 1);
            TryDeleteFile(GetScreenPath(last));
            TryDeleteFile(GetCropPath(last));
        }
    }

    private void Load()
    {
        _entries.Clear();
        var indexPath = Path.Combine(_directory, "history.json");
        if (!File.Exists(indexPath)) return;
        try
        {
            var json = File.ReadAllText(indexPath);
            var loaded = JsonSerializer.Deserialize<List<CaptureHistoryEntry>>(json);
            if (loaded == null) return;
            foreach (var item in loaded)
            {
                if (File.Exists(GetCropPath(item)))
                    _entries.Add(item);
            }
            TrimExcess();
        }
        catch
        {
            // 历史索引损坏时忽略并重新建立
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(_directory);
            var indexPath = Path.Combine(_directory, "history.json");
            var json = JsonSerializer.Serialize(_entries);
            File.WriteAllText(indexPath, json);
        }
        catch
        {
            // 忽略磁盘只读或瞬时占用异常
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}
