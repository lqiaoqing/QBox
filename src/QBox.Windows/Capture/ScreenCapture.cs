using System.Runtime.InteropServices;
using QBox.Core.Capture;

namespace QBox.Windows.Capture;

/// <summary>
/// 冻结桌面时采集的光标图像及其在虚拟桌面中的坐标。
/// </summary>
public sealed record CapturedCursor(int X, int Y, int Width, int Height, byte[] BgraPixels);

/// <summary>
/// 桌面顶层窗口句柄及其在虚拟桌面内的无阴影边框。
/// </summary>
public readonly record struct CaptureWindowTarget(nint Hwnd, CaptureRect Bounds);

/// <summary>
/// 冻结全屏快照，包含 BGRA 像素缓冲、桌面顶层窗口边框与可选光标图层。
/// </summary>
public sealed class CapturedScreen
{
    public int VirtualLeft { get; }
    public int VirtualTop { get; }
    public int Width { get; }
    public int Height { get; }
    public int Stride => Width * 4;
    public byte[] BgraPixels { get; }
    public CapturedCursor? Cursor { get; }
    public IReadOnlyList<CaptureWindowTarget> Windows { get; }

    public CapturedScreen(
        int virtualLeft,
        int virtualTop,
        int width,
        int height,
        byte[] bgraPixels,
        CapturedCursor? cursor,
        IReadOnlyList<CaptureWindowTarget> windows)
    {
        VirtualLeft = virtualLeft;
        VirtualTop = virtualTop;
        Width = width;
        Height = height;
        BgraPixels = bgraPixels;
        Cursor = cursor;
        Windows = windows;
    }

    public (byte R, byte G, byte B) GetPixel(int localX, int localY)
    {
        var x = Math.Clamp(localX, 0, Width - 1);
        var y = Math.Clamp(localY, 0, Height - 1);
        var offset = (y * Width + x) * 4;
        return (BgraPixels[offset + 2], BgraPixels[offset + 1], BgraPixels[offset]);
    }
}

/// <summary>
/// Win32 虚拟桌面冻结截屏、窗口边框探测与光标微调。
/// </summary>
public static class ScreenCapture
{
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const uint Srccopy = 0x00CC0020;
    private const uint Captureblt = 0x40000000;
    private const int DwmwaExtendedFrameBounds = 9;
    private const int DwmwaCloaked = 14;
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const uint CursorShowing = 0x00000001;
    private const uint DiNormal = 0x0003;

    public static CapturedScreen CaptureAllScreens()
    {
        var vx = GetSystemMetrics(SmXVirtualScreen);
        var vy = GetSystemMetrics(SmYVirtualScreen);
        var vw = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var vh = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));

        var windows = EnumerateWindowBounds(vx, vy, vw, vh);
        var cursor = TryCaptureCursor(vx, vy, vw, vh);
        var pixels = CaptureDesktopPixels(vx, vy, vw, vh);
        return new CapturedScreen(vx, vy, vw, vh, pixels, cursor, windows);
    }

    public static void MoveCursorBy(int dx, int dy)
    {
        if (GetCursorPos(out var pt))
            SetCursorPos(pt.X + dx, pt.Y + dy);
    }

    public static (int X, int Y) GetCursorPosition() =>
        GetCursorPos(out var pt) ? (pt.X, pt.Y) : (0, 0);

    /// <summary>
    /// 在指定顶层窗口内收集包含屏幕坐标的可见子窗口（含渲染宿主子窗口）及其最小命中的子句柄。
    /// </summary>
    public static nint FindChildTargetsAt(
        nint parentHwnd,
        int screenX,
        int screenY,
        int virtualLeft,
        int virtualTop,
        int screenWidth,
        int screenHeight,
        List<CaptureRect> childBounds)
    {
        if (parentHwnd == 0) return 0;
        nint bestHwnd = 0;
        var bestArea = long.MaxValue;
        EnumChildWindows(parentHwnd, (child, _) =>
        {
            if (!IsWindowVisible(child)) return true;
            if (!GetWindowRect(child, out var r)) return true;
            if (screenX < r.Left || screenX >= r.Right || screenY < r.Top || screenY >= r.Bottom) return true;
            var local = new CaptureRect(r.Left - virtualLeft, r.Top - virtualTop, r.Right - r.Left, r.Bottom - r.Top)
                .ClampTo(0, 0, screenWidth, screenHeight);
            if (local.Width >= 8 && local.Height >= 8)
            {
                childBounds.Add(local);
                var area = (long)local.Width * local.Height;
                if (area < bestArea)
                {
                    bestArea = area;
                    bestHwnd = child;
                }
            }
            return true;
        }, 0);
        return bestHwnd;
    }

    private static byte[] CaptureDesktopPixels(int vx, int vy, int vw, int vh)
    {
        var screenDc = GetDC(0);
        if (screenDc == 0) return new byte[vw * vh * 4];
        var memDc = CreateCompatibleDC(screenDc);
        var bitmap = CreateCompatibleBitmap(screenDc, vw, vh);
        var oldBitmap = SelectObject(memDc, bitmap);
        try
        {
            BitBlt(memDc, 0, 0, vw, vh, screenDc, vx, vy, Srccopy | Captureblt);
            var info = new BitmapInfo
            {
                bmiHeader = new BitmapInfoHeader
                {
                    biSize = Marshal.SizeOf<BitmapInfoHeader>(),
                    biWidth = vw,
                    biHeight = -vh, // top-down 与 WPF Bgra32 内存布局一致
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };
            var pixels = new byte[vw * vh * 4];
            GetDIBits(memDc, bitmap, 0, (uint)vh, pixels, ref info, 0);
            return pixels;
        }
        finally
        {
            if (oldBitmap != 0) SelectObject(memDc, oldBitmap);
            if (bitmap != 0) DeleteObject(bitmap);
            if (memDc != 0) DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }
    }

    private static CapturedCursor? TryCaptureCursor(int vx, int vy, int vw, int vh)
    {
        var ci = new CursorInfo { cbSize = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref ci) || (ci.flags & CursorShowing) == 0 || ci.hCursor == 0)
            return null;

        var iconCopy = CopyIcon(ci.hCursor);
        if (iconCopy == 0) return null;
        try
        {
            if (!GetIconInfo(iconCopy, out var iconInfo)) return null;
            if (iconInfo.hbmColor != 0) DeleteObject(iconInfo.hbmColor);
            if (iconInfo.hbmMask != 0) DeleteObject(iconInfo.hbmMask);

            var drawX = ci.ptScreenPos.X - iconInfo.xHotspot - vx;
            var drawY = ci.ptScreenPos.Y - iconInfo.yHotspot - vy;
            const int size = 32;
            if (drawX + size <= 0 || drawY + size <= 0 || drawX >= vw || drawY >= vh)
                return null;

            var screenDc = GetDC(0);
            if (screenDc == 0) return null;
            var memDc = CreateCompatibleDC(screenDc);
            var dibInfo = new BitmapInfo
            {
                bmiHeader = new BitmapInfoHeader
                {
                    biSize = Marshal.SizeOf<BitmapInfoHeader>(),
                    biWidth = size,
                    biHeight = -size,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };
            var dib = CreateDIBSection(memDc, ref dibInfo, 0, out var bitsPtr, 0, 0);
            var old = SelectObject(memDc, dib);
            try
            {
                if (dib == 0 || bitsPtr == 0) return null;
                DrawIconEx(memDc, 0, 0, iconCopy, size, size, 0, 0, DiNormal);
                var pixels = new byte[size * size * 4];
                Marshal.Copy(bitsPtr, pixels, 0, pixels.Length);
                return new CapturedCursor(drawX, drawY, size, size, pixels);
            }
            finally
            {
                if (old != 0) SelectObject(memDc, old);
                if (dib != 0) DeleteObject(dib);
                if (memDc != 0) DeleteDC(memDc);
                ReleaseDC(0, screenDc);
            }
        }
        finally
        {
            DestroyIcon(iconCopy);
        }
    }

    public static IReadOnlyList<CaptureWindowTarget> EnumerateWindowBounds(int vx, int vy, int vw, int vh)
    {
        var results = new List<CaptureWindowTarget>();
        var currentPid = (uint)Environment.ProcessId;
        EnumWindows((hwnd, lParam) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            _ = GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == currentPid) return true;

            // 跳过透明鼠标穿透层（如桌面特效/悬浮提示壳），避免挡住下方真实窗口。
            if ((GetWindowLongPtrW(hwnd, GwlExStyle) & WsExTransparent) != 0)
                return true;

            if (DwmGetWindowAttribute(hwnd, DwmwaCloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            var className = new char[64];
            var classLen = GetClassNameW(hwnd, className, className.Length);
            if (classLen > 0)
            {
                var cls = new string(className, 0, classLen);
                if (cls is "Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow")
                {
                    // 跳过桌面底图壳窗（全屏兜底已存在），避免遮盖或误判。
                    if (cls is "Progman" or "WorkerW") return true;
                }
            }

            NativeRect rect;
            if (DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, out rect, Marshal.SizeOf<NativeRect>()) != 0)
            {
                if (!GetWindowRect(hwnd, out rect)) return true;
            }

            var bounds = new CaptureRect(rect.Left - vx, rect.Top - vy, rect.Right - rect.Left, rect.Bottom - rect.Top)
                .ClampTo(0, 0, vw, vh);
            if (bounds.Width >= 8 && bounds.Height >= 8)
                results.Add(new CaptureWindowTarget(hwnd, bounds));
            return true;
        }, 0);
        return results;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int cbSize;
        public uint flags;
        public nint hCursor;
        public NativePoint ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleBitmap(nint hdc, int cx, int cy);
    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint hdc, ref BitmapInfo pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint ho);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(nint hdc, int x, int y, int cx, int cy, nint hdcSrc, int x1, int y1, uint rop);
    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(nint hdc, nint hbm, uint start, uint lines, [Out] byte[] bits, ref BitmapInfo lpbmi, uint usage);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CursorInfo pci);
    [DllImport("user32.dll")]
    private static extern nint CopyIcon(nint hIcon);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(nint hIcon, out IconInfo piconinfo);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DrawIconEx(nint hdc, int xLeft, int yTop, nint hIcon, int cxWidth, int cyWidth, uint stepIfAniCur, nint hbrFlickerFreeDraw, uint diFlags);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint hwndParent, EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hwnd, [Out] char[] lpClassName, int nMaxCount);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll")]
    private static extern nint GetWindowLongPtrW(nint hwnd, int nIndex);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out NativeRect pvAttribute, int cbAttribute);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
}
