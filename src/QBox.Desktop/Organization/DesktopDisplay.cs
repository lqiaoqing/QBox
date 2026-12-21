using System.Runtime.InteropServices;
using QBox.Core.Organization;
using QBox.Windows;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

internal sealed record DesktopDisplayEntry(
    Screen Screen,
    DesktopMonitorGeometry Geometry,
    bool IsPrimary,
    FenceBounds Bounds,
    FenceBounds WorkArea,
    double Scale,
    string? DeviceId);

internal sealed record DesktopDisplaySnapshot(
    IReadOnlyList<DesktopDisplayEntry> Entries,
    IReadOnlyList<DesktopMonitorGeometry> Geometries,
    DesktopDisplayEntry? Primary)
{
    public DesktopDisplayEntry? FindByName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null :
        Entries.FirstOrDefault(e => e.Screen.DeviceName.Equals(name, StringComparison.OrdinalIgnoreCase));

    public string? DeviceIdFor(Screen screen) => FindByName(screen.DeviceName)?.DeviceId;

    public DesktopDisplayEntry? Match(string? monitorName, string? deviceId, out DesktopMonitorMatch match,
        DesktopDisplayEntry? nativeFallback = null)
    {
        match = DesktopPlacement.MatchMonitor(Geometries, monitorName, deviceId, nativeFallback?.Geometry);
        return match.Monitor == null ? null : FindByName(match.Monitor.Name);
    }

    public string TopologySignature => string.Join("|", Entries
        .OrderBy(e => e.Screen.DeviceName, StringComparer.OrdinalIgnoreCase)
        .Select(e => $"{e.Screen.DeviceName}:{e.IsPrimary}:{e.Bounds.Left},{e.Bounds.Top},{e.Bounds.Right},{e.Bounds.Bottom}:" +
                     $"{e.WorkArea.Left},{e.WorkArea.Top},{e.WorkArea.Right},{e.WorkArea.Bottom}:{e.Scale:0.###}:" +
                     $"{DesktopPlacement.ShortDeviceCode(e.DeviceId)}"));
}

internal static class DesktopDisplay
{
    /// <summary>
    /// 采集单次刷新共用的屏幕快照。仅在屏幕物理边界与 IDesktopWallpaper 设备矩形完全一致且一一对应时关联设备身份；
    /// 矩形仅用于本次关联，不作为永久身份。
    /// </summary>
    internal static DesktopDisplaySnapshot CaptureSnapshot()
    {
        var screens = Screen.AllScreens;
        var devices = DesktopWallpaperProvider.EnumerateMonitorDevices();

        // 同一物理矩形若对应多块屏或多个设备路径，或同一设备路径重复出现，均不建立绑定。
        var deviceCountById = devices
            .GroupBy(d => d.DeviceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var devicesByRect = devices
            .GroupBy(d => d.Bounds)
            .ToDictionary(g => g.Key, g => g.ToArray());
        var screenCountByRect = screens
            .Select(s => new WallpaperRect(s.Bounds.Left, s.Bounds.Top, s.Bounds.Right, s.Bounds.Bottom))
            .GroupBy(r => r)
            .ToDictionary(g => g.Key, g => g.Count());

        var entries = new List<DesktopDisplayEntry>(screens.Length);
        var geometries = new List<DesktopMonitorGeometry>(screens.Length);
        DesktopDisplayEntry? primary = null;

        foreach (var screen in screens)
        {
            var rect = new WallpaperRect(screen.Bounds.Left, screen.Bounds.Top, screen.Bounds.Right, screen.Bounds.Bottom);
            string? deviceId = null;
            if (screenCountByRect.GetValueOrDefault(rect) == 1 &&
                devicesByRect.TryGetValue(rect, out var matchedDevices) &&
                matchedDevices.Length == 1 &&
                deviceCountById.GetValueOrDefault(matchedDevices[0].DeviceId) == 1)
            {
                deviceId = matchedDevices[0].DeviceId;
            }

            var bounds = new FenceBounds(screen.Bounds.Left, screen.Bounds.Top, screen.Bounds.Right, screen.Bounds.Bottom);
            var workArea = new FenceBounds(screen.WorkingArea.Left, screen.WorkingArea.Top, screen.WorkingArea.Right, screen.WorkingArea.Bottom);
            var scale = Dpi(screen);
            var geometry = new DesktopMonitorGeometry(screen.DeviceName, workArea, scale, deviceId, bounds, screen.Primary);
            var entry = new DesktopDisplayEntry(screen, geometry, screen.Primary, bounds, workArea, scale, deviceId);
            entries.Add(entry);
            geometries.Add(geometry);
            if (screen.Primary) primary = entry;
        }

        primary ??= entries.FirstOrDefault();
        return new DesktopDisplaySnapshot(entries, geometries, primary);
    }

    internal static string? DeviceIdFor(Screen screen, DesktopDisplaySnapshot? snapshot = null) =>
        (snapshot ?? CaptureSnapshot()).DeviceIdFor(screen);

    internal static DesktopMonitorGeometry Geometry(Screen screen, string? deviceId = null)
    {
        var area = screen.WorkingArea;
        var b = screen.Bounds;
        return new(screen.DeviceName, new(area.Left, area.Top, area.Right, area.Bottom), Dpi(screen),
            deviceId, new(b.Left, b.Top, b.Right, b.Bottom), screen.Primary);
    }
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

    [StructLayout(LayoutKind.Sequential)] private readonly record struct Point(int X, int Y);
    [DllImport("user32.dll")] private static extern nint GetParent(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out FenceBounds rect);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint LoadCursorW(nint instance, nint name);
    [DllImport("user32.dll")] private static extern nint SetCursor(nint cursor);
}
