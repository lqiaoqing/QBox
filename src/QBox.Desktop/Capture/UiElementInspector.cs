using QBox.Core.Capture;
using QBox.Windows.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 联合窗口枚举、MSAA accHitTest（Chromium/Electron/WPF 首选）与 UIA3 兜底生成按面积递增的层级选区链。
/// </summary>
public sealed class UiElementInspector : IDisposable
{
    private readonly NativeUiaSession _uia = new();

    public IReadOnlyList<CaptureRect> HitTestHierarchy(
        CapturedScreen screen,
        int localX,
        int localY,
        bool includeUiElements) =>
        HitTestHierarchy(new CaptureRect(screen.VirtualLeft, screen.VirtualTop, screen.Width, screen.Height),
            screen.Windows, localX, localY, includeUiElements);

    // 原生画布已有 DIB，只传屏幕几何和窗口快照，避免为命中检测再复制整屏像素。
    public IReadOnlyList<CaptureRect> HitTestHierarchy(CaptureRect desktop, IReadOnlyList<CaptureWindowTarget> windows,
        int localX, int localY, bool includeUiElements)
    {
        var candidates = new List<CaptureRect>(24);
        var fullScreen = new CaptureRect(0, 0, desktop.Width, desktop.Height);

        CaptureWindowTarget? hitWindow = null;
        foreach (var win in windows)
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

        var screenX = localX + desktop.X;
        var screenY = localY + desktop.Y;

        var childHwnd = ScreenCapture.FindChildTargetsAt(
            hitWindow.Value.Hwnd,
            screenX,
            screenY,
            desktop.X,
            desktop.Y,
            desktop.Width,
            desktop.Height,
            candidates);

        var baseCount = candidates.Count;
        if (childHwnd != 0)
        {
            NativeMsaa.CollectHitTestHierarchy(
                childHwnd, screenX, screenY,
                desktop.X, desktop.Y, desktop.Width, desktop.Height, candidates);
        }

        if (candidates.Count == baseCount)
        {
            NativeMsaa.CollectHitTestHierarchy(
                hitWindow.Value.Hwnd, screenX, screenY,
                desktop.X, desktop.Y, desktop.Width, desktop.Height, candidates);
        }

        // 若目标窗口未完整实现 IAccessible.accHitTest，再用 UIA3 逐层钻取兜底。
        if (candidates.Count == baseCount)
        {
            _uia.DrillElementsAtPoint(
                childHwnd != 0 ? childHwnd : hitWindow.Value.Hwnd,
                screenX, screenY,
                desktop.X, desktop.Y, desktop.Width, desktop.Height, candidates);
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
