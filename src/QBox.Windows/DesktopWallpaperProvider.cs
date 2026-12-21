using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace QBox.Windows;

public enum DesktopWallpaperPosition
{
    Center = 0,
    Tile = 1,
    Stretch = 2,
    Fit = 3,
    Fill = 4,
    Span = 5
}

public readonly record struct WallpaperRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
}

public readonly record struct WallpaperPlacement(double Left, double Top, double Width, double Height);

public sealed record DesktopMonitorDevice(string DeviceId, WallpaperRect Bounds);

public sealed record DesktopMonitorWallpaper(string MonitorId, WallpaperRect Bounds, string? ImagePath);

public sealed record DesktopWallpaperSnapshot(
    IReadOnlyList<DesktopMonitorWallpaper> Monitors,
    DesktopWallpaperPosition Position,
    uint BackgroundColorRef,
    WallpaperRect VirtualBounds)
{
    public (byte R, byte G, byte B) BackgroundRgb =>
        ((byte)(BackgroundColorRef & 0xFF), (byte)((BackgroundColorRef >> 8) & 0xFF), (byte)((BackgroundColorRef >> 16) & 0xFF));

    /// <summary>
    /// 根据屏幕物理矩形匹配最契合的显示器壁纸路径（优先最大交集面积）。
    /// </summary>
    public string? FindImageForMonitor(int left, int top, int right, int bottom)
    {
        DesktopMonitorWallpaper? best = null;
        long bestArea = 0;
        foreach (var monitor in Monitors)
        {
            var ix1 = Math.Max(left, monitor.Bounds.Left);
            var iy1 = Math.Max(top, monitor.Bounds.Top);
            var ix2 = Math.Min(right, monitor.Bounds.Right);
            var iy2 = Math.Min(bottom, monitor.Bounds.Bottom);
            if (ix2 <= ix1 || iy2 <= iy1) continue;
            var area = (long)(ix2 - ix1) * (iy2 - iy1);
            if (area > bestArea)
            {
                bestArea = area;
                best = monitor;
            }
        }
        return best?.ImagePath ?? Monitors.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.ImagePath))?.ImagePath;
    }
}

/// <summary>
/// 通过 Windows Shell IDesktopWallpaper 读取各屏幕当前壁纸、排版模式与纯色背景，
/// 供桌面画布在不隐藏原生 SysListView32 的前提下进行像素级背景覆盖。
/// </summary>
[SupportedOSPlatform("windows")]
public static class DesktopWallpaperProvider
{
    private const uint SpiGetDeskWallpaper = 0x0073;
    private static readonly Guid ClsidDesktopWallpaper = new("C2CF3110-460E-4FC1-B9D0-8A1C0C9CC4BD");

    /// <summary>
    /// 仅枚举各显示器的设备路径与物理矩形，不读取壁纸文件或触发背景加载。
    /// </summary>
    public static IReadOnlyList<DesktopMonitorDevice> EnumerateMonitorDevices()
    {
        IDesktopWallpaper? com = null;
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidDesktopWallpaper);
            if (type != null) com = Activator.CreateInstance(type) as IDesktopWallpaper;
            return com == null ? [] : EnumerateDevices(com);
        }
        catch (COMException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
        catch (InvalidCastException) { return []; }
        finally
        {
            if (com != null) Marshal.ReleaseComObject(com);
        }
    }

    private static List<DesktopMonitorDevice> EnumerateDevices(IDesktopWallpaper com)
    {
        var devices = new List<DesktopMonitorDevice>();
        if (com.GetMonitorDevicePathCount(out var count) < 0) return devices;
        for (uint i = 0; i < count; i++)
        {
            if (com.GetMonitorDevicePathAt(i, out var id) < 0 || string.IsNullOrEmpty(id)) continue;
            if (com.GetMonitorRECT(id, out var rect) < 0) continue;
            devices.Add(new DesktopMonitorDevice(id, new(rect.Left, rect.Top, rect.Right, rect.Bottom)));
        }
        return devices;
    }

    public static DesktopWallpaperSnapshot Capture()
    {
        var monitors = new List<DesktopMonitorWallpaper>();
        var position = DesktopWallpaperPosition.Fill;
        var bgColor = ReadSysBackgroundColor();
        IDesktopWallpaper? com = null;
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidDesktopWallpaper);
            if (type != null) com = Activator.CreateInstance(type) as IDesktopWallpaper;
            if (com != null)
            {
                if (com.GetPosition(out var pos) >= 0) position = pos;
                if (com.GetBackgroundColor(out var color) >= 0) bgColor = color;
                foreach (var device in EnumerateDevices(com))
                {
                    string? path = null;
                    if (com.GetWallpaper(device.DeviceId, out var wp) >= 0 && !string.IsNullOrWhiteSpace(wp) && File.Exists(wp))
                        path = wp;
                    monitors.Add(new DesktopMonitorWallpaper(device.DeviceId, device.Bounds, path));
                }
                if (monitors.Count == 0 && com.GetWallpaper(null, out var single) >= 0 &&
                    !string.IsNullOrWhiteSpace(single) && File.Exists(single))
                {
                    monitors.Add(new DesktopMonitorWallpaper("", new(0, 0, 0, 0), single));
                }
            }
        }
        catch (COMException) { }
        catch (UnauthorizedAccessException) { }
        catch (InvalidCastException) { }
        finally
        {
            if (com != null) Marshal.ReleaseComObject(com);
        }

        if (monitors.Count == 0 || monitors.All(m => string.IsNullOrWhiteSpace(m.ImagePath)))
        {
            var fallback = ReadSpiWallpaper();
            if (!string.IsNullOrWhiteSpace(fallback))
            {
                if (monitors.Count == 0)
                    monitors.Add(new DesktopMonitorWallpaper("", new(0, 0, 0, 0), fallback));
                else
                    monitors = monitors.Select(m => m with { ImagePath = m.ImagePath ?? fallback }).ToList();
            }
        }

        var virtualBounds = monitors.Count > 0 && monitors.Any(m => m.Bounds.Width > 0)
            ? new WallpaperRect(
                monitors.Where(m => m.Bounds.Width > 0).Min(m => m.Bounds.Left),
                monitors.Where(m => m.Bounds.Width > 0).Min(m => m.Bounds.Top),
                monitors.Where(m => m.Bounds.Width > 0).Max(m => m.Bounds.Right),
                monitors.Where(m => m.Bounds.Width > 0).Max(m => m.Bounds.Bottom))
            : new WallpaperRect(0, 0, 0, 0);

        return new DesktopWallpaperSnapshot(monitors, position, bgColor, virtualBounds);
    }

    private static string? ReadSpiWallpaper()
    {
        var sb = new StringBuilder(520);
        return SystemParametersInfoW(SpiGetDeskWallpaper, (uint)sb.Capacity, sb, 0) &&
            sb.Length > 0 && File.Exists(sb.ToString()) ? sb.ToString() : null;
    }

    private static uint ReadSysBackgroundColor() => GetSysColor(1); // COLOR_DESKTOP = 1

    /// <summary>
    /// 计算壁纸在画布局部 DIP 坐标系中的目标矩形（已对齐任务栏偏移与屏幕 DPI）。
    /// </summary>
    public static WallpaperPlacement ComputePlacement(
        DesktopWallpaperPosition position,
        int pixelWidth, int pixelHeight,
        int screenLeft, int screenTop, int screenWidth, int screenHeight,
        int workLeft, int workTop,
        int virtualLeft, int virtualTop, int virtualWidth, int virtualHeight,
        double scale)
    {
        var targetLeft = position == DesktopWallpaperPosition.Span && virtualWidth > 0 ? virtualLeft : screenLeft;
        var targetTop = position == DesktopWallpaperPosition.Span && virtualHeight > 0 ? virtualTop : screenTop;
        var targetW = (position == DesktopWallpaperPosition.Span && virtualWidth > 0 ? virtualWidth : screenWidth) / scale;
        var targetH = (position == DesktopWallpaperPosition.Span && virtualHeight > 0 ? virtualHeight : screenHeight) / scale;
        var offsetX = (targetLeft - workLeft) / scale;
        var offsetY = (targetTop - workTop) / scale;

        if (position == DesktopWallpaperPosition.Stretch)
            return new WallpaperPlacement(offsetX, offsetY, targetW, targetH);

        if (position == DesktopWallpaperPosition.Center)
        {
            var w = pixelWidth / scale;
            var h = pixelHeight / scale;
            return new WallpaperPlacement(offsetX + (targetW - w) / 2, offsetY + (targetH - h) / 2, w, h);
        }

        var imgW = (double)pixelWidth;
        var imgH = (double)pixelHeight;
        var ratio = position == DesktopWallpaperPosition.Fit
            ? Math.Min(targetW / imgW, targetH / imgH)
            : Math.Max(targetW / imgW, targetH / imgH); // Fill 与 Span 均按等比铺满裁剪
        var drawnW = imgW * ratio;
        var drawnH = imgH * ratio;
        return new WallpaperPlacement(offsetX + (targetW - drawnW) / 2, offsetY + (targetH - drawnH) / 2, drawnW, drawnH);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopWallpaper
    {
        [PreserveSig] int SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorID, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
        [PreserveSig] int GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorID, [MarshalAs(UnmanagedType.LPWStr)] out string wallpaper);
        [PreserveSig] int GetMonitorDevicePathAt(uint monitorIndex, [MarshalAs(UnmanagedType.LPWStr)] out string monitorID);
        [PreserveSig] int GetMonitorDevicePathCount(out uint count);
        [PreserveSig] int GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitorID, out NativeRect displayRect);
        [PreserveSig] int SetBackgroundColor(uint color);
        [PreserveSig] int GetBackgroundColor(out uint color);
        [PreserveSig] int SetPosition(DesktopWallpaperPosition position);
        [PreserveSig] int GetPosition(out DesktopWallpaperPosition position);
        [PreserveSig] int SetSlideshow(nint items);
        [PreserveSig] int GetSlideshow(out nint items);
        [PreserveSig] int SetSlideshowOptions(int options, uint slideshowTick);
        [PreserveSig] int GetSlideshowOptions(out int options, out uint slideshowTick);
        [PreserveSig] int AdvanceSlideshow([MarshalAs(UnmanagedType.LPWStr)] string? monitorID, int direction);
        [PreserveSig] int GetStatus(out int state);
        [PreserveSig] int Enable([MarshalAs(UnmanagedType.Bool)] bool enable);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, StringBuilder pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    private static extern uint GetSysColor(int nIndex);
}
