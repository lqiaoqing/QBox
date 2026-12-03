using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace QBox.Windows;

[SupportedOSPlatform("windows")]
public sealed class DesktopWindowLayer : IDisposable
{
    private const uint PositionOnly = 0x0001 | 0x0002 | 0x0010 | 0x0200;
    private readonly WinEvent _event;
    private readonly nint _hook;
    public static int TaskbarCreatedMessage { get; } = RegisterWindowMessageW("TaskbarCreated");

    public DesktopWindowLayer(Action changed)
    {
        _event = (_, _, _, _, _, _, _) => changed();
        _hook = SetWinEventHook(3, 3, 0, _event, 0, 0, 0);
    }

    public bool Arrange(IReadOnlyList<nint> boxes)
    {
        var shell = GetShellWindow();
        if (shell == 0) return false;
        var host = NativeDesktopGuard.FindShellHost();
        if (host == 0 || !IsWindowVisible(host)) return false;

        // 格子放在图标宿主正上方，不更改 Explorer 的父窗口或系统桌面设置。
        var insertAfter = GetWindow(host, 3);
        while (insertAfter != 0 && (boxes.Contains(insertAfter) || !IsWindowVisible(insertAfter)))
            insertAfter = GetWindow(insertAfter, 3);
        if (insertAfter != 0 && (GetWindowLong(insertAfter, -20) & 0x0008) != 0)
            insertAfter = 0;
        foreach (var box in boxes)
        {
            // 将桌面表面注册为 Shell 宿主的拥有窗口，Win+D 不会把它们与普通应用一并收起。
            if (GetWindow(box, 4) != host) SetWindowLongPtrW(box, -8, host);
            if (IsIconic(box) || !IsWindowVisible(box)) ShowWindow(box, 4);
            if (!SetWindowPos(box, insertAfter, 0, 0, 0, 0, PositionOnly)) return false;
            insertAfter = box;
        }
        return true;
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
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtrW(nint window, int index, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegisterWindowMessageW(string message);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
