using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace QBox.Desktop.Organization;

internal sealed class DesktopBackgroundInput : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Func<Point, bool> _isBlankDesktop;
    private readonly Action _toggle;
    private readonly HookCallback _callback;
    private Point _lastClick;
    private uint _clickAt;
    private bool _mayDoubleClick;
    private nint _hook;

    internal DesktopBackgroundInput(Dispatcher dispatcher, Func<Point, bool> isBlankDesktop, Action toggle)
    {
        _dispatcher = dispatcher;
        _isBlankDesktop = isBlankDesktop;
        _toggle = toggle;
        _callback = Observe;
        _hook = SetWindowsHookExW(14, _callback, GetModuleHandleW(null), 0);
    }

    private nint Observe(int code, nint wp, nint lp)
    {
        if (code >= 0 && (int)wp == 0x0201)
        {
            var packet = Marshal.PtrToStructure<MousePacket>(lp);
            var point = new Point(packet.X, packet.Y);
            var candidate = _mayDoubleClick && unchecked(packet.Time - _clickAt) <= GetDoubleClickTime() &&
                Math.Abs(point.X - _lastClick.X) <= GetSystemMetrics(36) / 2 &&
                Math.Abs(point.Y - _lastClick.Y) <= GetSystemMetrics(37) / 2;
            var blank = _isBlankDesktop(point);
            _mayDoubleClick = blank && !candidate;
            _lastClick = point;
            _clickAt = packet.Time;
            if (blank && candidate)
                _dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (_hook != 0) _toggle(); });
        }
        // 桌面绘制、框选和菜单交给 Explorer，钩子只观察 QBox 的空白双击快捷操作。
        return CallNextHookEx(_hook, code, wp, lp);
    }

    public void Dispose()
    {
        if (_hook == 0) return;
        UnhookWindowsHookEx(_hook);
        _hook = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct MousePacket
    {
        public readonly int X, Y;
        public readonly uint Data, Flags, Time;
        public readonly nuint ExtraInfo;
    }

    private delegate nint HookCallback(int code, nint wp, nint lp);
    [DllImport("user32.dll")] private static extern nint SetWindowsHookExW(int kind, HookCallback callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint wp, nint lp);
    [DllImport("user32.dll")] private static extern uint GetDoubleClickTime();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
}
