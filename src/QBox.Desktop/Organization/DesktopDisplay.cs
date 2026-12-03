using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using QBox.Core.Organization;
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

    internal static void Place(nint handle, int x, int y, int width, int height) =>
        SetWindowPos(handle, 0, x, y, width, height, 0x0014);

    internal static void UpdateFrame(nint handle) =>
        SetWindowPos(handle, 0, 0, 0, 0, 0, 0x0037);

    internal static FenceBounds Bounds(nint handle) => GetWindowRect(handle, out var result) ? result : default;

    internal static DesktopMonitorGeometry Geometry(Screen screen)
    {
        var area = screen.WorkingArea;
        return new(screen.DeviceName, new(area.Left, area.Top, area.Right, area.Bottom), Dpi(screen));
    }

    internal static bool SupportsBackdrop => !SystemParameters.HighContrast && !SystemParameters.IsRemoteSession &&
        RenderCapability.Tier >> 16 != 0 && !Equals(Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1), 0);

    internal static bool EnableBackdrop(Window window, bool dark)
    {
        if (PresentationSource.FromVisual(window) is not HwndSource source || source.CompositionTarget == null) return false;
        if (UsesBasicDisplayDriver(Screen.FromHandle(source.Handle).DeviceName)) return false;
        var mode = dark ? 1 : 0;
        var acrylic = 3;
        var corners = 2;
        _ = DwmSetWindowAttribute(source.Handle, 20, ref mode, sizeof(int));
        _ = DwmSetWindowAttribute(source.Handle, 33, ref corners, sizeof(int));
        if (window.AllowsTransparency) return EnableLegacyBlur(source.Handle, dark);
        var margins = new Margins(-1, -1, -1, -1);
        // Acrylic 需要 DWM 绘制客户区底板，WPF 只在上面绘制格子内容和色调。
        if (DwmExtendFrameIntoClientArea(source.Handle, ref margins) < 0) return false;
        source.CompositionTarget.BackgroundColor = Colors.Transparent;
        if (DwmSetWindowAttribute(source.Handle, 38, ref acrylic, sizeof(int)) == 0) return true;
        return EnableLegacyBlur(source.Handle, dark);
    }

    private static bool UsesBasicDisplayDriver(string deviceName)
    {
        for (uint index = 0; ; index++)
        {
            var device = new DisplayDevice { Size = (uint)Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevicesW(null, index, ref device, 0)) return false;
            if (!device.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase)) continue;
            // MSBDA 也可能报告 WPF 硬件级别 2；其 Acrylic 会返回成功却绘制纯黑。
            const string machine = @"\Registry\Machine\";
            var key = device.RegistryKey.StartsWith(machine, StringComparison.OrdinalIgnoreCase)
                ? "HKEY_LOCAL_MACHINE\\" + device.RegistryKey[machine.Length..] : null;
            return key != null && Registry.GetValue(key, "InfSection", null) is string section &&
                section.Equals("MSBDA", StringComparison.OrdinalIgnoreCase) ||
                device.Description.Contains("Basic Display", StringComparison.OrdinalIgnoreCase) ||
                device.Description.Contains("基本显示", StringComparison.Ordinal);
        }
    }

    private static bool EnableLegacyBlur(nint hwnd, bool dark)
    {
        var accent = new AccentPolicy(4, 2, dark ? 0x7027211C : 0x80FFF5EF, 0);
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<AccentPolicy>());
        try
        {
            Marshal.StructureToPtr(accent, pointer, false);
            var attributes = new CompositionAttribute(19, pointer, Marshal.SizeOf<AccentPolicy>());
            return SetWindowCompositionAttribute(hwnd, ref attributes);
        }
        catch (EntryPointNotFoundException) { return false; }
        finally { Marshal.FreeHGlobal(pointer); }
    }

    [StructLayout(LayoutKind.Sequential)] private readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public uint Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string RegistryKey;
    }
    [StructLayout(LayoutKind.Sequential)] private readonly record struct Margins(int Left, int Right, int Top, int Bottom);
    [StructLayout(LayoutKind.Sequential)] private readonly record struct AccentPolicy(int State, int Flags, uint Color, int Animation);
    [StructLayout(LayoutKind.Sequential)] private readonly record struct CompositionAttribute(int Id, nint Data, nuint Size)
    {
        public CompositionAttribute(int id, nint data, int size) : this(id, data, (nuint)size) { }
    }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out FenceBounds rect);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int data, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref Margins margins);
    [DllImport("user32.dll")] private static extern bool SetWindowCompositionAttribute(nint hwnd, ref CompositionAttribute attributes);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool EnumDisplayDevicesW(string? adapter, uint index, ref DisplayDevice device, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
