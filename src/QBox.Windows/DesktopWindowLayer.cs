using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace QBox.Windows;

[SupportedOSPlatform("windows")]
public sealed class DesktopWindowLayer : IDisposable
{
    private const uint SwpNoMoveNoSizeNoActivate = 0x0001 | 0x0002 | 0x0010 | 0x0200;
    private static readonly nint HwndNotTopMost = -2;
    private readonly WinEvent _event;
    private readonly nint _hook;
    public static int TaskbarCreatedMessage { get; } = RegisterWindowMessageW("TaskbarCreated");

    public DesktopWindowLayer(Action changed)
    {
        _event = (_, eventType, _, _, _, _, _) =>
        {
            // 仅响应前台切换与系统最小化状态变化（如 Win+D），避免无关 UI 事件触发高频重排。
            if (eventType is 3 or 0x0016 or 0x0017) changed();
        };
        _hook = SetWinEventHook(3, 0x0017, 0, _event, 0, 0, 0);
    }

    /// <summary>
    /// 将桌面画布、格子与小组件稳定维持在 Shell 桌面宿主之上、普通应用窗口之下，避免跨进程 Owner 引发拖动闪跳。
    /// </summary>
    public bool Arrange(IReadOnlyList<nint> boxes, nint interacting = 0)
    {
        var shell = GetShellWindow();
        if (shell == 0) return false;
        var host = NativeDesktopGuard.FindShellHost();
        if (host == 0 || !IsWindowVisible(host)) return false;

        // 过滤无效句柄，按从上到下的目标顺序排列：[小组件..., 格子..., 画布...]。
        var targets = boxes.Where(handle => handle != 0 && IsWindow(handle)).ToArray();
        if (targets.Length == 0) return true;
        var ownedSet = targets.ToHashSet();

        foreach (var box in targets)
        {
            // 仅在 Owner 尚未指向桌面宿主或 Explorer 重建宿主后设置 GWLP_HWNDPARENT，使 Win+D 时窗口留在桌面上且不高频触发跨进程重排。
            if (GetWindowLongPtrW(box, -8) != host)
                SetWindowLongPtrW(box, -8, host);
            if (IsIconic(box) || !IsWindowVisible(box))
                ShowWindow(box, 4); // SW_SHOWNOACTIVATE
        }

        // 从 host 向上查找第一个普通非最小化、非 TopMost 窗口；若上方全是 TopMost 窗口，则插在最靠下的 TopMost 窗口之后，绝不使用 HWND_TOP(0)。
        var insertAfter = HwndNotTopMost;
        var lastTopMost = (nint)0;
        var cursor = GetWindow(host, 3); // GW_HWNDPREV
        var seen = new HashSet<nint>();
        while (cursor != 0 && seen.Add(cursor))
        {
            if (!ownedSet.Contains(cursor) && IsWindowVisible(cursor) && !IsIconic(cursor))
            {
                var exStyle = GetWindowLong(cursor, -20);
                if ((exStyle & 0x0008) != 0) // WS_EX_TOPMOST
                {
                    lastTopMost = cursor;
                }
                else
                {
                    insertAfter = cursor;
                    break;
                }
            }
            cursor = GetWindow(cursor, 3);
        }
        if (insertAfter == HwndNotTopMost && lastTopMost != 0)
            insertAfter = lastTopMost;

        // Z-Order 短路检查：如果所有目标窗口已经按预期顺序紧贴在 host 上方，不调用 SetWindowPos，杜绝拖动闪烁。
        if (IsAlreadyOrderedAboveHost(host, targets, ownedSet))
            return true;

        var anchor = insertAfter;
        foreach (var box in targets)
        {
            // 正在拖动或缩放的窗口保持其当前手势位置，仅调整其余兄弟窗口，防止打断系统拖拽循环。
            if (box != interacting)
            {
                if (!SetWindowPos(box, anchor, 0, 0, 0, 0, SwpNoMoveNoSizeNoActivate))
                    return false;
            }
            anchor = box;
        }
        return true;
    }

    private static bool IsAlreadyOrderedAboveHost(nint host, nint[] targets, HashSet<nint> ownedSet)
    {
        // 从 host 向上紧邻的可见窗口应当正好是 targets 的逆序（画布最贴近 host，小组件在最上方），中间不能夹杂普通应用窗口。
        var index = targets.Length - 1;
        var cursor = GetWindow(host, 3);
        var seen = new HashSet<nint>();
        while (cursor != 0 && seen.Add(cursor) && index >= 0)
        {
            if (!IsWindowVisible(cursor) || IsIconic(cursor))
            {
                cursor = GetWindow(cursor, 3);
                continue;
            }
            if (cursor == targets[index])
            {
                index--;
                cursor = GetWindow(cursor, 3);
                continue;
            }
            // 若在 targets 之间或紧贴 host 上方插进了非 QBox 的非 TopMost 窗口，则需重排。
            if (!ownedSet.Contains(cursor) && (GetWindowLong(cursor, -20) & 0x0008) == 0)
                return false;
            return false;
        }
        return index < 0;
    }

    public static void MarkAsToolWindow(nint hwnd)
    {
        if (hwnd == 0) return;
        const int gwlExStyle = -20;
        const int wsExToolWindow = 0x00000080;
        const int wsExAppWindow = 0x00040000;
        var exStyle = GetWindowLong(hwnd, gwlExStyle);
        var next = (exStyle | wsExToolWindow) & ~wsExAppWindow;
        if (next != exStyle) SetWindowLong(hwnd, gwlExStyle, next);
    }

    public void Dispose()
    {
        if (_hook != 0) UnhookWinEvent(_hook);
        GC.KeepAlive(_event);
    }

    private delegate void WinEvent(nint hook, uint eventType, nint window, int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEvent callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegisterWindowMessageW(string message);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint window, int index, int value);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtrW(nint window, int index);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtrW(nint window, int index, nint value);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
