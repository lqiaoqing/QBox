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
}
