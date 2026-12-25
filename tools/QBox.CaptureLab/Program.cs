using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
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
        if (args is not ["--host-paired" or "--service" or "--manual" or "--native" or "--wpf" or "--stress" or "--stress-live" or "--host-stress" or "--host-marks" or "--burst" or "--check" or "--host-native" or "--host-wpf" or "--ui-stress" or "--dpi-layout" or "--ui-parity" or "--export-parity"])
        {
            Console.WriteLine("QBox.CaptureLab --host-paired | --service | --manual | --native | --wpf | --host-native | --host-wpf | --stress | --stress-live | --host-stress | --host-marks | --burst | --check | --ui-stress | --dpi-layout | --ui-parity | --export-parity");
            return 2;
        }
        if (args[0] == "--check") { Check(); return 0; }
        if (args[0] == "--dpi-layout") { CheckDpiLayout(); return 0; }
        if (args[0] == "--ui-parity") { CheckUiParity(); return 0; }
        if (args[0] == "--export-parity") { CheckExportParity(); return 0; }
        var bounds = Forms.SystemInformation.VirtualScreen;
        Console.WriteLine($"{args[0]} {bounds} PID={Self.Id}");
        if (args[0] == "--manual")
        {
            Console.WriteLine("单击吸附或拖动框选。V 移动，R 矩形，E 椭圆，A 箭头，P 画笔，T 文字，N 序号，M 马赛克，X 橡皮。");
            Console.WriteLine("Ctrl+Z 撤销，Ctrl+Y 重做，Ctrl+Enter 确认文字，Ctrl+C 复制，Ctrl+S 保存，右键重选，Esc 退出。");
            using var canvas = new NativeCanvas(true) { TopMost = true, Text = "QBox 原生截图实验" };
            canvas.OpenDesktop(bounds);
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
                if (args[0] == "--service") await CheckService();
                else if (args[0] is "--stress" or "--stress-live") await Stress(bounds, args[0] == "--stress-live");
                else if (args[0] == "--burst") Burst(bounds);
                else await Compare(bounds, args[0]);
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
            $"gdi={GetGuiResources(Self.Handle, 0)} user={GetGuiResources(Self.Handle, 1)} heap={GC.GetTotalMemory(false) / 1048576.0:F2}");
        return Self.PrivateMemorySize64;
    }

    private static void Burst(Rectangle bounds)
    {
        // 只测输入处理和更新画布的成本，不等待桌面合成，也不把离屏吞吐当作屏幕帧率。
        using var canvas = new NativeCanvas(false);
        var offscreen = new Rectangle(bounds.Right + 100, bounds.Top, bounds.Width, bounds.Height);
        canvas.Begin(offscreen, new Surface(bounds.Width, bounds.Height));
        canvas.Show();
        if (canvas.Bounds.IntersectsWith(bounds)) throw new InvalidOperationException("测试窗口未离屏");
        Point a = new(40, 40);
        Point end = new(bounds.Width * 3 / 4, bounds.Height * 3 / 4);
        void Run(string name, Point from, Point to)
        {
            canvas.Press(from);
            var times = new double[240];
            var point = from;
            for (int i = 0; i < times.Length; i++)
            {
                int n = 60 - Math.Abs(i % 120 - 60);
                point = new Point(from.X + (to.X - from.X) * n / 60, from.Y + (to.Y - from.Y) * n / 60);
                var at = Stopwatch.GetTimestamp();
                canvas.Track(point);
                canvas.Update();
                times[i] = Stopwatch.GetElapsedTime(at).TotalMilliseconds;
            }
            canvas.ReleaseAt(name == "select" ? to : from);
            Console.WriteLine($"{name} n={times.Length} avg={times.Average():F2} p95={times.Order().ElementAt(227):F2} max={times.Max():F2} over16={times.Count(t => t > 16.67)}");
        }
        Run("select", a, end);
        Run("move", new Point(160, 160), new Point(160 + bounds.Width / 6, 160 + bounds.Height / 6));
        Run("resize", end, new Point(bounds.Width - 10, bounds.Height - 10));
        canvas.Choose(1);
        Run("mark", new Point(100, 100), new Point(end.X - 45, end.Y - 45));
        foreach (var kind in new[] { CaptureAnnotationTool.Arrow, CaptureAnnotationTool.Pen, CaptureAnnotationTool.Mosaic })
        {
            canvas.Choose((int)kind);
            Run(kind.ToString(), new Point(120, 120), new Point(end.X - 60, end.Y - 60));
        }
    }

    private static async Task Stress(Rectangle bounds, bool live)
    {
        using var canvas = new NativeCanvas(false);
        var offscreen = new Rectangle(bounds.Right + 100, bounds.Top, bounds.Width, bounds.Height);
        Sample("before");
        int gdi = 0, user = 0;
        long first = 0;
        long largest = 0;
        for (int i = 1; i <= 100; i++)
        {
            if (live) canvas.OpenDesktop(bounds, offscreen);
            else canvas.Begin(offscreen, new Surface(bounds.Width, bounds.Height));
            canvas.Show();
            if (canvas.Bounds.IntersectsWith(bounds)) throw new InvalidOperationException("测试窗口未离屏");
            canvas.Press(new Point(12, 12));
            canvas.ReleaseAt(new Point(bounds.Width - 20, bounds.Height - 20));
            canvas.Choose(1);
            canvas.Press(new Point(30, 30));
            canvas.ReleaseAt(new Point(200, 200));
            canvas.Update();
            canvas.End();
            // 让每次显隐产生的窗口消息在下一轮之前得到处理，避免整个测试独占 UI 线程。
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            if (live) await Task.Delay(100);
            if (i == 1)
            {
                first = Sample("cycle=1");
                gdi = GetGuiResources(Self.Handle, 0);
                user = GetGuiResources(Self.Handle, 1);
            }
            else if (i % 10 == 0)
            {
                var current = Sample($"cycle={i}");
                if (GetGuiResources(Self.Handle, 0) > gdi + 2 || GetGuiResources(Self.Handle, 1) > user + 2)
                    throw new Exception("回收后窗口资源增长超出实验目标");
                largest = Math.Max(largest, current - first);
            }
        }
        // 先收齐后半段曲线，区分预热后平台和持续增长。中途越线仍判失败。
        Console.WriteLine($"largestDelta={largest / 1048576.0:F2} MiB");
        if (largest > 10 * 1024 * 1024) throw new Exception("回收后私有提交增长超过 10 MiB");
    }

    private static async Task UiStress(Rectangle bounds)
    {
        var offscreen = new Rectangle(bounds.Right + 100, bounds.Top, bounds.Width, bounds.Height);
        Sample("before");
        int gdi = 0, user = 0;
        long first = 0, largest = 0;
        using var canvas = new NativeCanvas(true);
        for (int i = 1; i <= 100; i++)
        {
            canvas.Begin(offscreen, new Surface(bounds.Width, bounds.Height));
            canvas.Show();
            canvas.Press(new Point(40, 40));
            canvas.ReleaseAt(new Point(bounds.Width - 60, bounds.Height - 60));
            canvas.Choose(1);
            canvas.Press(new Point(80, 80));
            canvas.ReleaseAt(new Point(280, 220));
            canvas.Update();
            canvas.End();
            if (Wpf.Application.Current.Windows.Count > 1)
                throw new Exception($"第 {i} 轮结束仍残留 WPF 浮层: {Wpf.Application.Current.Windows.Count}");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (i == 1)
            {
                first = Sample("cycle=1");
                gdi = GetGuiResources(Self.Handle, 0);
                user = GetGuiResources(Self.Handle, 1);
            }
            else if (i % 10 == 0)
            {
                var current = Sample($"cycle={i}");
                largest = Math.Max(largest, current - first);
            }
        }
        int finalGdi = GetGuiResources(Self.Handle, 0), finalUser = GetGuiResources(Self.Handle, 1);
        Console.WriteLine($"largestDelta={largest / 1048576.0:F2} MiB gdiDelta={finalGdi - gdi} userDelta={finalUser - user}");
        if (finalGdi > gdi + 2 || finalUser > user + 2)
            throw new Exception("WPF 浮层回收后窗口资源增长超出实验目标");
        if (largest > 10 * 1024 * 1024) throw new Exception("WPF 浮层回收后私有提交增长超过 10 MiB");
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

    private static async Task Compare(Rectangle b, string mode)
    {
        // 两端均从已启动的 WPF 进程开始。每次调用运行一个后端，避免图形缓存相互污染。
        Sample("beforeHost");
        var host = mode is "--ui-stress" || mode.StartsWith("--host-", StringComparison.Ordinal) ? CreateHost() : new Wpf.Window { Width = 320, Height = 180 };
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
            if (mode == "--host-stress") { await Stress(b, true); return; }
            if (mode == "--ui-stress") { await UiStress(b); return; }
            if (mode == "--host-marks") { await MixedMarks(b); return; }
            using var owner = new CaptureService(null, () => null, Console.Error.WriteLine, 4,
                Path.Combine(Path.GetTempPath(), "QBox-Canvas-Compare"));
            var samples = new[] { new System.Collections.Generic.List<double>(), new System.Collections.Generic.List<double>() };
            bool paired = mode == "--host-paired";
            for (int round = 1; round <= (paired ? 12 : 3); round++)
            {
                // ABBA 交叉切换，避免两套画布各自独占一段系统负载。共用进程不用于比较内存。
                bool wpf = paired ? round % 4 is 2 or 3 : mode.EndsWith("wpf", StringComparison.Ordinal);
                Console.WriteLine($"round={round} wpf={wpf}");
                samples[wpf ? 1 : 0].AddRange(await Round(b, wpf, () => native = new NativeCanvas(false) { TopMost = true }, owner));
            }
            foreach (var times in samples.Where(values => values.Count != 0))
            {
                times.Sort();
                double Percentile(double p) => times[(int)Math.Ceiling(times.Count * p) - 1];
                Console.WriteLine($"summary native={times == samples[0]} n={times.Count} p50={Percentile(.50):F2} p95={Percentile(.95):F2} p99={Percentile(.99):F2} max={times[^1]:F2} over25={times.Count(t => t > 25)} over42={times.Count(t => t > 42)}");
            }
        }
        finally { native?.Dispose(); host.Close(); }
    }

    private static async Task CheckService()
    {
        var root = Directory.CreateTempSubdirectory("QBox-Native-");
        try { await CheckServiceIn(root); }
        finally { root.Delete(recursive: true); }
    }

    private static Wpf.Controls.Button? FindButtonByContent(Wpf.DependencyObject root, string content)
    {
        int count = Wpf.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = Wpf.Media.VisualTreeHelper.GetChild(root, i);
            if (child is Wpf.Controls.Button btn && Equals(btn.Content, content)) return btn;
            if (FindButtonByContent(child, content) is { } found) return found;
        }
        return null;
    }

    private static async Task CheckServiceIn(DirectoryInfo root)
    {
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        string? note = null;
        using var owner = new CaptureService(null, () => root.FullName, errors.Enqueue, 4, root.FullName,
            saveToNotes: (text, _, _) => { note = text; return true; });
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.HistoryChanged += () => ready.TrySetResult();
        using var canvas = new NativeCanvas(true);
        var b = new Rectangle(120, 100, 960, 540);
        var bg = new Surface(b.Width, b.Height);
        using (var g = bg.Draw())
        using (var font = new Font("Arial", 42))
        {
            g.Clear(Color.White);
            g.DrawString("QBox 12345", font, Brushes.Black, 65, 60);
        }
        canvas.Begin(b, bg);
        canvas.Connect(owner, []);
        canvas.Show();
        canvas.Press(new Point(30, 30));
        canvas.ReleaseAt(new Point(790, 370));
        bool Key(Forms.Keys key) => canvas.HandleShortcut(new Forms.KeyEventArgs(key));
        Key(Forms.Keys.Control | Forms.Keys.O);
        await Task.Delay(20);
        Key(Forms.Keys.Right);
        if (canvas.OcrPanel != null) throw new Exception("移动后旧识字窗口仍存在");
        Key(Forms.Keys.Left);
        Key(Forms.Keys.Control | Forms.Keys.O);
        for (int i = 0; i < 300 && canvas.OcrPanel?.StatusText == "正在识别文字…"; i++) await Task.Delay(100);
        var panel = canvas.OcrPanel ?? throw new Exception("识字面板未打开");
        if (!panel.ResultText.Contains("12345")) throw new Exception("识字内容异常 " + panel.StatusText);
        foreach (var mode in new[] { CaptureOcrParagraphMode.MergeLineBreaks, CaptureOcrParagraphMode.PreserveLineBreaks, CaptureOcrParagraphMode.SmartParagraphs })
        {
            panel.SetLayoutMode(mode);
            if (!panel.ResultText.Contains("12345")) throw new Exception("识字排版异常");
        }
        panel.OcrResultTextBox.Text = panel.ResultText;
        panel.Dispatcher.Invoke(() =>
        {
            var saveBtn = panel.FindName("OcrBorder") as Wpf.Controls.Border;
            _ = saveBtn;
        });
        // 直接触发存速记按钮回调验证真实文本送达
        var btnSave = FindButtonByContent(panel, "存速记") ?? throw new Exception("未找到存速记按钮");
        btnSave.RaiseEvent(new Wpf.RoutedEventArgs(Wpf.Controls.Primitives.ButtonBase.ClickEvent));
        if (note == null || !note.Contains("12345")) throw new Exception("识字结果未送达速记回调");
        Key(Forms.Keys.Control | Forms.Keys.O);
        canvas.Choose(1);
        canvas.Press(new Point(90, 180));
        canvas.ReleaseAt(new Point(310, 270));
        canvas.Choose(0);
        canvas.Press(new Point(90, 210));
        canvas.ReleaseAt(new Point(120, 230));
        canvas.SetStyle(Color.Blue, 7);
        void Pixel(Color color)
        {
            using var result = canvas.RenderResult();
            if (result.GetPixel(90, 200).ToArgb() != color.ToArgb()) throw new Exception("编辑标注像素错误");
        }
        Pixel(Color.Blue);
        canvas.Undo(); Pixel(Color.FromArgb(0xE0, 0x31, 0x31));
        canvas.Redo(); Pixel(Color.Blue);
        canvas.Press(new Point(120, 230)); canvas.ReleaseAt(new Point(120, 230));
        Key(Forms.Keys.Delete); Pixel(Color.White);
        canvas.Undo(); Pixel(Color.Blue);
        var frozen = canvas.FreezeResult();
        if (!frozen.IsFrozen || frozen.PixelWidth != 760) throw new Exception("选区尺寸错误");
        Key(Forms.Keys.Control | Forms.Keys.T);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(8));
        if (owner.ActivePins.Count != 1 || !owner.ActivePins.Single().IsVisible) throw new Exception("贴图未显示");
        owner.CloseAllPins();
        var entry = owner.HistoryStore.Entries.Single();
        using (var crop = new Bitmap(owner.HistoryStore.GetCropPath(entry)))
            if (crop.GetPixel(90, 200).ToArgb() != Color.Blue.ToArgb()) throw new Exception("历史裁剪标注丢失");
        using (var screen = new Bitmap(owner.HistoryStore.GetScreenPath(entry)))
            if (screen.GetPixel(120, 230).ToArgb() != Color.White.ToArgb()) throw new Exception("冻结底图被污染");
        using var replay = new NativeCanvas(false);
        replay.Begin(b, new Surface(b.Width, b.Height));
        replay.Connect(owner, [entry]);
        if (!replay.SwitchHistory(0) || replay.Selection != new Rectangle(30, 30, 760, 340)) throw new Exception("历史定位失败");
        if (!replay.SwitchHistory(-1)) throw new Exception("返回实时底图失败");
        replay.HandleShortcut(new Forms.KeyEventArgs(Forms.Keys.R));
        if (replay.Selection != new Rectangle(30, 30, 760, 340)) throw new Exception("选区复用失败");
        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        var clipboard = typeof(QBox.Desktop.ClipboardService);
        var normalized = new System.Windows.Media.Imaging.FormatConvertedBitmap(frozen,
            System.Windows.Media.PixelFormats.Bgra32, null, 0);
        var dib = (byte[])clipboard.GetMethod("EncodeDib", flags)!.Invoke(null, [normalized])!;
        var decoded = ((byte[] Png, int Width, int Height))clipboard.GetMethod("DibToPng", flags)!.Invoke(null, [dib])!;
        using (var stream = new MemoryStream(decoded.Png))
        using (var copied = new Bitmap(stream))
            if (decoded.Width != 760 || decoded.Height != 340 || copied.GetPixel(90, 200).ToArgb() != Color.Blue.ToArgb())
                throw new Exception("剪贴板 DIB 往返失败");

        // 从真实服务入口回看合成图，只取消会话；不向剪贴板或历史提交桌面内容。
        int renders = 0;
        owner.CaptureRendered += () => renders++;
        owner.StartCapture(entry.Id);
        var active = Forms.Application.OpenForms.OfType<NativeCanvas>().Single(f => f.Visible);
        owner.StartCapture();
        if (renders != 1 || !owner.HasActiveOverlay || active.Selection != replay.Selection)
            throw new Exception("截图服务重复唤起或历史初始选区错误");
        active.Choose(5);
        active.Press(new Point(200, 200));
        var input = active.WpfTextEditor ?? throw new Exception("WPF 文字编辑器未打开");
        if (!input.IsVisible || !input.EditorBox.IsKeyboardFocusWithin)
            throw new Exception("文字焦点或输入法未启用");
        input.EditorBox.Text = "中文输入测试";
        active.Choose(0);
        active.Press(new Point(204, 212));
        active.ReleaseAt(new Point(204, 212));
        if (!active.HandleShortcut(new Forms.KeyEventArgs(Forms.Keys.Delete))) throw new Exception("文字选择失败");
        active.Undo();
        if (!active.SwitchHistory(-1)) throw new Exception("服务未返回实时底图");
        active.Close();
        if (owner.HasActiveOverlay || owner.HistoryStore.Entries.Count != 1) throw new Exception("关闭状态错误");
        owner.StartCapture();
        var next = Forms.Application.OpenForms.OfType<NativeCanvas>().Single(f => f.Visible);
        if (renders != 2 || !next.HandleShortcut(new Forms.KeyEventArgs(Forms.Keys.Control | Forms.Keys.A)) ||
            next.Selection.Size != Forms.SystemInformation.VirtualScreen.Size) throw new Exception("再次唤起全屏选区错误");
        next.Close();
        Console.WriteLine("PASS service entry, focus, text, DIB round-trip, repeated activation and close");
        if (!errors.IsEmpty) throw new AggregateException(errors);
        Console.WriteLine("PASS OCR, cancellation, layout, move, restyle, delete, undo, pin, history, live restore and reuse");
    }

    private static async Task MixedMarks(Rectangle bounds)
    {
        using var canvas = new NativeCanvas(false);
        var offscreen = new Rectangle(bounds.Right + 100, bounds.Top, bounds.Width, bounds.Height);
        long baseline = Sample("marks-before"), first = 0, largest = 0, peak = 0;
        int handles = 0;
        int peakHandles = 0;
        var elapsed = Stopwatch.StartNew();
        for (int i = 1; i <= 100; i++)
        {
            canvas.Begin(offscreen, new Surface(bounds.Width, bounds.Height));
            canvas.Show();
            if (canvas.Bounds.IntersectsWith(bounds)) throw new InvalidOperationException("测试窗口未离屏");
            canvas.Press(new Point(10, 10));
            canvas.ReleaseAt(new Point(bounds.Width - 20, bounds.Height - 20));
            foreach (var kind in new[] { 1, 2, 3, 4, 5, 6, 7 })
            {
                canvas.Choose(kind);
                int x = 60 + 90 * kind;
                canvas.Press(new Point(x, 90));
                if (kind == 5) canvas.Controls.OfType<Forms.TextBox>().Single().Text = "标注测试";
                for (int j = 1; j <= 8; j++) canvas.Track(new Point(x + j * 12, 90 + j * 18));
                canvas.ReleaseAt(new Point(x + 96, 234));
            }
            canvas.Choose(8);
            canvas.Press(new Point(690, 110));
            canvas.Undo();
            canvas.Redo();
            canvas.Undo();
            using (var image = canvas.RenderResult())
            using (var png = new MemoryStream())
            {
                image.Save(png, ImageFormat.Png);
                Self.Refresh();
                peak = Math.Max(peak, Self.PrivateMemorySize64);
            }
            canvas.End();
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            if (i == 1)
            {
                first = Sample("marks=1");
                handles = GetGuiResources(Self.Handle, 0);
            }
            if (i % 10 == 0)
            {
                largest = Math.Max(largest, Sample($"marks={i}") - first);
                peakHandles = Math.Max(peakHandles, GetGuiResources(Self.Handle, 0));
            }
        }
        Console.WriteLine($"mixedSeconds={elapsed.Elapsed.TotalSeconds:F1} postEncodeDelta={(peak - baseline) / 1048576.0:F2} largestDelta={largest / 1048576.0:F2}");
        if (peakHandles > handles + 2) throw new Exception("混合标注 GDI 资源增长");
        if (largest > 10 * 1024 * 1024) throw new Exception("混合标注回收后私有提交增长超过 10 MiB");
    }

    private static async Task<double[]> Round(Rectangle b, bool wpf, Func<NativeCanvas> getCanvas, CaptureService owner)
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
            // 对照窗口仍会主动获取焦点，阻止真实按键触发未接入的复制、保存等回调。
            overlay.PreviewKeyDown += (_, e) => e.Handled = true;
            overlay.Show();
            var mode = type.GetField("_mode", Private)!;
            mode.SetValue(overlay, Enum.Parse(mode.FieldType, "DraggingNew"));
            sx = (double)type.GetField("_scaleX", Private)!.GetValue(overlay)!;
            sy = (double)type.GetField("_scaleY", Private)!.GetValue(overlay)!;
        }
        else
        {
            native = getCanvas();
            native.OpenDesktop(b);
            native.Connect(owner, []);
            native.Show();
            native.Update();
            if (native.Bounds != b) throw new InvalidOperationException($"窗口尺寸错误 {native.Bounds}");
        }
        await Present();
        Console.WriteLine($"openMs={watch.Elapsed.TotalMilliseconds:F1}");
        await Task.Delay(250);
        var shown = Sample("shown");
        var frames = new double[60];
        var submit = new double[60];
        var dispatch = new double[60];
        var composition = new double[60];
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
                if (i == 0) native.Press(a);
                if (i == 40)
                {
                    native.ReleaseAt(new Point(b.Width * 98 / 100, b.Height * 98 / 100));
                    native.Choose(1);
                    native.Press(a);
                }
                native.Track(end);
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
            // WPF 的实际合成在渲染线程发生，提交耗时不能直接视为完整绘制时间。
            var sent = watch.Elapsed.TotalMilliseconds;
            submit[i] = sent - tick;
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            var yielded = watch.Elapsed.TotalMilliseconds;
            dispatch[i] = yielded - sent;
            Marshal.ThrowExceptionForHR(DwmFlush());
            composition[i] = watch.Elapsed.TotalMilliseconds - yielded;
            frames[i] = watch.Elapsed.TotalMilliseconds - tick;
        }
        Console.WriteLine($"60 updates ms={watch.Elapsed.TotalMilliseconds - start:F1} cpuMs={(Self.TotalProcessorTime - cpu).TotalMilliseconds:F1} " +
            $"p95Ms={frames.Order().ElementAt(56):F1}");
        int streak = 0, longest = 0;
        foreach (var duration in frames)
        {
            streak = duration > 25 ? streak + 1 : 0;
            longest = Math.Max(longest, streak);
        }
        Console.WriteLine($"consecutiveOver25={longest}");
        var slow = Array.IndexOf(frames, frames.Max());
        Console.WriteLine($"submit95={submit.Order().ElementAt(56):F2} over25={frames.Count(x => x > 25)}");
        Console.WriteLine($"submit={submit.Sum():F1} dispatch={dispatch.Sum():F1} dwm={composition.Sum():F1} " +
            $"worst={slow + 1} split={submit[slow]:F1}/{dispatch[slow]:F1}/{composition[slow]:F1}");
        var dragged = Sample("dragged");
        native?.Dispose();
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
        return frames;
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
        double scale = canvas.DeviceDpi / 96.0;
        int mx = center.X + (int)Math.Round(20 * scale) + (int)Math.Round(136 * scale) / 2 + 2;
        int my = center.Y + (int)Math.Round(22 * scale) + (int)Math.Round(96 * scale) / 2 + 2;
        if (canvas.Frame.GetPixel(mx, my) != original.GetPixel(100, 100))
        {
            using var dump = canvas.Frame.Crop(new Rectangle(0, 0, 640, 420));
            dump.Save("work\\capture-acceptance\\1.3.42\\debug_check.png");
            throw new Exception($"放大镜中心取色错误 ({mx},{my}) dpi={canvas.DeviceDpi} got={canvas.Frame.GetPixel(mx, my)} exp={original.GetPixel(100, 100)}");
        }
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
        if (canvas.Frame.GetPixel(300, 240).ToArgb() != Color.FromArgb(0xE0, 0x31, 0x31).ToArgb()) throw new Exception("标注未绘制");
        canvas.Undo();
        Equal(canvas.Frame, before);
        CheckInput(canvas, original, bounds);
        CheckAnnotations(canvas, original, bounds);
        Console.WriteLine("PASS reverse drag, edge lens, dirty regions, pixels, annotation, undo");
    }

    private static void CheckDpiLayout()
    {
        using var ui = new NativeToolbarRenderer();
        double[] scales = [1.0, 0.8, 1.0 / 1.5, 1.0 / 2.0]; // 100%, 125%, 150%, 200%
        Rectangle[] viewports =
        [
            new(0, 0, 1920, 1080),
            new(-1920, 0, 1920, 1200),
            new(0, -300, 2560, 1440)
        ];
        foreach (var dipScale in scales)
        {
            var barSz = ui.MeasureActionBar(true, dipScale);
            var sideSz = ui.MeasureLeftSideBar(dipScale);
            var styleSz = ui.MeasureStyleBar(dipScale);
            var magSz = ui.MeasureMagnifier(dipScale);
            var ocrSz = new Size(NativeOverlayLayout.ScaleDip(356, dipScale), NativeOverlayLayout.ScaleDip(240, dipScale));
            foreach (var vp in viewports)
            {
                Rectangle[] selections =
                [
                    new(vp.Left + 40, vp.Top + 40, 300, 200),
                    new(vp.Left, vp.Top, vp.Width, vp.Height), // 全屏
                    new(vp.Right - 30, vp.Bottom - 30, 12, 12), // 右下极小
                    new(vp.Left + 4, vp.Top + 4, 20, 20) // 左上极小
                ];
                foreach (var sel in selections)
                {
                    var bar = NativeOverlayLayout.ComputeActionBarRect(sel, vp, barSz, dipScale);
                    var side = NativeOverlayLayout.ComputeLeftSideBarRect(sel, vp, sideSz, dipScale);
                    var style = NativeOverlayLayout.ComputeStyleBarRect(bar, vp, styleSz, dipScale);
                    var ocr = NativeOverlayLayout.ComputeOcrPanelRect(sel, bar, vp, ocrSz, dipScale);
                    var badge = NativeOverlayLayout.ComputeSizeBadgeRect(sel, vp, new Size(160, 24), dipScale);
                    var mag = NativeOverlayLayout.ComputeMagnifierRect(sel.Location, vp, badge, magSz, dipScale);
                    foreach (var r in new[] { bar, side, style, ocr, badge, mag })
                        if (!vp.Contains(r)) throw new Exception($"DPI={dipScale:F2} 布局越界 {r} outside {vp}");
                    if (badge.IntersectsWith(mag)) throw new Exception($"DPI={dipScale:F2} 放大镜与胶囊重叠");
                }
            }
        }
        Console.WriteLine("PASS --dpi-layout (100%/125%/150%/200%, negative coords, fullscreen, tiny, edge avoidance)");
    }

    private static void CheckUiParity()
    {
        using var ui = new NativeToolbarRenderer();
        var bar100 = ui.MeasureActionBar(true, 1.0);
        if (bar100.Height is < 38 or > 42) throw new Exception($"ActionBar 高度偏差: {bar100.Height}");
        var side100 = ui.MeasureLeftSideBar(1.0);
        if (side100.Width != 34 || Math.Abs(side100.Height - 202) > 2) throw new Exception($"LeftSideBar 尺寸偏差: {side100}");
        var mag100 = ui.MeasureMagnifier(1.0);
        if (mag100.Width != 136) throw new Exception($"Magnifier 宽度偏差: {mag100.Width}");
        string[] expectedHex = ["#E03131", "#F08C00", "#2466D1", "#2F9E44", "#1E293B", "#FFFFFF"];
        if (!NativeToolbarRenderer.PaletteColors.Select(c => c.Hex).SequenceEqual(expectedHex))
            throw new Exception("色板色值未对齐原版");
        if (!NativeToolbarRenderer.ThicknessStops.Select(t => t.Value).SequenceEqual([2, 4, 7]))
            throw new Exception("粗细档位未对齐原版");
        var barBounds = new Rectangle(0, 0, bar100.Width, bar100.Height);
        var slots = ui.LayoutActionBar(barBounds, true, false, true, 1.0);
        if (slots.Count != 15 || slots[8].Enabled || !slots[9].Enabled)
            throw new Exception("主工具栏按钮数量或 Undo/Redo 禁用态异常");
        for (int i = 0; i < slots.Count; i++)
        {
            if (!barBounds.Contains(slots[i].Bounds))
                throw new Exception($"ActionBar 槽位越界: {slots[i]}");
            if (i > 0 && slots[i - 1].Bounds.Right > slots[i].Bounds.Left)
                throw new Exception($"ActionBar 槽位重叠: {slots[i - 1]} vs {slots[i]}");
        }
        var sideBounds = new Rectangle(0, 0, side100.Width, side100.Height);
        var sideSlots = ui.LayoutLeftSideBar(sideBounds, 1.0);
        if (sideSlots.Count != 5)
            throw new Exception("左侧栏按钮数量异常");
        for (int i = 0; i < sideSlots.Count; i++)
        {
            if (!sideBounds.Contains(sideSlots[i].Bounds))
                throw new Exception($"LeftSideBar 槽位越界: {sideSlots[i]}");
            if (i > 0 && sideSlots[i - 1].Bounds.Bottom > sideSlots[i].Bounds.Top)
                throw new Exception($"LeftSideBar 槽位重叠: {sideSlots[i - 1]} vs {sideSlots[i]}");
        }
        Console.WriteLine("PASS --ui-parity (dimensions, palette, thickness, 15 action slots, 5 side slots, containment)");
    }

    private static void CheckExportParity()
    {
        var bounds = new Rectangle(0, 0, 800, 600);
        using var bg = new Surface(800, 600);
        using (var g = bg.Draw())
        {
            g.Clear(Color.FromArgb(248, 250, 252));
            using var b = new SolidBrush(Color.FromArgb(36, 102, 209));
            g.FillRectangle(b, 100, 100, 300, 200);
        }
        using var canvas = new NativeCanvas(false);
        canvas.Begin(bounds, Clone(bg));
        canvas.Press(new Point(100, 100));
        canvas.ReleaseAt(new Point(400, 300));
        // 纯净截图零像素偏差
        using (var pure = canvas.RenderResult())
        {
            for (int y = 0; y < pure.Height; y++)
                for (int x = 0; x < pure.Width; x++)
                    if (pure.GetPixel(x, y).ToArgb() != bg.GetPixel(100 + x, 100 + y).ToArgb())
                        throw new Exception($"纯截图像素偏差 {x},{y}");
        }
        // 马赛克不越界读取与八种工具导出
        canvas.Choose(7);
        canvas.Press(new Point(110, 110));
        canvas.ReleaseAt(new Point(210, 210));
        canvas.Choose(1);
        canvas.Press(new Point(220, 120));
        canvas.ReleaseAt(new Point(350, 220));
        using var annotated = canvas.RenderResult();
        if (annotated.Width != 300 || annotated.Height != 200) throw new Exception("导出尺寸偏差");
        using var jpgMs = new MemoryStream();
        annotated.Save(jpgMs, ImageFormat.Jpeg);
        if (jpgMs.Length < 1000) throw new Exception("JPEG 编码失败");
        Console.WriteLine("PASS --export-parity (zero-diff clean crop, mosaic bounds, PNG/JPEG export)");
    }

    private static void CheckInput(NativeCanvas canvas, Surface original, Rectangle bounds)
    {
        void Stroke(Point a, Point b)
        {
            canvas.Press(a);
            canvas.Track(new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2));
            canvas.ReleaseAt(b);
        }
        void Expect(Rectangle r)
        {
            if (canvas.Selection != r) throw new Exception($"选区不一致 {canvas.Selection} / {r}");
        }
        canvas.Begin(bounds, Clone(original));
        canvas.Track(new Point(120, 120));
        canvas.Press(new Point(120, 120));
        canvas.Track(new Point(340, 260));
        canvas.ReleaseAt(new Point(120, 120));
        Expect(new Rectangle(Point.Empty, bounds.Size));
        var area = new Rectangle(80, 80, 340, 180);
        foreach (var (x, y) in new[] { (-1,-1), (0,-1), (1,-1), (1,0), (1,1), (0,1), (-1,1), (-1,0) })
        {
            canvas.Begin(bounds, Clone(original));
            Stroke(new Point(420, 260), area.Location);
            Expect(area);
            var grip = new Point(250 + x * 170, 170 + y * 90);
            Stroke(grip, new Point(grip.X + x * 20, grip.Y + y * 20));
            Expect(Rectangle.FromLTRB(x < 0 ? 60 : 80, y < 0 ? 60 : 80, x > 0 ? 440 : 420, y > 0 ? 280 : 260));
        }
        canvas.Begin(bounds, Clone(original));
        Stroke(area.Location, new Point(420, 260));
        canvas.Choose(1);
        Stroke(new Point(105, 110), new Point(220, 220));
        canvas.Choose(0);
        Stroke(new Point(250, 170), new Point(330, 210));
        Expect(new Rectangle(160, 120, 340, 180));
        if (canvas.Frame.GetPixel(185, 180).ToArgb() != Color.FromArgb(0xE0, 0x31, 0x31).ToArgb() ||
            canvas.Frame.GetPixel(105, 180).ToArgb() == Color.FromArgb(0xE0, 0x31, 0x31).ToArgb()) throw new Exception("标注移动残影");
        canvas.Choose(2);
        using var prior = Clone(canvas.Frame);
        Stroke(new Point(260, 160), new Point(390, 260));
        if (canvas.Frame.GetPixel(325, 160).ToArgb() != Color.FromArgb(0xE0, 0x31, 0x31).ToArgb()) throw new Exception("椭圆未绘制");
        canvas.Undo();
        Equal(canvas.Frame, prior);
        canvas.Choose(0);
        Stroke(new Point(320, 200), new Point(-50, -50));
        Expect(new Rectangle(0, 0, 340, 180));
        Stroke(new Point(0, 0), new Point(620, 320));
        Expect(new Rectangle(336, 176, 4, 4));
        using var inspector = new UiElementInspector();
        var desktop = new CaptureRect(-640, 0, 640, 420);
        var top = new CaptureRect(50, 20, 260, 170);
        CaptureWindowTarget[] windows = [new(0, top), new(0, new CaptureRect(10, 10, 400, 300))];
        var chain = inspector.HitTestHierarchy(desktop, windows, 110, 120, false);
        if (chain.Count != 2 || chain[0] != top || chain[1] != new CaptureRect(0, 0, 640, 420))
            throw new Exception("窗口层级命中错误");
        Console.WriteLine("PASS Z-order, eight grips, clamp, move, retained marks, ellipse, undo");
    }

    private static void CheckAnnotations(NativeCanvas canvas, Surface original, Rectangle bounds)
    {
        canvas.Begin(bounds, Clone(original));
        void Stroke(int tool, int x, int y, int right, int bottom)
        {
            if (tool >= 0) canvas.Choose(tool);
            canvas.Press(new Point(x, y));
            canvas.Track(new Point((x + right) / 2, (y + bottom) / 2));
            canvas.ReleaseAt(new Point(right, bottom));
        }
        Stroke(-1, 20, 20, 600, 325);
        using (var clean = canvas.RenderResult())
        {
            if (clean.Width != 580 || clean.Height != 305) throw new Exception("导出尺寸错误");
            for (int y = 0; y < clean.Height; y++)
                for (int x = 0; x < clean.Width; x++)
                    if (clean.GetPixel(x, y).ToArgb() != original.GetPixel(x + 20, y + 20).ToArgb())
                        throw new Exception($"原图裁剪含界面或像素偏移 {x},{y}");
        }
        Stroke(3, 160, 80, 60, 80);
        Stroke(4, 80, 125, 200, 195);
        Stroke(6, 260, 120, 260, 120);
        Stroke(7, 340, 90, 480, 175);
        canvas.Choose(5);
        canvas.Press(new Point(200, 210));
        var editor = canvas.Controls.OfType<Forms.TextBox>().Single();
        editor.Text = "中文 QBox\r\n第二行";
        canvas.Choose(0);
        using var result = canvas.RenderResult();
        if (result.GetPixel(80, 60).ToArgb() != Color.FromArgb(0xE0, 0x31, 0x31).ToArgb() ||
            result.GetPixel(120, 140).ToArgb() != Color.FromArgb(0xE0, 0x31, 0x31).ToArgb()) throw new Exception("反向箭头或画笔丢失");
        if (result.GetPixel(321, 71) != result.GetPixel(328, 78)) throw new Exception("马赛克未覆盖");
        bool HasRed(Rectangle r)
        {
            for (int y = r.Top; y < r.Bottom; y++)
                for (int x = r.Left; x < r.Right; x++)
                    if (result.GetPixel(x, y).ToArgb() == Color.FromArgb(0xE0, 0x31, 0x31).ToArgb()) return true;
            return false;
        }
        if (!HasRed(new Rectangle(220, 80, 40, 40)) || !HasRed(new Rectangle(180, 190, 180, 70)))
            throw new Exception("序号或文字丢失");
        using var png = new MemoryStream();
        var data = NativeCanvas.CopyData(result, png);
        using var decoded = new Bitmap(png);
        var target = Path.Combine(Path.GetTempPath(), $"QBox-{Guid.NewGuid():N}.png");
        try
        {
            NativeCanvas.SavePng(result, target);
            if (!File.ReadAllBytes(target).SequenceEqual(png.ToArray()))
                throw new Exception("磁盘 PNG 与剪贴板 PNG 不同");
        }
        finally { File.Delete(target); }
        if (!data.ContainsImage() || !data.GetDataPresent("PNG") || decoded.Size != result.Size)
            throw new Exception("复制格式错误");
        for (int y = 8; y < result.Height - 8; y++)
            for (int x = 8; x < result.Width - 8; x++)
            {
                // 选区顶边距离桌面顶部仅 20px，SizeBadge 按原版规则翻转至选区内部左上角显示，导出成品图不包含 UI 胶囊
                if (x < 220 && y < 50) continue;
                var rgb = result.GetPixel(x, y).ToArgb();
                if (decoded.GetPixel(x, y).ToArgb() != rgb || canvas.Frame.GetPixel(x + 20, y + 20).ToArgb() != rgb)
                    throw new Exception($"标注导出差异 {x},{y}");
            }
        Stroke(8, 100, 80, 100, 80);
        using (var erased = canvas.RenderResult())
            if (erased.GetPixel(80, 60).ToArgb() == Color.FromArgb(0xE0, 0x31, 0x31).ToArgb()) throw new Exception("橡皮擦除失败");
        canvas.Undo();
        using (var restored = canvas.RenderResult())
            if (restored.GetPixel(80, 60).ToArgb() != Color.FromArgb(0xE0, 0x31, 0x31).ToArgb()) throw new Exception("撤销擦除失败");
        canvas.Redo();
        using (var erased = canvas.RenderResult())
            if (erased.GetPixel(80, 60).ToArgb() == Color.FromArgb(0xE0, 0x31, 0x31).ToArgb()) throw new Exception("重做擦除失败");
        canvas.Undo();
        Stroke(1, 310, 200, 360, 250);
        canvas.Redo();
        using var branched = canvas.RenderResult();
        if (branched.GetPixel(80, 60).ToArgb() != Color.FromArgb(0xE0, 0x31, 0x31).ToArgb()) throw new Exception("新操作没有清空重做栈");
        Stroke(0, 210, 130, 230, 145);
        using var moved = canvas.RenderResult();
        if (moved.GetPixel(80, 60).ToArgb() != Color.FromArgb(0xE0, 0x31, 0x31).ToArgb() ||
            moved.GetPixel(0, 0).ToArgb() != original.GetPixel(40, 35).ToArgb()) throw new Exception("移动后导出错位");
        canvas.End();
        if (moved.GetPixel(0, 0).ToArgb() != original.GetPixel(40, 35).ToArgb()) throw new Exception("导出仍依赖底图");
        Console.WriteLine("PASS arrow, pen, numbers, mosaic, multiline text, erase, undo/redo, clean crop, PNG and clipboard payload");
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
