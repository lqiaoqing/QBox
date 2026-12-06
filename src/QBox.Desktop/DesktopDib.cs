using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QBox.Desktop;

internal sealed class DesktopDib : IDisposable
{
    private readonly nint _bitmap, _previous, _bits;
    internal nint Dc { get; }
    internal int Width { get; }
    internal int Height { get; }

    private DesktopDib(nint dc, nint bitmap, nint previous, nint bits, int width, int height) =>
        (Dc, _bitmap, _previous, _bits, Width, Height) = (dc, bitmap, previous, bits, width, height);

    internal static DesktopDib? Create(int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        var dc = CreateCompatibleDC(0);
        if (dc == 0) return null;
        var header = new BitmapHeader { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        var bitmap = CreateDIBSection(dc, in header, 0, out var bits, 0, 0);
        if (bitmap != 0 && bits != 0)
        {
            var previous = SelectObject(dc, bitmap);
            if (previous != 0 && previous != -1) return new(dc, bitmap, previous, bits, width, height);
        }
        if (bitmap != 0) DeleteObject(bitmap);
        DeleteDC(dc);
        return null;
    }

    internal int[] Read()
    {
        GdiFlush();
        var pixels = new int[Width * Height];
        Marshal.Copy(_bits, pixels, 0, pixels.Length);
        return pixels;
    }

    internal void Write(int[] pixels)
    {
        GdiFlush();
        Marshal.Copy(pixels, 0, _bits, pixels.Length);
    }

    internal BitmapSource ToBitmap(int[] pixels, double dpi)
    {
        var bitmap = BitmapSource.Create(Width, Height, dpi, dpi, PixelFormats.Pbgra32, null, pixels, Width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    public void Dispose()
    {
        SelectObject(Dc, _previous);
        DeleteObject(_bitmap);
        DeleteDC(Dc);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        internal uint Size;
        internal int Width, Height;
        internal ushort Planes, Bits;
        internal uint Compression, ImageSize;
        internal int X, Y;
        internal uint Colors, ImportantColors;
    }

    [DllImport("gdi32.dll")] internal static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] internal static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] internal static extern nint SelectObject(nint dc, nint handle);
    [DllImport("gdi32.dll")] internal static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint dc, in BitmapHeader header, uint usage, out nint bits, nint section, uint offset);
}
