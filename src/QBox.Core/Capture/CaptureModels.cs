using System.Text;
using System.Text.Json;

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
/// 颜色格式化与 OCR 中英文混排文本拼接规则。
/// </summary>
public static class CaptureFormatting
{
    public static string FormatColor(byte r, byte g, byte b, CaptureColorFormat format) => format switch
    {
        CaptureColorFormat.Rgb => $"{r}, {g}, {b}",
        _ => $"#{r:x2}{g:x2}{b:x2}"
    };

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
                var bothAsciiWord = IsAsciiWordChar(prevChar) && IsAsciiWordChar(nextChar);
                if (wideColumnGap || bothAsciiWord)
                    sb.Append(' ');
            }
            sb.Append(token);
            prev = word;
        }
        return sb.ToString();
    }

    private static bool IsAsciiWordChar(char c) =>
        c <= 0x7F && (char.IsLetterOrDigit(c) || c is '_' or '-' or '/' or ':');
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
