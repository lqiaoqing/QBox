using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QBox.Desktop;

public static class WindowIconHelper
{
    private static readonly Lazy<BitmapSource> CachedTaskbarIcon = new(DecodeLargestIcon);

    public static ImageSource TaskbarIcon => CachedTaskbarIcon.Value;

    internal static System.Drawing.Icon CreateTrayIcon()
    {
        using var stream = OpenIconStream();
        return new System.Drawing.Icon(stream, 32, 32);
    }

    private static BitmapSource DecodeLargestIcon()
    {
        using var stream = OpenIconStream();
        var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var image = decoder.Frames.OrderByDescending(frame => frame.PixelWidth).First();
        image.Freeze();
        return image;
    }

    private static Stream OpenIconStream()
    {
        // 窗口、托盘和 EXE 共用同一份多尺寸 ICO，也支持程序集名称不同的全局共享试用版。
        var assembly = typeof(WindowIconHelper).Assembly.GetName().Name;
        var uri = new Uri($"pack://application:,,,/{assembly};component/Assets/QBox.ico");
        return Application.GetResourceStream(uri)?.Stream ?? throw new IOException("无法读取 QBox 图标。");
    }
}
