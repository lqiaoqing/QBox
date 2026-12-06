using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QBox.Desktop;

internal static class DesktopVisualProbe
{
    internal static void Run()
    {
        var assembly = typeof(MainWindow).Assembly;
        var render = assembly.GetType("QBox.Desktop.Organization.DesktopTitleRenderer", true)!
            .GetMethod("Render", BindingFlags.Static | BindingFlags.NonPublic)!;
        const string name = "125% 桌面长标题 QBox & Explorer 的完整换行检查";
        BitmapSource Title(bool expanded, bool highContrast = false) =>
            (BitmapSource?)render.Invoke(null, [name, 92, expanded, 1.25, true, highContrast]) ??
                throw new InvalidDataException("系统标题绘制未返回图像");

        var collapsed = Title(false);
        var expanded = Title(true);
        Check(collapsed.PixelWidth == 92 && collapsed.DpiX == 120 && collapsed.DpiY == 120 &&
            expanded.PixelHeight > collapsed.PixelHeight, "125% 标题尺寸、两行限制或选中展开异常");
        var shortTitle = (BitmapSource)render.Invoke(null, ["短标题", 92, false, 1.25, true, false])!;
        Check(collapsed.PixelHeight == 2 * shortTitle.PixelHeight - 1, "未选中长标题应恰好两行");
        var longWord = (BitmapSource)render.Invoke(null, ["QBoxLongShortcutTitle", 92, false, 1.25, true, false])!;
        Check(longWord.PixelHeight == shortTitle.PixelHeight, "超宽单词应在该行省略");
        var pixels = Pixels(collapsed);
        Check(pixels.Any(pixel => (uint)pixel >> 24 > 0) && pixels.Any(pixel => pixel == 0) &&
            pixels.Any(pixel => ((uint)pixel >> 24) is > 0 and < 255), "标题的字形、背景或阴影缺少透明度");
        Check(Pixels(Title(false, true)).Any(pixel => (uint)pixel >> 24 > 0), "高对比度标题缺少字形");
        using var process = Process.GetCurrentProcess();
        var handles = GetGuiResources(process.Handle, 0);
        for (var i = 0; i < 40; i++) _ = Title((i & 1) == 0);
        Check(handles > 0 && GetGuiResources(process.Handle, 0) == handles, "离屏绘制泄漏 GDI 句柄");

        // 61 像素覆盖非标准槽位；60 像素对应 125% 中图标，并允许系统已有精确槽位。
        var root = Path.Combine(Path.GetTempPath(), "QBoxVisualProbe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "QBox visual fixture.lnk");
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
            try
            {
                dynamic link = shell.CreateShortcut(path);
                try { link.TargetPath = Path.Combine(Environment.SystemDirectory, "notepad.exe"); link.Save(); }
                finally { Marshal.FinalReleaseComObject(link); }
            }
            finally { Marshal.FinalReleaseComObject(shell); }
            var loaderType = assembly.GetType("QBox.Desktop.ShellIconLoader", true)!;
            using var loader = (IDisposable)Activator.CreateInstance(loaderType, [1])!;
            var load = loaderType.GetMethod("Load")!;
            foreach (var size in new[] { 60, 61 })
            {
                var result = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
                load.Invoke(loader, [path, (Action<ImageSource?>)(image => result.TrySetResult(image)), size, true]);
                var bitmap = result.Task.WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult() as BitmapSource;
                Check(bitmap != null && bitmap.PixelWidth == size && bitmap.PixelHeight == size && bitmap.Format == PixelFormats.Pbgra32,
                    $"{size} 像素快捷方式没有返回目标尺寸的预乘位图");
                var iconPixels = Pixels(bitmap!);
                Check(iconPixels.Any(pixel => (uint)pixel >> 24 == 255) && iconPixels.Any(pixel => pixel == 0),
                    $"{size} 像素快捷方式没有保留透明背景");
            }
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine("Desktop visual checks passed (60/61 px, native title, GDI handles)");
    }

    private static int[] Pixels(BitmapSource bitmap)
    {
        var pixels = new int[bitmap.PixelWidth * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }

    private static void Check(bool pass, string message)
    {
        if (!pass) throw new InvalidDataException(message);
    }

    [DllImport("user32.dll")] private static extern uint GetGuiResources(nint process, uint flags);
}
