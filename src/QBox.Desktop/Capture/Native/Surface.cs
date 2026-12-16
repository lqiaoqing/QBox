using System;
using System.Buffers;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace QBox.Desktop.Capture;

// 负高度 DIB 与虚拟桌面都从左上角开始。DC 和位图仅由创建它们的 UI 线程使用。
internal sealed class Surface : IDisposable
{
    private nint dc, bitmap, previous, pixels;
    private Surface? magnifierPatch;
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
            bitmap = CreateDIBSection(dc, ref info, 0, out pixels, 0, 0);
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

    internal void Load(byte[] data)
    {
        if (data.Length != checked(Width * Height * 4)) throw new ArgumentException(nameof(data));
        if (!GdiFlush()) throw new Win32Exception();
        Marshal.Copy(data, 0, pixels, data.Length);
    }

    internal byte[] Snapshot()
    {
        if (!GdiFlush()) throw new Win32Exception();
        var data = new byte[checked(Width * Height * 4)];
        Marshal.Copy(pixels, data, 0, data.Length);
        // 屏幕 DC 的第四字节没有透明度语义，历史 PNG 必须显式设为不透明。
        for (int i = 3; i < data.Length; i += 4) data[i] = 255;
        return data;
    }

    internal Bitmap Crop(Rectangle area)
    {
        if (pixels == 0 || area.Width <= 0 || area.Height <= 0 || !new Rectangle(0, 0, Width, Height).Contains(area))
            throw new ArgumentOutOfRangeException(nameof(area));
        if (!GdiFlush()) throw new Win32Exception();
        // DIB 行距已经是 4 字节对齐，借用原像素作为只读视图，仅复制一次选区。
        using var view = new Bitmap(Width, Height, checked(Width * 4), PixelFormat.Format32bppRgb, pixels);
        return view.Clone(area, PixelFormat.Format32bppRgb);
    }

    // 只生成每格一个像素的缩略图。边缘残块从块内采样，不读取选区外的内容。
    internal void Pixelate(Graphics g, Rectangle area, Point origin, int block)
    {
        if (area.Width <= 0 || area.Height <= 0) return;
        var src = new Rectangle(area.X + origin.X, area.Y + origin.Y, area.Width, area.Height);
        if (pixels == 0 || !new Rectangle(0, 0, Width, Height).Contains(src))
            throw new ArgumentOutOfRangeException(nameof(area));
        if (!GdiFlush()) throw new Win32Exception();
        using var small = new Bitmap((area.Width + block - 1) / block, (area.Height + block - 1) / block, PixelFormat.Format32bppRgb);
        // 逐行写入采样点，避免大选区里每个格子都触发一次 GDI+ SetPixel 调用。
        var data = small.LockBits(new Rectangle(Point.Empty, small.Size), ImageLockMode.WriteOnly, small.PixelFormat);
        var row = ArrayPool<int>.Shared.Rent(small.Width);
        try
        {
            for (int y = 0; y < small.Height; y++)
            {
                int sy = Math.Min(src.Bottom - 1, src.Y + y * block + block / 2);
                for (int x = 0; x < small.Width; x++)
                {
                    int sx = Math.Min(src.Right - 1, src.X + x * block + block / 2);
                    row[x] = Marshal.ReadInt32(pixels, checked((sy * Width + sx) * 4));
                }
                Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, small.Width);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(row, clearArray: true);
            small.UnlockBits(data);
        }
        var saved = g.Save();
        g.SetClip(area, System.Drawing.Drawing2D.CombineMode.Intersect);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
        g.DrawImage(small, new Rectangle(area.X, area.Y, small.Width * block, small.Height * block),
            0, 0, small.Width, small.Height, GraphicsUnit.Pixel);
        g.Restore(saved);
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

    internal void DrawClampedMagnifier(Graphics g, Point cursor, Rectangle destRect)
    {
        if (pixels == 0 || Width <= 0 || Height <= 0) return;
        // 常规内部区域直接从冻结底图 StretchBlt，避免每帧创建 15x15 DIB 与 GdiFlush。
        if (cursor.X >= 7 && cursor.X < Width - 7 && cursor.Y >= 7 && cursor.Y < Height - 7)
        {
            var directTarget = g.GetHdc();
            try
            {
                SetStretchBltMode(directTarget, 3);
                if (!StretchBlt(directTarget, destRect.X, destRect.Y, destRect.Width, destRect.Height,
                    dc, cursor.X - 7, cursor.Y - 7, 15, 15, 0xCC0020))
                    throw new Win32Exception();
            }
            finally { g.ReleaseHdc(directTarget); }
            return;
        }
        if (!GdiFlush()) throw new Win32Exception();
        var patch = magnifierPatch ??= new Surface(15, 15);
        for (int dy = -7; dy <= 7; dy++)
        {
            int sy = Math.Clamp(cursor.Y + dy, 0, Height - 1);
            for (int dx = -7; dx <= 7; dx++)
            {
                int sx = Math.Clamp(cursor.X + dx, 0, Width - 1);
                int px = Marshal.ReadInt32(pixels, checked((sy * Width + sx) * 4));
                Marshal.WriteInt32(patch.pixels, checked(((dy + 7) * 15 + (dx + 7)) * 4), px);
            }
        }
        var target = g.GetHdc();
        try
        {
            SetStretchBltMode(target, 3);
            if (!StretchBlt(target, destRect.X, destRect.Y, destRect.Width, destRect.Height,
                patch.dc, 0, 0, 15, 15, 0xCC0020))
                throw new Win32Exception();
        }
        finally { g.ReleaseHdc(target); }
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
        magnifierPatch?.Dispose();
        magnifierPatch = null;
        if (previous != 0) SelectObject(dc, previous);
        if (bitmap != 0) DeleteObject(bitmap);
        if (dc != 0) DeleteDC(dc);
        pixels = dc = bitmap = previous = 0;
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
    [DllImport("gdi32")] private static extern bool GdiFlush();
    [DllImport("gdi32")] private static extern uint GetPixel(nint dc, int x, int y);
    [DllImport("gdi32")] private static extern int SetStretchBltMode(nint dc, int mode);
    [DllImport("gdi32", SetLastError = true)] private static extern bool BitBlt(nint target, int x, int y, int width, int height, nint src, int sx, int sy, uint op);
    [DllImport("gdi32", SetLastError = true)] private static extern bool StretchBlt(nint target, int x, int y, int width, int height, nint src, int sx, int sy, int sw, int sh, uint op);
}
