using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using QBox.Core.Organization;

namespace QBox.Windows;

[SupportedOSPlatform("windows")]
public sealed class DesktopWindowLayer : IDisposable
{
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const long WsPopup = 0x80000000L;
    private const long WsChild = 0x40000000L;
    private const long WsClipSiblings = 0x04000000L;
    private const long WsCaption = 0x00C00000L;
    private const long WsThickFrame = 0x00040000L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExAppWindow = 0x00040000L;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const uint SwpNoMoveNoSizeNoActivate = SwpNoSize | SwpNoMove | SwpNoActivate | SwpNoOwnerZOrder;

    public static int TaskbarCreatedMessage { get; } = RegisterWindowMessageW("TaskbarCreated");

    /// <summary>
    /// 将桌面画布、格子、小组件与参考线作为 WS_CHILD 子窗口嵌入 SHELLDLL_DefView，
    /// 天然处于所有应用窗口之下并随 Win+D 留存，彻底避免跨进程 Owner 锁死或 Z-Order 抢占。
    /// </summary>
    public static bool AttachToDesktop(nint hwnd, nint defView)
    {
        if (hwnd == 0 || defView == 0 || !IsWindow(hwnd) || !IsWindow(defView)) return false;

        var style = (long)GetWindowLongPtrW(hwnd, GwlStyle);
        var nextStyle = (style & ~(WsPopup | WsCaption | WsThickFrame)) | WsChild | WsClipSiblings;
        if (nextStyle != style) SetWindowLongPtrW(hwnd, GwlStyle, (nint)nextStyle);

        var exStyle = (long)GetWindowLongPtrW(hwnd, GwlExStyle);
        var nextExStyle = (exStyle | WsExToolWindow) & ~WsExAppWindow;
        if (nextExStyle != exStyle) SetWindowLongPtrW(hwnd, GwlExStyle, (nint)nextExStyle);

        if (GetParent(hwnd) != defView)
        {
            if (SetParent(hwnd, defView) == 0 && GetParent(hwnd) != defView)
                return false;
        }

        SetWindowPos(hwnd, 0, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        return true;
    }

    /// <summary>
    /// 关闭或恢复原生桌面时解除与 Explorer 宿主的父子关系，防止宿主销毁时残留孤儿句柄。
    /// </summary>
    public static void DetachFromDesktop(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd) || GetParent(hwnd) == 0) return;
        var style = (long)GetWindowLongPtrW(hwnd, GwlStyle);
        SetWindowLongPtrW(hwnd, GwlStyle, (nint)((style & ~WsChild) | WsPopup));
        SetParent(hwnd, 0);
    }

    /// <summary>
    /// 在 SHELLDLL_DefView 内部按 [参考线, 小组件..., 格子..., 画布...] 从上到下排列子窗口；
    /// 仅在成员增减、置前或宿主重建时调用，拖动期间不重排。
    /// </summary>
    public bool Arrange(IReadOnlyList<nint> orderedChildren, nint interacting = 0)
    {
        var defView = NativeDesktopGuard.FindDefView();
        if (defView == 0 || !IsWindowVisible(defView)) return false;

        var targets = orderedChildren.Where(handle => handle != 0 && IsWindow(handle)).ToArray();
        if (targets.Length == 0) return true;

        foreach (var child in targets)
        {
            if (!AttachToDesktop(child, defView)) return false;
            if (!IsWindowVisible(child)) ShowWindow(child, 4); // SW_SHOWNOACTIVATE
        }

        if (IsAlreadyOrderedInDefView(defView, targets)) return true;

        nint anchor = 0; // 在 WS_CHILD 子窗口作用域内，HWND_TOP(0) 仅代表 DefView 内部最顶层，绝不会越过普通应用窗口。
        foreach (var child in targets)
        {
            if (child != interacting)
            {
                if (!SetWindowPos(child, anchor, 0, 0, 0, 0, SwpNoMoveNoSizeNoActivate))
                    return false;
            }
            anchor = child;
        }
        return true;
    }

    /// <summary>
    /// 将虚拟屏幕物理坐标转换为 SHELLDLL_DefView 客户区坐标（正确处理左屏负坐标与任务栏偏移）。
    /// </summary>
    public static (int X, int Y) ScreenToDefViewClient(nint defView, int screenX, int screenY)
    {
        if (defView == 0) return (screenX, screenY);
        var point = new Point { X = screenX, Y = screenY };
        return ScreenToClient(defView, ref point) ? (point.X, point.Y) : (screenX, screenY);
    }

    public static void MarkAsToolWindow(nint hwnd)
    {
        if (hwnd == 0) return;
        var exStyle = (long)GetWindowLongPtrW(hwnd, GwlExStyle);
        var next = (exStyle | WsExToolWindow) & ~WsExAppWindow;
        if (next != exStyle) SetWindowLongPtrW(hwnd, GwlExStyle, (nint)next);
    }

    public static bool IsDesktopBackground(int x, int y, nint defView)
    {
        if (defView == 0) return false;
        var target = WindowFromPoint(new Point { X = x, Y = y });
        return target != 0 && (target == defView || target == GetParent(defView));
    }

    public static bool RestrictToRegions(nint hwnd, IReadOnlyList<FenceBounds> regions)
    {
        var region = CreateRectRgn(0, 0, 0, 0);
        var piece = CreateRectRgn(0, 0, 0, 0);
        try
        {
            if (region == 0 || piece == 0) return false;
            foreach (var bounds in regions)
                if (!SetRectRgn(piece, bounds.Left, bounds.Top, bounds.Right, bounds.Bottom) ||
                    CombineRgn(region, region, piece, 2) == 0) return false;
            // User32 接管区域句柄。区域外既不绘制，也不接收鼠标输入。
            if (SetWindowRgn(hwnd, region, true) == 0) return false;
            region = 0;
            return true;
        }
        finally
        {
            if (piece != 0) DeleteObject(piece);
            if (region != 0) DeleteObject(region);
        }
    }

    private static bool IsAlreadyOrderedInDefView(nint defView, nint[] targets)
    {
        var index = 0;
        var cursor = GetWindow(defView, 5); // GW_CHILD
        var seen = new HashSet<nint>();
        var targetSet = targets.ToHashSet();
        while (cursor != 0 && seen.Add(cursor) && index < targets.Length)
        {
            if (targetSet.Contains(cursor) && IsWindowVisible(cursor))
            {
                if (cursor != targets[index]) return false;
                index++;
            }
            cursor = GetWindow(cursor, 2); // GW_HWNDNEXT
        }
        return index == targets.Length;
    }

    public void Dispose() { }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32.dll")] private static extern nint GetParent(nint window);
    [DllImport("user32.dll")] private static extern nint SetParent(nint child, nint newParent);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegisterWindowMessageW(string message);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtrW(nint window, int index);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtrW(nint window, int index, nint value);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint window, ref Point point);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint window, nint region, bool redraw);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern bool SetRectRgn(nint region, int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint destination, nint first, nint second, int mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
}
