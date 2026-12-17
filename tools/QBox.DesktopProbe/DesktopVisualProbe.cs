using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Collections;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QBox.Desktop;
using QBox.Core.Organization;
using QBox.Windows;

internal static class DesktopVisualProbe
{
    internal static void Run(bool require125 = false)
    {
        var assembly = typeof(MainWindow).Assembly;
        CheckCanvasTitleWidth(assembly, require125);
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
            var paths = Enumerable.Range(0, 18).Select(i => Path.Combine(root, $"QBox visual fixture {i}.lnk")).ToArray();
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
            try
            {
                foreach (var path in paths)
                {
                    dynamic link = shell.CreateShortcut(path);
                    try { link.TargetPath = Path.Combine(Environment.SystemDirectory, "notepad.exe"); link.Save(); }
                    finally { Marshal.FinalReleaseComObject(link); }
                }
            }
            finally { Marshal.FinalReleaseComObject(shell); }
            var loaderType = assembly.GetType("QBox.Desktop.ShellIconLoader", true)!;
            using var loader = (IDisposable)Activator.CreateInstance(loaderType, [3])!;
            var load = loaderType.GetMethod("Load")!;
            var cache = loaderType.GetMethod("TryGetCached")!;
            Task<ImageSource?> Load(string path, int size)
            {
                var result = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
                load.Invoke(loader, [path, (Action<ImageSource?>)(image => result.TrySetResult(image)), size, true]);
                return result.Task;
            }
            const string computer = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
            const string invalid = "::{not-a-shell-id}";
            // 冷队列同时提交文件与 Shell 虚项，失败项重复请求仍不得成为缓存命中。
            var requests = paths.Append(computer).SelectMany(path => new[] { 60, 61 }.Select(size =>
                (Path: path, Size: size, Completion: Load(path, size)))).ToArray();
            var missing = Load(invalid, 60);
            Task.WhenAll(requests.Select(item => item.Completion).Append(missing)).WaitAsync(TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
            foreach (var item in requests)
            {
                var bitmap = item.Completion.Result as BitmapSource;
                Check(bitmap != null && bitmap.IsFrozen && bitmap.PixelWidth >= 48 && bitmap.PixelHeight >= 48,
                    $"{item.Size} 像素请求未返回可用的桌面位图：{item.Path}（实际 {bitmap?.PixelWidth}×{bitmap?.PixelHeight}）");
                // 系统列表回退可以返回其他像素格式，统一到预乘格式后再验证透明背景。
                var iconPixels = Pixels(bitmap!.Format == PixelFormats.Pbgra32 ? bitmap :
                    new FormatConvertedBitmap(bitmap, PixelFormats.Pbgra32, null, 0));
                Check(iconPixels.Any(pixel => (uint)pixel >> 24 == 255) && iconPixels.Any(pixel => pixel == 0),
                    $"图标没有保留透明背景：{item.Path}");
                object?[] args = [item.Path, null, item.Size, true];
                Check((bool)cache.Invoke(loader, args)! && ReferenceEquals(bitmap, args[1]), "有效图标没有写入缓存");
            }
            Check(missing.Result == null && Load(invalid, 60).WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult() == null &&
                !(bool)cache.Invoke(loader, [invalid, null, 60, true])!, "Shell 失败结果被写入缓存");
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine("Desktop visual checks passed (three STA workers, 60/61 px, native title, GDI handles)");
    }

    private static void CheckCanvasTitleWidth(Assembly assembly, bool require125)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var canvasType = assembly.GetType("QBox.Desktop.Organization.DesktopCanvasWindow", true)!;
        var constructor = canvasType.GetConstructors(instance).Single();
        var screenType = constructor.GetParameters()[0].ParameterType;
        var dpi = assembly.GetType("QBox.Desktop.Organization.DesktopDisplay", true)!
            .GetMethod("Dpi", BindingFlags.Static | BindingFlags.NonPublic)!;
        var scales = new List<double>();
        foreach (var screen in (Array)screenType.GetProperty("AllScreens")!.GetValue(null)!)
        {
            var scale = (double)dpi.Invoke(null, [screen])!;
            scales.Add(scale);
            var monitor = (string)screenType.GetProperty("DeviceName")!.GetValue(screen)!;
            // 不显示窗口，直接调用画布的正常 Present 路径并读取传给标题的物理宽度。
            var canvas = (Window)constructor.Invoke([screen, DesktopCommandsProbe.Commands(), null, null, null, null, null]);
            try
            {
                const int cellWidth = 101;
                var metrics = new DesktopIconMetrics("Segoe UI", 12, 400, false, true, cellWidth, 130, 60, 0, 0, Scale: scale);
                const string path = "QBoxProbe.lnk";
                (DesktopIcon, DesktopLoosePosition)[] entries = [(new("相邻两列的长标题", path, false, false,
                    new(0, 0, cellWidth, 130, 60)), new(path, monitor, 0, 0, 0, 0))];
                canvasType.GetMethod("Present", instance)!.Invoke(canvas, [entries, metrics, new Dictionary<string, ImageSource?>()]);
                var tiles = (IDictionary)canvasType.GetField("_tiles", instance)!.GetValue(canvas)!;
                var tile = tiles[path]!;
                var title = tile.GetType().GetField("_title", instance)!.GetValue(tile)!;
                var width = (int)title.GetType().GetField("_width", instance)!.GetValue(title)!;
                Check(width > 0 && width <= cellWidth && (scale != 1.25 || width == 96),
                    $"{scale:P0} DPI 下标题宽度 {width} 超出 {cellWidth} 或边距错误");
            }
            finally { canvas.Close(); }
        }
        Check(scales.Count > 0 && (!require125 || scales.Contains(1.25)), "专项探针需要实际 125% 屏幕");
        Console.WriteLine($"Canvas title width passed at {string.Join(", ", scales.Select(scale => $"{scale:P0}"))}");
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
