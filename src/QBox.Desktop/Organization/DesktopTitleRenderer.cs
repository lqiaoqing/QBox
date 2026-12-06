using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;

namespace QBox.Desktop.Organization;

internal static class DesktopTitleRenderer
{
    private const uint Center = 0x0001, WordBreak = 0x0010, SingleLine = 0x0020, Calculate = 0x0400,
        NoPrefix = 0x0800, EditControl = 0x2000, EndEllipsis = 0x8000, WordEllipsis = 0x40000;
    private const int ShadowOffset = 1;

    internal static BitmapSource? Render(string text, int width, bool expanded, double scale, bool wrap, bool highContrast)
    {
        if (text.Length == 0 || width <= 0) return null;
        if (!SystemParametersInfoW(0x001f, (uint)Marshal.SizeOf<LogFont>(), out var style, 0)) return null;
        // SPI 返回系统 DPI 下的 LOGFONT，保留字体其他属性，仅换算目标屏幕的高度。
        var dpi = 96 * scale;
        style.Height = (int)Math.Round(style.Height * dpi / Math.Max(96, GetDpiForSystem()), MidpointRounding.AwayFromZero);
        var font = CreateFontIndirectW(in style);
        if (font == 0) return null;
        try
        {
            int height;
            var flags = Center | EditControl | NoPrefix | (expanded || wrap ? WordBreak : SingleLine);
            // Explorer 把超宽单词单独截断，避免其余字符挤到第二行并遮住下一词。
            if (!expanded) flags |= EndEllipsis | WordEllipsis;
            var measurement = DesktopDib.Create(1, 1);
            if (measurement == null) return null;
            using (measurement)
            {
                var previous = DesktopDib.SelectObject(measurement.Dc, font);
                try
                {
                    var rect = new NativeRect { Right = width };
                    height = DrawTextW(measurement.Dc, text, text.Length, ref rect, flags | Calculate);
                    if (!expanded)
                    {
                        var line = new NativeRect { Right = width };
                        var lineHeight = DrawTextW(measurement.Dc, "Mg", 2, ref line, SingleLine | Calculate | NoPrefix);
                        height = Math.Min(height, lineHeight * (wrap ? 2 : 1));
                    }
                }
                finally { DesktopDib.SelectObject(measurement.Dc, previous); }
            }
            if (height <= 0) return null;

            using var dib = DesktopDib.Create(width, height + (highContrast ? 0 : ShadowOffset));
            if (dib == null) return null;
            var oldFont = DesktopDib.SelectObject(dib.Dc, font);
            try
            {
                SetBkMode(dib.Dc, 1); // TRANSPARENT
                var color = SystemColors.WindowTextColor;
                var fg = highContrast ? (uint)(color.R | color.G << 8 | color.B << 16) : 0x00ffffff;
                if (highContrast) SetTextColor(dib.Dc, fg);
                int Paint()
                {
                    var rect = new NativeRect { Right = width, Bottom = height };
                    return highContrast ? DrawTextW(dib.Dc, text, text.Length, ref rect, flags)
                        : DrawShadowText(dib.Dc, text, (uint)text.Length, ref rect, flags, fg, 0, 0, ShadowOffset);
                }

                var backdrop = new int[width * dib.Height];
                dib.Write(backdrop);
                if (Paint() == 0) return null;
                var dark = dib.Read();
                // GDI 字形可能不写入 alpha；以白底再绘一次，恢复字形与黑色阴影的透明覆盖率。
                Array.Fill(backdrop, 0x00ffffff);
                dib.Write(backdrop);
                if (Paint() == 0) return null;
                var light = dib.Read();
                for (var i = 0; i < dark.Length; i++)
                {
                    var b = dark[i] & 255;
                    var g = (dark[i] >> 8) & 255;
                    var r = (dark[i] >> 16) & 255;
                    var transmission = Math.Min((light[i] & 255) - b,
                        Math.Min(((light[i] >> 8) & 255) - g, ((light[i] >> 16) & 255) - r));
                    var alpha = Math.Clamp(255 - transmission, Math.Max(r, Math.Max(g, b)), 255);
                    dark[i] = (dark[i] & 0x00ffffff) | (alpha << 24);
                }
                return dib.ToBitmap(dark, dpi);
            }
            finally { DesktopDib.SelectObject(dib.Dc, oldFont); }
        }
        finally { DesktopDib.DeleteObject(font); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LogFont
    {
        internal int Height, Width, Escapement, Orientation, Weight;
        internal byte Italic, Underline, StrikeOut, CharacterSet, OutPrecision, ClipPrecision, Quality, PitchAndFamily;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string FaceName;
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint action, uint size, out LogFont font, uint flags);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateFontIndirectW(in LogFont font);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(nint dc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint dc, uint color);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DrawTextW(nint dc, string text, int length, ref NativeRect rect, uint flags);
    [DllImport("comctl32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DrawShadowText(nint dc, string text, uint length, ref NativeRect rect, uint flags,
        uint textColor, uint shadowColor, int offsetX, int offsetY);
}
