using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QBox.Desktop.Capture;

internal sealed record RapidOcrTextRegion(BitmapSource Image, int Top, int DetectionLimit)
{
    public static RapidOcrTextRegion? TryCreate(BitmapSource source, RapidOcrLanguage language)
    {
        var width = source.PixelWidth;
        var height = source.PixelHeight;
        if (width is < 1024 or > 8192 || height is < 12 or > 512 ||
            (language != RapidOcrLanguage.English && language != RapidOcrLanguage.SimplifiedChinese))
            return null;

        var bitmap = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = width * 4;
        var data = new byte[height * stride];
        bitmap.CopyPixels(data, stride, 0);
        var bands = new List<int>();
        var start = -1;
        var contrastingPixels = Math.Max(3, width / 128);
        for (var y = 0; y <= height; y++)
        {
            var ink = 0;
            if (y < height)
            {
                for (var x = 0; x < stride; x += 4)
                {
                    var i = y * stride + x;
                    if (data[i + 3] >= 240 && Brightness(data, i) < 160 * 4) ink++;
                }
            }

            if (ink >= contrastingPixels)
            {
                if (start < 0) start = y;
            }
            else if (start >= 0)
            {
                bands.Add(y - start);
                start = -1;
            }
        }

        if (bands.Count is < 1 or > 16) return null;
        bands.Sort();
        var textHeight = bands[bands.Count / 2];
        if (textHeight is < 7 or > 36 || bands[^1] > textHeight * 2) return null;

        // 只收紧不透明的纯色行，保留文字边缘与原图的横向坐标。
        var top = 0;
        var bottom = height;
        while (top < bottom && IsPlainLightRow(data, top * stride, stride)) top++;
        while (bottom > top && IsPlainLightRow(data, (bottom - 1) * stride, stride)) bottom--;
        if (top == bottom || (bottom - top) * 5 > width) return null;

        var corners = new[] { top * stride, top * stride + stride - 4, (bottom - 1) * stride, bottom * stride - 4 };
        if (corners.Count(i => data[i + 3] >= 240 && Brightness(data, i) >= 160 * 4) < 3) return null;

        // 由文字行的像素高度估算检测比例。简中模型保留更大的检测输入。
        var targetHeight = textHeight <= 12 ? 11 : 12.5;
        var estimated = (int)Math.Round(width * targetHeight / (textHeight * 256)) * 256;
        var limit = language == RapidOcrLanguage.English
            ? Math.Clamp(estimated, 1024, Math.Min(width, 2560))
            : Math.Min(width, 3840);
        var image = top == 0 && bottom == height ? source
            : new CroppedBitmap(source, new Int32Rect(0, top, width, bottom - top));
        return new RapidOcrTextRegion(image, top, limit);
    }

    private static int Brightness(byte[] pixels, int index) => pixels[index] + 2 * pixels[index + 1] + pixels[index + 2];

    private static bool IsPlainLightRow(byte[] data, int start, int stride)
    {
        if (data[start + 3] != 255 || Brightness(data, start) < 245 * 4) return false;
        for (var offset = 4; offset < stride; offset++)
        {
            if (data[start + offset] != data[start + offset % 4]) return false;
        }
        return true;
    }
}
