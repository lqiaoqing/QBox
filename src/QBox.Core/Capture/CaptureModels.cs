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
/// 颜色格式化与选区历史管理。
/// </summary>
public static class CaptureFormatting
{
    public static string FormatColor(byte r, byte g, byte b, CaptureColorFormat format) => format switch
    {
        CaptureColorFormat.Rgb => $"{r}, {g}, {b}",
        _ => $"#{r:x2}{g:x2}{b:x2}"
    };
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
