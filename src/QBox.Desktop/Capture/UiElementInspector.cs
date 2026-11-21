using QBox.Core.Capture;
using QBox.Windows.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 基于原生 COM UIA3 按点逐层钻取窗口与内部 UI 控件，输出按面积从小到大排序的层级选区链。
/// </summary>
internal sealed class UiElementInspector : IDisposable
{
    private readonly NativeUiaSession _uia = new();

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

        if (includeUiElements)
        {
            _uia.DrillElementsAtPoint(
                hitWindow.Value.Hwnd,
                localX + screen.VirtualLeft,
                localY + screen.VirtualTop,
                screen.VirtualLeft,
                screen.VirtualTop,
                screen.Width,
                screen.Height,
                candidates);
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

    public void Dispose() => _uia.Dispose();
}
