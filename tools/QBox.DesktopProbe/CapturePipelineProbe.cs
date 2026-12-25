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

            // 验证 PNG 与 JPEG 原子覆盖保存、魔数一致以及目标被锁定时保留旧字节并清理临时文件。
            var saveDir = Directory.CreateTempSubdirectory("QBox-AtomicSave-");
            try
            {
                var pngPath = Path.Combine(saveDir.FullName, "out.png");
                var jpgPath = Path.Combine(saveDir.FullName, "out.jpg");
                var jpegPath = Path.Combine(saveDir.FullName, "out.jpeg");
                CaptureService.SaveBitmapToFileAtomic(crop, pngPath);
                CaptureService.SaveBitmapToFileAtomic(crop, jpgPath);
                CaptureService.SaveBitmapToFileAtomic(crop, jpegPath);
                var pngHead = File.ReadAllBytes(pngPath);
                var jpgHead = File.ReadAllBytes(jpgPath);
                var jpegHead = File.ReadAllBytes(jpegPath);
                if (pngHead.Length < 4 || pngHead[0] != 0x89 || pngHead[1] != 0x50 || pngHead[2] != 0x4E || pngHead[3] != 0x47)
                    throw new InvalidDataException("PNG 扩展名与实际编码不符");
                if (jpgHead.Length < 3 || jpgHead[0] != 0xFF || jpgHead[1] != 0xD8 || jpgHead[2] != 0xFF ||
                    jpegHead.Length < 3 || jpegHead[0] != 0xFF || jpegHead[1] != 0xD8 || jpegHead[2] != 0xFF)
                    throw new InvalidDataException("JPEG 扩展名与实际编码不符");

                // 覆盖保存并锁定目标：失败后旧字节不变，临时文件已清理。
                var sentinel = "OLD-CONTENT"u8.ToArray();
                File.WriteAllBytes(pngPath, sentinel);
                using (var lockStream = new FileStream(pngPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var failed = false;
                    try { CaptureService.SaveBitmapToFileAtomic(crop, pngPath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
                    if (!failed) throw new InvalidDataException("锁定目标不应被覆盖");
                }
                if (!File.ReadAllBytes(pngPath).SequenceEqual(sentinel))
                    throw new InvalidDataException("覆盖失败时旧文件字节被修改");
                if (Directory.GetFiles(saveDir.FullName, "*.tmp").Length != 0)
                    throw new InvalidDataException("覆盖失败后残留临时文件");
            }
            finally { saveDir.Delete(recursive: true); }

            // 验证受保护 OCR 复制在序列号不一致时返回 SkippedConflict 且不覆盖系统剪贴板。
            using (var guardService = (CaptureService)Activator.CreateInstance(type, [null, (Func<string?>)(() => null),
                (Action<Exception>)errors.Add, 30, root.FullName, null, null, null])!)
            {
                var wrongSeq = unchecked(QBox.Windows.Clipboard.NativeClipboard.GetSequenceNumber() + 12345u);
                var conflict = guardService.CopyOcrTextGuarded("不应覆盖", wrongSeq);
                if (conflict != QBox.Windows.Clipboard.ClipboardWriteStatus.SkippedConflict)
                    throw new InvalidDataException($"预期 SkippedConflict，实际 {conflict}");
                if (guardService.CopyOcrTextGuarded("   ", null) != QBox.Windows.Clipboard.ClipboardWriteStatus.Failed)
                    throw new InvalidDataException("空 OCR 文本不应返回成功");
            }

            // F07/R5：验证持久化回调返回 false 时绝不误报成功，且保留重试能力。
            var saveCalls = 0;
            var failNext = true;
            var ocrWin = new OcrWorkbenchWindow(
                crop,
                new CaptureOcrResult("Hello OCR", []),
                (_, _) => QBox.Windows.Clipboard.ClipboardWriteStatus.Written,
                _ => { },
                null,
                false,
                saveToNotes: (_, _) => { saveCalls++; return !failNext; });
            var resultBox = (System.Windows.Controls.TextBox)ocrWin.FindName("ResultTextBox");
            var statusText = (System.Windows.Controls.TextBlock)ocrWin.FindName("StatusSummaryText");
            resultBox.Text = "Hello OCR";
            var onSave = typeof(OcrWorkbenchWindow).GetMethod("OnSaveToNotesClick", Private)!;
            onSave.Invoke(ocrWin, [ocrWin, new System.Windows.RoutedEventArgs()]);
            if (!statusText.Text.Contains("失败", StringComparison.Ordinal))
                throw new InvalidDataException($"R5 复现失败：持久化失败却提示：{statusText.Text}");
            failNext = false;
            onSave.Invoke(ocrWin, [ocrWin, new System.Windows.RoutedEventArgs()]);
            if (!statusText.Text.Contains("已将原图", StringComparison.Ordinal))
                throw new InvalidDataException($"重试保存应成功，实际：{statusText.Text}");
            onSave.Invoke(ocrWin, [ocrWin, new System.Windows.RoutedEventArgs()]);
            if (saveCalls != 2 || !statusText.Text.Contains("未重复建卡", StringComparison.Ordinal))
                throw new InvalidDataException($"重复点击应防重，实际调用={saveCalls}，提示={statusText.Text}");
            ocrWin.Close();

            Console.WriteLine("Capture pipeline and OCR selection checks passed");
        }
        finally { root.Delete(recursive: true); }
    }
}
