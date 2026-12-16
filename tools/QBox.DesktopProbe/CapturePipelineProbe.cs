using System.IO;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QBox.Core.Capture;
using QBox.Core.Search;
using QBox.Desktop;
using QBox.Desktop.Capture;
using QBox.Windows.Capture;

internal static class CapturePipelineProbe
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static void Run()
    {
        // 仅构造离屏控件，用合成像素测试回溯与排版，不捕获真实桌面或写系统剪贴板。
        var app = new App();
        app.InitializeComponent();
        var root = Directory.CreateTempSubdirectory("QBox-CaptureProbe-");
        try
        {
            var screen = new CapturedScreen(0, 0, 32, 32, new byte[4096], null, []);
            new Random(37).NextBytes(screen.BgraPixels);
            var desktop = BitmapSource.Create(32, 32, 96, 96, PixelFormats.Bgra32, null, screen.BgraPixels, screen.Stride);
            var crop = new RenderTargetBitmap(8, 8, 96, 96, PixelFormats.Pbgra32);
            crop.Freeze();
            var errors = new List<Exception>();
            var type = typeof(MainWindow).Assembly.GetType("QBox.Desktop.Capture.CaptureService")!;
            var service = Activator.CreateInstance(type, [null, (Func<string?>)(() => null),
                (Action<Exception>)errors.Add, 30, root.FullName, null, null, null])!;
            byte[] Encode() => (byte[])type.GetMethod("CropPng", Private)!.Invoke(service, [crop])!;
            void Record(int x) => type.GetMethod("RecordCaptureHistory", Private)!.Invoke(service,
                [screen, new CaptureRect(x, 0, 8, 8), crop, x == 1 ? null : desktop]);
            using ((IDisposable)service)
            {
                Record(0);
                type.GetMethod("ClearHistory")!.Invoke(service, null);
                Record(1);
                Record(2);
                if (!ReferenceEquals(Encode(), Encode())) throw new InvalidDataException("冻结截图重复编码");
            }
            if (errors.Count > 0) throw new AggregateException(errors);
            var store = new CaptureHistoryStore(Path.Combine(root.FullName, "capture-history"));
            // 关闭后保存走原始像素路径，复制和贴图复用冻结底图，两条路径应输出相同的整屏 PNG。
            if (!desktop.IsFrozen || store.Entries.Count != 2 ||
                !File.ReadAllBytes(store.GetScreenPath(store.Entries[0])).SequenceEqual(
                    File.ReadAllBytes(store.GetScreenPath(store.Entries[1]))))
                throw new InvalidDataException("整屏历史内容不一致");
            if (!store.Entries.Select(item => item.Selection.X).SequenceEqual([2, 1]) ||
                store.Entries.Any(item => !File.Exists(store.GetScreenPath(item)) ||
                    !File.ReadAllBytes(store.GetCropPath(item)).SequenceEqual(Encode())))
                throw new InvalidDataException("清空后历史重现、顺序错误或退出时截图未写完");

            // 模拟识别尚未完成时切换选区，验证旧请求失效且排版入口不再持有之前的图文。
            var overlayType = typeof(CaptureOverlayWindow);
            var overlay = (CaptureOverlayWindow)Activator.CreateInstance(overlayType, Private, null,
                [screen, new CaptureRegionHistory(), store.Entries.ToArray(), null, null, null, null, null, null,
                    null, null, null, null, null, -1], null)!;
            FieldInfo Field(string name) => overlayType.GetField(name, Private)!;
            var gate = (LatestQueryGate)Field("_ocrGate").GetValue(overlay)!;
            using var request = gate.Begin();
            Field("_latestOcrBitmap").SetValue(overlay, crop);
            Field("_latestOcrResult").SetValue(overlay, new CaptureOcrResult("旧选区", []));
            overlayType.GetMethod("SelectFullScreen", Private)!.Invoke(overlay, null);
            if (gate.IsCurrent(request) || Field("_latestOcrBitmap").GetValue(overlay) != null ||
                Field("_latestOcrResult").GetValue(overlay) != null)
                throw new InvalidDataException("重选后残留旧 OCR 请求或图文");
            overlay.Close();
            Console.WriteLine("Capture pipeline and OCR selection checks passed");
        }
        finally { root.Delete(recursive: true); }
    }
}
