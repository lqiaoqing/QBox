using System.Windows;
using System.Windows.Automation;
using QBox.Core.Capture;
using QBox.Windows.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 根据鼠标坐标探测所属顶层窗口及内部 UI 元素层级链，供选区悬停自动吸附与滚轮层级切换。
/// </summary>
internal static class UiElementInspector
{
    public static IReadOnlyList<CaptureRect> HitTestHierarchy(
        CapturedScreen screen,
        int localX,
        int localY,
        bool includeUiElements)
    {
        var results = new List<CaptureRect>(8);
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
            results.Add(new(0, 0, screen.Width, screen.Height));
            return results;
        }

        results.Add(hitWindow.Value.Bounds);
        if (!includeUiElements) return results;

        try
        {
            var screenPt = new Point(localX + screen.VirtualLeft, localY + screen.VirtualTop);
            var root = AutomationElement.FromHandle(hitWindow.Value.Hwnd);
            if (root == null) return results;

            var walker = TreeWalker.ControlViewWalker;
            var current = root;
            for (var depth = 0; depth < 10; depth++)
            {
                AutomationElement? nextChild = null;
                var child = walker.GetFirstChild(current);
                var siblingChecks = 0;
                while (child != null && siblingChecks++ < 80)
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
                            if (!localRect.IsEmpty && localRect != results[^1])
                                results.Add(localRect);
                            nextChild = child;
                            break;
                        }
                    }
                    catch (ElementNotAvailableException) { }
                    try { child = walker.GetNextSibling(child); }
                    catch (ElementNotAvailableException) { break; }
                }
                if (nextChild == null) break;
                current = nextChild;
            }
        }
        catch
        {
            // 部分跨权限或无障碍接口受限的窗口直接退回顶层窗口矩形，不影响截图。
        }

        // 从最内层（索引 0）到最外层窗口排列，方便悬停默认命中最小元素、滚轮向上退回父级。
        results.Reverse();
        return results;
    }
}
