using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using QBox.Core.Capture;
using QBox.Desktop.Capture;
using QBox.Windows.Capture;
using Forms = System.Windows.Forms;
using Wpf = System.Windows;
using Shapes = System.Windows.Shapes;

internal static class Program
{
    private static readonly Process Self = Process.GetCurrentProcess();
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    [DllImport("user32")] private static extern int GetGuiResources(nint process, uint type);
    [DllImport("dwmapi")] private static extern int DwmFlush();

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 0) args = ["--manual"];
        if (args is not ["--manual" or "--native" or "--wpf" or "--stress" or "--check" or "--host-native" or "--host-wpf"])
        {
            Console.WriteLine("QBox.CaptureLab --manual | --native | --wpf | --host-native | --host-wpf | --stress | --check");
            return 2;
        }
        if (args[0] == "--check") { Check(); return 0; }
        var bounds = Forms.SystemInformation.VirtualScreen;
        Console.WriteLine($"{args[0]} {bounds} PID={Self.Id}");
        if (args[0] == "--manual")
        {
            Console.WriteLine("拖动框选，选区内拖动画矩形，Ctrl+Z 撤销，右键重新框选，Esc 关闭。");
            using var canvas = new NativeCanvas(true) { TopMost = true, Text = "QBox 原生截图实验" };
            canvas.Begin(bounds, Surface.Grab(bounds));
            Forms.Application.Run(canvas);
            return 0;
        }
        var app = new Wpf.Application { ShutdownMode = Wpf.ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new Wpf.ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/{typeof(CaptureOverlayWindow).Assembly.GetName().Name};component/WarmTheme.xaml")
        });
        app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                if (args[0] == "--stress") Stress(bounds);
                else await Compare(bounds, args[0].EndsWith("wpf", StringComparison.Ordinal), args[0].StartsWith("--host-", StringComparison.Ordinal));
                app.Shutdown(0);
            }
            catch (Exception error) { Console.Error.WriteLine(error); app.Shutdown(1); }
        });
        return app.Run();
    }

    private static long Sample(string stage)
    {
        Self.Refresh();
        Console.WriteLine($"{stage} private={Self.PrivateMemorySize64 / 1048576.0:F1} ws={Self.WorkingSet64 / 1048576.0:F1} " +
            $"gdi={GetGuiResources(Self.Handle, 0)} user={GetGuiResources(Self.Handle, 1)}");
        return Self.PrivateMemorySize64;
    }

    private static void Stress(Rectangle bounds)
    {
        using var canvas = new NativeCanvas(false);
        var offscreen = new Rectangle(bounds.Right + 100, bounds.Top, bounds.Width, bounds.Height);
        Sample("before");
        int gdi = 0, user = 0;
        long first = 0;
        for (int i = 1; i <= 100; i++)
        {
            canvas.Begin(offscreen, new Surface(bounds.Width, bounds.Height));
            canvas.Show();
            if (canvas.Bounds.IntersectsWith(bounds)) throw new InvalidOperationException("测试窗口未离屏");
            canvas.Drag(new Point(12, 12), new Point(bounds.Width - 20, bounds.Height - 20), false);
            canvas.Finish();
            canvas.Drag(new Point(30, 30), new Point(200, 200), true);
            canvas.Finish();
            canvas.Update();
            canvas.End();
            if (i == 1)
            {
                first = Sample("cycle=1");
                gdi = GetGuiResources(Self.Handle, 0);
                user = GetGuiResources(Self.Handle, 1);
            }
            else if (i % 10 == 0)
            {
                var current = Sample($"cycle={i}");
                if (GetGuiResources(Self.Handle, 0) > gdi + 2 || GetGuiResources(Self.Handle, 1) > user + 2 ||
                    current - first > 10 * 1024 * 1024) throw new Exception("回收后资源增长超出实验目标");
            }
        }
    }

    private static Wpf.Window CreateHost()
    {
        // 加载真实主窗口控件树，跳过会注册热键、访问剪贴板及启动索引的 InitializeSession。
        var icon = new Wpf.Media.DrawingImage();
        icon.Freeze();
        foreach (var key in new[] { "AppIcon", "FolderIcon", "FileIcon" }) Wpf.Application.Current.Resources[key] = icon;
        var root = Path.Combine(Path.GetTempPath(), "QBox-CaptureLab-" + Guid.NewGuid().ToString("N"));
        var type = typeof(QBox.Desktop.MainWindow);
        var store = Activator.CreateInstance(type.Assembly.GetType("QBox.Desktop.DesktopStore")!, root);
        var host = (Wpf.Window)Activator.CreateInstance(type, Private, null,
            [new QBox.Desktop.DesktopOptions(root, root, true, null), store, new QBox.Desktop.DesktopSettings(AutoUpdate: false)], null)!;
        type.GetField("_loaded", Private)!.SetValue(host, true);
        type.GetField("_quitting", Private)!.SetValue(host, true);
        return host;
    }

    private static async Task Compare(Rectangle b, bool wpf, bool fullHost)
    {
        // 两端均从已启动的 WPF 进程开始。每次调用运行一个后端，避免图形缓存相互污染。
        Sample("beforeHost");
        var host = fullHost ? CreateHost() : new Wpf.Window { Width = 320, Height = 180 };
        host.WindowStartupLocation = Wpf.WindowStartupLocation.Manual;
        host.Left = b.Right + 100;
        host.ShowInTaskbar = host.ShowActivated = false;
        host.Show();
        await Task.Delay(300);
        host.Hide();
        await Task.Delay(300);
        NativeCanvas? native = null;
        try
        {
            for (int round = 1; round <= 3; round++)
            {
                Console.WriteLine($"round={round}");
                await Round(b, wpf, () => native ??= new NativeCanvas(false) { TopMost = true });
            }
        }
        finally { native?.Dispose(); host.Close(); }
    }

    private static async Task Round(Rectangle b, bool wpf, Func<NativeCanvas> getCanvas)
    {
        var baseline = Sample("before");
        long peak = baseline;
        using var process = Process.GetCurrentProcess();
        var gate = new object();
        using var sampler = new Timer(_ =>
        {
            lock (gate)
            {
                process.Refresh();
                peak = Math.Max(peak, process.PrivateMemorySize64);
            }
        }, null, 0, 10);
        var watch = Stopwatch.StartNew();
        NativeCanvas? native = null;
        CaptureOverlayWindow? overlay = null;
        Shapes.Rectangle? mark = null;
        var type = typeof(CaptureOverlayWindow);
        var selection = type.GetField("_selection", Private)!;
        var visuals = type.GetMethod("UpdateOverlayVisuals", Private)!;
        var magnifier = type.GetMethod("UpdateMagnifier", Private)!;
        double sx = 1, sy = 1;
        if (wpf)
        {
            var screen = ScreenCapture.CaptureAllScreens();
            overlay = (CaptureOverlayWindow)Activator.CreateInstance(type, Private, null,
                [screen, new CaptureRegionHistory(), Array.Empty<CaptureHistoryEntry>(), null, null, null,
                    null, null, null, null, null, null, null, null, -1], null)!;
            overlay.IsHitTestVisible = false;
            overlay.Show();
            var mode = type.GetField("_mode", Private)!;
            mode.SetValue(overlay, Enum.Parse(mode.FieldType, "DraggingNew"));
            sx = (double)type.GetField("_scaleX", Private)!.GetValue(overlay)!;
            sy = (double)type.GetField("_scaleY", Private)!.GetValue(overlay)!;
        }
        else
        {
            native = getCanvas();
            native.Begin(b, Surface.Grab(b));
            var pos = Forms.Cursor.Position;
            var local = new Point(pos.X - b.Left, pos.Y - b.Top);
            native.Drag(local, local, false);
            native.Show();
            native.Update();
            if (native.Bounds != b) throw new InvalidOperationException($"窗口尺寸错误 {native.Bounds}");
        }
        await Present();
        Console.WriteLine($"openMs={watch.Elapsed.TotalMilliseconds:F1}");
        await Task.Delay(250);
        var shown = Sample("shown");
        var frames = new double[60];
        var cpu = Self.TotalProcessorTime;
        var start = watch.Elapsed.TotalMilliseconds;
        for (int i = 0; i < frames.Length; i++)
        {
            if (overlay?.IsVisible == false || native?.Visible == false) throw new OperationCanceledException();
            var tick = watch.Elapsed.TotalMilliseconds;
            var annotate = i >= 40;
            var a = annotate ? new Point(80, 80) : new Point(40, 40);
            var end = annotate ? new Point(120 + (i - 40) * b.Width / 40, 120 + (i - 40) * b.Height / 40)
                : new Point(b.Width * (20 + i * 2) / 100, b.Height * (20 + i * 2) / 100);
            if (native != null)
            {
                if (i == 40) native.Finish();
                native.Drag(a, end, annotate);
                native.Update();
            }
            else if (!annotate)
            {
                selection.SetValue(overlay, CaptureRect.FromPoints(a.X, a.Y, end.X, end.Y));
                visuals.Invoke(overlay, [true]);
                magnifier.Invoke(overlay, [end.X, end.Y, new Wpf.Point(end.X * sx, end.Y * sy)]);
            }
            else
            {
                if (mark == null)
                {
                    ((Wpf.UIElement)overlay!.FindName("MagnifierPanel")).Visibility = Wpf.Visibility.Collapsed;
                    mark = new Shapes.Rectangle { Stroke = Wpf.Media.Brushes.Red, StrokeThickness = 3 * sx };
                    Wpf.Controls.Canvas.SetLeft(mark, 40 * sx);
                    Wpf.Controls.Canvas.SetTop(mark, 40 * sy);
                    ((Wpf.Controls.Canvas)overlay.FindName("AnnotationCanvas")).Children.Add(mark);
                }
                mark.Width = (end.X - a.X) * sx;
                mark.Height = (end.Y - a.Y) * sy;
            }
            await Present();
            frames[i] = watch.Elapsed.TotalMilliseconds - tick;
        }
        Console.WriteLine($"60 updates ms={watch.Elapsed.TotalMilliseconds - start:F1} cpuMs={(Self.TotalProcessorTime - cpu).TotalMilliseconds:F1} " +
            $"p95Ms={frames.Order().ElementAt(56):F1}");
        var dragged = Sample("dragged");
        native?.End();
        overlay?.Close();
        overlay = null;
        mark = null;
        await sampler.DisposeAsync();
        peak = Math.Max(peak, Math.Max(shown, dragged));
        Console.WriteLine($"peakDelta={(peak - baseline) / 1048576.0:F1}");
        if (wpf)
        {
            // 对齐 CaptureService 的关闭后缓冲回收时机，原生画布不额外触发 GC。
            _ = Task.Run(async () =>
            {
                await Task.Delay(800);
                GC.Collect(2, GCCollectionMode.Forced, blocking: false);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Forced, blocking: false);
            });
        }
        await Task.Delay(1000);
        Sample("after1s");
        await Task.Delay(250);
    }

    private static async Task Present()
    {
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        Marshal.ThrowExceptionForHR(DwmFlush());
    }

    private static void Check()
    {
        var bounds = new Rectangle(-640, 0, 640, 420);
        using var canvas = new NativeCanvas(false);
        using var reference = new NativeCanvas(false);
        using var original = new Surface(640, 420);
        using (var g = original.Draw())
        using (var brush = new LinearGradientBrush(new Rectangle(Point.Empty, bounds.Size), Color.Gold, Color.CornflowerBlue, 34))
            g.FillRectangle(brush, 0, 0, 640, 420);
        canvas.Begin(bounds, Clone(original));
        var center = new Point(100, 100);
        canvas.Drag(center, center, false);
        if (canvas.Frame.GetPixel(201, 201) != original.GetPixel(100, 100)) throw new Exception("放大镜中心取色错误");
        Point start = new(260, 180);
        foreach (var end in new Point[] { new(639, 419), new(320, 245), new(0, 0), new(180, 310), new(600, 400) })
        {
            canvas.Drag(start, end, false);
            reference.Begin(bounds, Clone(original));
            reference.Drag(start, end, false);
            Equal(canvas.Frame, reference.Frame);
        }
        canvas.Finish();
        if (canvas.Selection != new Rectangle(260, 180, 340, 220)) throw new Exception("选区错误");
        for (int y = 181; y < 400; y++)
            for (int x = 261; x < 600; x++)
                if (canvas.Frame.GetPixel(x, y) != original.GetPixel(x, y)) throw new Exception("选区像素错误");
        using var before = Clone(canvas.Frame);
        canvas.Drag(new Point(300, 200), new Point(500, 380), true);
        canvas.Drag(new Point(300, 200), new Point(410, 300), true);
        canvas.Finish();
        if (canvas.Frame.GetPixel(300, 240).ToArgb() != Color.Red.ToArgb()) throw new Exception("标注未绘制");
        canvas.Undo();
        Equal(canvas.Frame, before);
        Console.WriteLine("PASS reverse drag, edge lens, dirty regions, pixels, annotation, undo");
    }

    private static Surface Clone(Surface original)
    {
        var copy = new Surface(original.Width, original.Height);
        copy.Restore(original, null);
        return copy;
    }

    private static void Equal(Surface actual, Surface expected)
    {
        for (int y = 0; y < expected.Height; y++)
            for (int x = 0; x < expected.Width; x++)
                if (actual.GetPixel(x, y) != expected.GetPixel(x, y)) throw new Exception($"残影 {x},{y}");
    }
}
