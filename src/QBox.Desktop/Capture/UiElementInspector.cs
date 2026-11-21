using QBox.Core.Capture;
using QBox.Windows.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 缓存窗口内 UIA3 控件矩形树并提供微秒级光标命中与层级排序。
/// </summary>
internal sealed class UiElementInspector
{
    private readonly Dictionary<nint, CaptureRect[]> _windowCache = [];

    public IReadOnlyList<CaptureRect> HitTestHierarchy(
        CapturedScreen screen,
        int localX,
        int localY,
        bool includeUiElements)
    {
        var candidates = new List<CaptureRect>(16);
        var fullScreen = new CaptureRect(0, 0, screen.Width, screen.Height);

        CaptureWindowTarget? hitWindow = null;
        foreach (var win in screen.Windows)
        {
            if (win.Bounds.Contains(localX, localY))
            {
                hitWindow = win;
                break;
            }
        }

        if (hitWindow == null)
        {
            candidates.Add(fullScreen);
            return candidates;
        }

        candidates.Add(hitWindow.Value.Bounds);
        if (hitWindow.Value.Bounds != fullScreen)
            candidates.Add(fullScreen);

        if (!includeUiElements)
            return SortDistinctByArea(candidates);

        var hwnd = hitWindow.Value.Hwnd;
        if (!_windowCache.TryGetValue(hwnd, out var elements))
        {
            elements = NativeUia.CollectWindowElements(
                hwnd, screen.VirtualLeft, screen.VirtualTop, screen.Width, screen.Height);
            _windowCache[hwnd] = elements;
        }

        foreach (var rect in elements)
        {
            if (rect.Contains(localX, localY))
                candidates.Add(rect);
        }

        return SortDistinctByArea(candidates);
    }

    private static IReadOnlyList<CaptureRect> SortDistinctByArea(List<CaptureRect> items)
    {
        var unique = new List<CaptureRect>(items.Count);
        var seen = new HashSet<CaptureRect>();
        foreach (var item in items)
        {
            if (!item.IsEmpty && seen.Add(item))
                unique.Add(item);
        }
        unique.Sort((a, b) => ((long)a.Width * a.Height).CompareTo((long)b.Width * b.Height));
        return unique;
    }
}
