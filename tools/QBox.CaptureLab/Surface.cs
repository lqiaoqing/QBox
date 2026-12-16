using System;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;

// 负高度 DIB 与虚拟桌面都从左上角开始。DC 和位图仅由创建它们的 UI 线程使用。
internal sealed class Surface : IDisposable
{
    private nint dc, bitmap, previous;
    internal int Width { get; }
    internal int Height { get; }
    internal Graphics Draw() => Graphics.FromHdc(dc);
    internal Color GetPixel(int x, int y)
    {
        if ((uint)x >= Width || (uint)y >= Height) throw new ArgumentOutOfRangeException();
        var value = GetPixel(dc, x, y);
        return Color.FromArgb((int)value & 255, (int)(value >> 8) & 255, (int)(value >> 16) & 255);
    }

    internal Surface(int width, int height)
    {
        Width = width;
        Height = height;
        var info = new Header { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        try
        {
            dc = CreateCompatibleDC(0);
            if (dc == 0) throw new Win32Exception();
            bitmap = CreateDIBSection(dc, ref info, 0, out _, 0, 0);
            if (bitmap == 0) throw new Win32Exception();
            previous = SelectObject(dc, bitmap);
            if (previous == 0) throw new Win32Exception();
        }
        catch { Dispose(); throw; }
    }

    internal static Surface Grab(Rectangle bounds)
    {
        var result = new Surface(bounds.Width, bounds.Height);
        var screen = GetDC(0);
        try
        {
            if (screen == 0 || !BitBlt(result.dc, 0, 0, bounds.Width, bounds.Height,
                screen, bounds.X, bounds.Y, 0x40CC0020)) throw new Win32Exception();
            return result;
        }
        catch { result.Dispose(); throw; }
        finally { if (screen != 0) ReleaseDC(0, screen); }
    }

    internal void Paint(Graphics destination, Rectangle r)
    {
        var target = destination.GetHdc();
        try { Copy(target, r); }
        finally { destination.ReleaseHdc(target); }
    }

    private void Copy(nint target, Rectangle r)
    {
        if (r.Width > 0 && r.Height > 0 && !BitBlt(target, r.X, r.Y, r.Width, r.Height, dc, r.X, r.Y, 0xCC0020))
            throw new Win32Exception();
    }

    internal void Restore(Surface source, Region? dirty)
    {
        var bounds = new Rectangle(0, 0, Width, Height);
        if (dirty == null) { source.Copy(dc, bounds); return; }
        using var identity = new System.Drawing.Drawing2D.Matrix();
        foreach (var part in dirty.GetRegionScans(identity))
            source.Copy(dc, Rectangle.Intersect(bounds, Rectangle.Round(part)));
    }

    internal void Zoom(Graphics destination, Point cursor, int x, int y)
    {
        var target = destination.GetHdc();
        try
        {
            // 屏幕边缘不足 15 像素时仅放大可用区域，中心始终是指针所在像素。
            var r = Rectangle.Intersect(new Rectangle(0, 0, Width, Height),
                new Rectangle(cursor.X - 7, cursor.Y - 7, 15, 15));
            SetStretchBltMode(target, 3);
            if (!StretchBlt(target, x + (r.X - cursor.X + 7) * 10, y + (r.Y - cursor.Y + 7) * 10,
                r.Width * 10, r.Height * 10, dc, r.X, r.Y, r.Width, r.Height, 0xCC0020))
                throw new Win32Exception();
        }
        finally { destination.ReleaseHdc(target); }
    }

    public void Dispose()
    {
        if (previous != 0) SelectObject(dc, previous);
        if (bitmap != 0) DeleteObject(bitmap);
        if (dc != 0) DeleteDC(dc);
        dc = bitmap = previous = 0;
    }

    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct Header { public int Size, Width, Height; public ushort Planes, Bits; }
    [DllImport("user32", SetLastError = true)] private static extern nint GetDC(nint window);
    [DllImport("user32")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32", SetLastError = true)] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32", SetLastError = true)] private static extern nint CreateDIBSection(nint dc, ref Header info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32", SetLastError = true)] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] private static extern uint GetPixel(nint dc, int x, int y);
    [DllImport("gdi32")] private static extern int SetStretchBltMode(nint dc, int mode);
    [DllImport("gdi32", SetLastError = true)] private static extern bool BitBlt(nint target, int x, int y, int width, int height, nint src, int sx, int sy, uint op);
    [DllImport("gdi32", SetLastError = true)] private static extern bool StretchBlt(nint target, int x, int y, int width, int height, nint src, int sx, int sy, int sw, int sh, uint op);
}
