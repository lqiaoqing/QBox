using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QBox.Desktop;

/// <summary>
/// 生成高分辨率满版圆角任务栏图标（128×128），解决 DrawingImage 作为 Window.Icon 在 Windows 任务栏缩成极小方块的问题。
/// </summary>
internal static class WindowIconHelper
{
    private static readonly Lazy<BitmapSource> CachedTaskbarIcon = new(RenderTaskbarIcon);

    public static ImageSource TaskbarIcon => CachedTaskbarIcon.Value;

    private static BitmapSource RenderTaskbarIcon()
    {
        const int size = 128;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bgBrush = new LinearGradientBrush(
                Color.FromRgb(0x3B, 0x82, 0xF6),
                Color.FromRgb(0x1D, 0x4E, 0xD8),
                new Point(0, 0),
                new Point(1, 1));
            bgBrush.Freeze();

            // 满版圆角矩形底座（仅留 4px 抗锯齿安全边距，贴合 Win11 任务栏图标视觉比例）
            dc.DrawRoundedRectangle(bgBrush, null, new Rect(4, 4, size - 8, size - 8), 28, 28);

            // 顶部微高光描边
            var glossPen = new Pen(new SolidColorBrush(Color.FromArgb(64, 255, 255, 255)), 2);
            glossPen.Freeze();
            dc.DrawRoundedRectangle(null, glossPen, new Rect(5, 5, size - 10, size - 10), 27, 27);

            // 居中白色几何 Q 放大镜图形
            var whitePen = new Pen(Brushes.White, 13)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            whitePen.Freeze();

            dc.DrawEllipse(null, whitePen, new Point(59, 59), 27, 27);
            dc.DrawLine(whitePen, new Point(75, 75), new Point(95, 95));
        }

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }
}
