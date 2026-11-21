using System.Windows;
using System.Windows.Automation;
using QBox.Core.Capture;
using QBox.Windows.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 根据鼠标坐标探测所属顶层窗口、UIA 控件树与视觉色块边界，生成从内到外的层级选区链。
/// </summary>
internal static class UiElementInspector
{
    public static IReadOnlyList<CaptureRect> HitTestHierarchy(
        CapturedScreen screen,
        int localX,
        int localY,
        bool includeUiElements)
    {
        var candidates = new List<CaptureRect>(12);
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

        // 1. 尝试探测鼠标所在位置的高对比度视觉区域（兼容自绘/Electron 等无完整 UIA 控件的区域）。
        if (TryDetectVisualBox(screen, localX, localY, hitWindow.Value.Bounds) is { } visualBox)
            candidates.Add(visualBox);

        // 2. 遍历 UI Automation 控件树：每层扫描所有包含坐标的子节点，优先选面积最小者继续下钻。
        try
        {
            var screenPt = new Point(localX + screen.VirtualLeft, localY + screen.VirtualTop);
            var root = AutomationElement.FromHandle(hitWindow.Value.Hwnd);
            if (root != null)
            {
                var walker = TreeWalker.ControlViewWalker;
                var current = root;
                for (var depth = 0; depth < 12; depth++)
                {
                    AutomationElement? bestChild = null;
                    long bestArea = long.MaxValue;
                    var child = walker.GetFirstChild(current);
                    var siblingChecks = 0;

                    while (child != null && siblingChecks++ < 140)
                    {
                        try
                        {
                            var r = child.Current.BoundingRectangle;
                            if (!r.IsEmpty && r.Width >= 8 && r.Height >= 8 && r.Contains(screenPt))
                            {
                                var localRect = new CaptureRect(
                                    (int)Math.Round(r.Left) - screen.VirtualLeft,
                                    (int)Math.Round(r.Top) - screen.VirtualTop,
                                    (int)Math.Round(r.Width),
                                    (int)Math.Round(r.Height)).ClampTo(0, 0, screen.Width, screen.Height);

                                if (!localRect.IsEmpty)
                                {
                                    candidates.Add(localRect);
                                    var area = (long)localRect.Width * localRect.Height;
                                    // 同一层级存在全屏背景容器和前景控件时，只沿面积最小的前景节点下钻。
                                    if (area < bestArea)
                                    {
                                        bestArea = area;
                                        bestChild = child;
                                    }
                                }
                            }
                        }
                        catch (ElementNotAvailableException) { }

                        try { child = walker.GetNextSibling(child); }
                        catch (ElementNotAvailableException) { break; }
                    }

                    if (bestChild == null) break;
                    current = bestChild;
                }
            }
        }
        catch
        {
            // 部分跨权限或无障碍接口受限的窗口保留窗口与视觉块探测结果。
        }

        return SortDistinctByArea(candidates);
    }

    private static CaptureRect? TryDetectVisualBox(CapturedScreen screen, int cx, int cy, CaptureRect bounds)
    {
        if (!bounds.Contains(cx, cy)) return null;
        var (br, bg, bb) = screen.GetPixel(cx, cy);
        bool IsSimilar(int x, int y)
        {
            var (r, g, b) = screen.GetPixel(x, y);
            return Math.Abs(r - br) + Math.Abs(g - bg) + Math.Abs(b - bb) <= 18;
        }

        const int maxSpan = 900;
        var left = cx;
        while (left > bounds.X && cx - left < maxSpan && IsSimilar(left - 1, cy)) left--;
        var right = cx;
        while (right < bounds.Right - 1 && right - cx < maxSpan && IsSimilar(right + 1, cy)) right++;
        var top = cy;
        while (top > bounds.Y && cy - top < maxSpan && IsSimilar(cx, top - 1)) top--;
        var bottom = cy;
        while (bottom < bounds.Bottom - 1 && bottom - cy < maxSpan && IsSimilar(cx, bottom + 1)) bottom++;

        var w = right - left + 1;
        var h = bottom - top + 1;
        if (w < 20 || h < 16 || w >= bounds.Width - 4 && h >= bounds.Height - 4)
            return null;

        return new CaptureRect(left, top, w, h);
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
