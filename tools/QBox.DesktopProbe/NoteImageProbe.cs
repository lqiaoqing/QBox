using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using QBox.Desktop.Notes;

internal static class NoteImageProbe
{
    public static void Run(string output)
    {
        Directory.CreateDirectory(output);
        var root = Directory.CreateTempSubdirectory("qbox-note-image-");
        var service = new NotesService(root.FullName, Application.Current.Dispatcher, Console.Error.WriteLine,
            null, _ => { }, _ => { }, _ => Task.FromResult<string?>(null));
        // 长段落覆盖超长画布，末行和脚标用于检查滚动视口之外的正文。
        var body = string.Join("\n", Enumerable.Range(1, 40).Select(i =>
            $"{i}. **沿途记录** 清晨沿着湖边走到桥头，远处是连绵的山脉。带上相机和笔记本，记下小路旁新开的花，也记下当天的风向与温度。午后沿原路折返，经过树荫时，正好看到两只白鹭从湖面飞过。"));
        var card = service.Create("# 春日观察笔记\n" + body + "\n\n最后一行 · END");
        var window = new NotesPinWindow(card, service)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false
        };
        try
        {
            window.Show();
            int previous = int.MaxValue;
            foreach (var width in new[] { 800, 1200, 1600 })
            {
                if (width != 800)
                {
                    var button = Descendants(window).OfType<Button>().Single(b =>
                        b.Content is string s && s.EndsWith($" {width}", StringComparison.Ordinal));
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                var image = window.RenderHighDpiCardBitmap() ?? throw new InvalidDataException("卡片为空");
                var preview = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                preview.Render(window);
                var shot = new PngBitmapEncoder();
                shot.Frames.Add(BitmapFrame.Create(preview));
                using (var stream = File.Create(Path.Combine(output, $"preview-{width}.png"))) shot.Save(stream);
                if (image.PixelWidth != width || image.PixelHeight >= previous || image.PixelHeight < 1500)
                    throw new InvalidDataException($"长文未正确重排：{image.PixelWidth}×{image.PixelHeight}");
                previous = image.PixelHeight;
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var file = File.Create(Path.Combine(output, $"card-{width}.png"));
                encoder.Save(file);
                Console.WriteLine($"PASS {image.PixelWidth} x {image.PixelHeight}");
            }
        }
        finally
        {
            window.Close();
            service.ShutdownSync();
            root.Delete(true);
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
