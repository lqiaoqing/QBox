using System.Runtime.InteropServices;
using QBox.Core.Organization;
using QBox.Windows;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

internal static class DesktopDisplay
{
    internal static double Dpi(Screen screen)
    {
        var area = screen.Bounds;
        var monitor = MonitorFromPoint(new(area.Left + area.Width / 2, area.Top + area.Height / 2), 2);
        return GetDpiForMonitor(monitor, 0, out var x, out _) >= 0 ? x / 96.0 : 1;
    }

    internal static void Attach(nint handle)
    {
        var defView = NativeDesktopGuard.FindDefView();
        if (defView != 0) DesktopWindowLayer.AttachToDesktop(handle, defView);
    }

    internal static void Detach(nint handle) => DesktopWindowLayer.DetachFromDesktop(handle);

    internal static void Place(nint handle, int x, int y, int width, int height)
    {
        var defView = NativeDesktopGuard.FindDefView();
        if (defView != 0)
        {
            DesktopWindowLayer.AttachToDesktop(handle, defView);
            var (cx, cy) = DesktopWindowLayer.ScreenToDefViewClient(defView, x, y);
            SetWindowPos(handle, 0, cx, cy, width, height, 0x0014 | 0x0200);
            return;
        }
        SetWindowPos(handle, 0, x, y, width, height, 0x0014 | 0x0200);
    }

    internal static void Move(nint handle, int x, int y, int width, int height)
    {
        var parent = GetParent(handle);
        if (parent != 0)
        {
            var (cx, cy) = DesktopWindowLayer.ScreenToDefViewClient(parent, x, y);
            SetWindowPos(handle, 0, cx, cy, width, height, 0x0014 | 0x0200);
            return;
        }
        SetWindowPos(handle, 0, x, y, width, height, 0x0014 | 0x0200); // SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER
    }

    internal static void UpdateFrame(nint handle)
    {
        DesktopWindowLayer.MarkAsToolWindow(handle);
        SetWindowPos(handle, 0, 0, 0, 0, 0, 0x0037);
    }

    internal static FenceBounds Bounds(nint handle) => GetWindowRect(handle, out var result) ? result : default;

    internal static nint ResizeHitTest(nint handle, nint position, bool canResize)
    {
        if (!canResize) return 1;
        var bounds = Bounds(handle);
        var margin = (int)Math.Round(6 * Dpi(Screen.FromHandle(handle)));
        // WM_NCHITTEST 的两个坐标都是有符号值，左侧或上方副屏可能为负。
        var x = unchecked((short)(long)position);
        var y = unchecked((short)((long)position >> 16));
        return (x - bounds.Left < margin ? -1 : bounds.Right - x <= margin ? 1 : 0,
            y - bounds.Top < margin ? -1 : bounds.Bottom - y <= margin ? 1 : 0) switch
        {
            (-1, -1) => 13, (0, -1) => 12, (1, -1) => 14,
            (-1, 0) => 10, (1, 0) => 11, (-1, 1) => 16, (0, 1) => 15, (1, 1) => 17, _ => 1
        };
    }

    internal static bool TrySetResizeCursor(nint cursorMessage)
    {
        // 无边框子窗口自行响应 WM_SETCURSOR，避免 Explorer 的默认处理覆盖缩放光标。
        var resource = unchecked((ushort)(long)cursorMessage) switch
        {
            10 or 11 => 32644, // IDC_SIZEWE
            12 or 15 => 32645, // IDC_SIZENS
            13 or 17 => 32642, // IDC_SIZENWSE
            14 or 16 => 32643, // IDC_SIZENESW
            _ => 0
        };
        if (resource == 0) return false;
        var cursor = LoadCursorW(0, resource);
        if (cursor == 0) return false;
        SetCursor(cursor);
        return true;
    }

    internal static DesktopMonitorGeometry Geometry(Screen screen)
    {
        var area = screen.WorkingArea;
        return new(screen.DeviceName, new(area.Left, area.Top, area.Right, area.Bottom), Dpi(screen));
    }

    [StructLayout(LayoutKind.Sequential)] private readonly record struct Point(int X, int Y);
    [DllImport("user32.dll")] private static extern nint GetParent(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out FenceBounds rect);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint LoadCursorW(nint instance, nint name);
    [DllImport("user32.dll")] private static extern nint SetCursor(nint cursor);
}
