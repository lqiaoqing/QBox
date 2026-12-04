using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using QBox.Windows;

namespace QBox.Desktop.Organization;

internal sealed class DesktopBackgroundInput : IDisposable
{
    private const int Move = 0x0200, LeftDown = 0x0201, LeftUp = 0x0202, RightUp = 0x0205;
    private readonly Dispatcher _dispatcher;
    private readonly Func<Point, DesktopCanvasWindow?> _canvasAt;
    private readonly HookCallback _callback;
    private readonly nint _defView;
    private DesktopCanvasWindow? _marquee;
    private Point _lastClick;
    private uint _clickAt, _lastMove;
    private bool _mayDoubleClick;
    private nint _hook;

    internal DesktopBackgroundInput(Dispatcher dispatcher, Func<Point, DesktopCanvasWindow?> canvasAt)
    {
        _dispatcher = dispatcher;
        _canvasAt = canvasAt;
        _defView = NativeDesktopGuard.FindDefView();
        _callback = Observe;
        _hook = SetWindowsHookExW(14, _callback, GetModuleHandleW(null), 0);
        if (_hook == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "无法启用桌面空白处交互。");
    }

    private nint Observe(int code, nint wp, nint lp)
    {
        if (code < 0) return CallNextHookEx(_hook, code, wp, lp);
        var message = (int)wp;
        if (message is Move or LeftDown or LeftUp or RightUp)
        {
            var packet = Marshal.PtrToStructure<MousePacket>(lp);
            var point = new Point(packet.X, packet.Y);
            if (message == LeftDown)
            {
                var canvas = Target(packet, point);
                _marquee = canvas;
                var doubleClick = _mayDoubleClick && unchecked(packet.Time - _clickAt) <= GetDoubleClickTime() &&
                    Math.Abs(point.X - _lastClick.X) <= GetSystemMetrics(36) / 2 &&
                    Math.Abs(point.Y - _lastClick.Y) <= GetSystemMetrics(37) / 2;
                _mayDoubleClick = canvas != null && !doubleClick;
                _lastClick = point;
                _clickAt = _lastMove = packet.Time;
                if (canvas != null) Post(() => canvas.BeginBlankSelection(point, doubleClick));
            }
            else if (message == Move && _marquee is { } moving && unchecked(packet.Time - _lastMove) >= 15)
            {
                _lastMove = packet.Time;
                if (Math.Abs(point.X - _lastClick.X) > GetSystemMetrics(36) / 2 ||
                    Math.Abs(point.Y - _lastClick.Y) > GetSystemMetrics(37) / 2) _mayDoubleClick = false;
                Post(() => moving.MoveBlankSelection(point));
            }
            else if (message == LeftUp && _marquee is { } released)
            {
                _marquee = null;
                Post(() => released.EndBlankSelection(point));
            }
            else if (message == RightUp && _marquee == null && Target(packet, point) is { } menuCanvas)
            {
                _mayDoubleClick = false;
                Post(() => menuCanvas.ShowBackgroundMenu(point));
                return 1;
            }
        }
        return CallNextHookEx(_hook, code, wp, lp);
    }

    private DesktopCanvasWindow? Target(MousePacket packet, Point point) =>
        DesktopWindowLayer.IsDesktopBackground(packet.X, packet.Y, _defView) ? _canvasAt(point) : null;

    private void Post(Action handle) => _dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (_hook != 0) handle(); });

    public void Dispose()
    {
        if (_hook == 0) return;
        UnhookWindowsHookEx(_hook);
        _hook = 0;
    }

    // 只观察桌面空白手势，其他窗口的鼠标消息照常传递。
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct MousePacket
    {
        public readonly int X, Y;
        public readonly uint Data, Flags, Time;
        public readonly nuint ExtraInfo;
    }

    private delegate nint HookCallback(int code, nint wp, nint lp);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookExW(int kind, HookCallback callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint wp, nint lp);
    [DllImport("user32.dll")] private static extern uint GetDoubleClickTime();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
}
