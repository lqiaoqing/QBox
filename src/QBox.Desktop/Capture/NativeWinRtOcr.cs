using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QBox.Core.Capture;
using DrawingColor = System.Drawing.Color;
using DrawingPixelFormat = System.Drawing.Imaging.PixelFormat;
using MediaPixelFormats = System.Windows.Media.PixelFormats;

namespace QBox.Desktop.Capture;

/// <summary>
/// 零外部 NuGet 依赖的 Windows 10/11 原生离线 OCR 引擎（直连 WinRT COM Windows.Media.Ocr，内置双通道各向异性超分与视觉行聚类融合）。
/// </summary>
internal static class NativeWinRtOcr
{
    private const int BitmapPixelFormatBgra8 = 87;

    private static Guid IidIBufferFactory = new("71af914d-c10f-484b-bc50-14bc623b3a27");
    private static Guid IidIBuffer = new("905a0fe0-bc53-11df-8c49-001e4fc686da");
    private static Guid IidIBufferByteAccess = new("905a0fef-bc53-11df-8c49-001e4fc686da");
    private static Guid IidISoftwareBitmapStatics = new("df0385db-672f-4a9d-806e-c2442f343e86");
    private static Guid IidIOcrEngineStatics = new("5bffa85a-3384-3540-9940-699120d428a8");
    private static Guid IidIOcrEngine = new("5a14bc41-5b76-3140-b680-8825562683ac");
    private static Guid IidIOcrResult = new("9bd235b2-175b-3d6a-92e2-388c206e2f63");
    private static Guid IidIOcrLine = new("0043a16f-e31f-3a24-899c-d444bd088124");
    private static Guid IidIOcrWord = new("3c2a477a-5cd9-3525-ba2a-23d1e0a68a1d");
    private static Guid IidIAsyncInfo = new("00000036-0000-0000-C000-000000000046");

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRtRect
    {
        public float X;
        public float Y;
        public float Width;
        public float Height;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateBufferDelegate(nint thisPtr, uint capacity, out nint buffer);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetBufferPtrDelegate(nint thisPtr, out nint dataPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PutBufferLengthDelegate(nint thisPtr, uint length);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateCopyFromBufferDelegate(nint thisPtr, nint sourceBuffer, int format, int width, int height, out nint softwareBitmap);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPtrOutDelegate(nint thisPtr, out nint result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int TryCreateFromLanguageDelegate(nint thisPtr, nint language, out nint engine);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RecognizeAsyncDelegate(nint thisPtr, nint softwareBitmap, out nint asyncOp);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetInt32OutDelegate(nint thisPtr, out int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetUInt32OutDelegate(nint thisPtr, out uint value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VectorGetAtDelegate(nint thisPtr, uint index, out nint item);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetBoundingRectDelegate(nint thisPtr, out WinRtRect rect);

    /// <summary>
    /// 对给定 WPF 位图执行离线 OCR 识别：若本地已配置 RapidOCR v4 ONNX 增强引擎则优先调用，否则使用 Windows 原生双通道超分。
    /// </summary>
    public static Task<CaptureOcrResult> RecognizeAsync(BitmapSource source, CaptureOcrLayoutOptions? layoutOptions = null) =>
        RecognizeForLanguageAsync(source, layoutOptions, null, CancellationToken.None);

    internal static async Task<CaptureOcrResult> RecognizeForLanguageAsync(BitmapSource source, CaptureOcrLayoutOptions? layoutOptions,
        RapidOcrLanguage? language, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        var origW = source.PixelWidth;
        var origH = source.PixelHeight;
        if (origW <= 2 || origH <= 2)
            return new CaptureOcrResult(string.Empty, []);

        if (RapidOcrBridge.IsActive)
        {
            var rapidRes = await RapidOcrBridge.TryRecognizeAsync(source, layoutOptions, language, token).ConfigureAwait(false);
            if (rapidRes != null && !rapidRes.IsEmpty)
                return rapidRes;
        }

        token.ThrowIfCancellationRequested();
        BitmapSource bgraSource = source.Format == MediaPixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, MediaPixelFormats.Bgra32, null, 0);
        var rawBgra = new byte[origW * origH * 4];
        bgraSource.CopyPixels(rawBgra, origW * 4, 0);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await Task.Run(() => RecognizeHighAccuracy(rawBgra, origW, origH, layoutOptions), token).ConfigureAwait(false);
        sw.Stop();
        return result with { EngineName = "Windows 离线超分", ElapsedMs = sw.ElapsedMilliseconds };
    }

    /// <summary>
    /// 对原始 BGRA32 图像执行斜杠零镂空预处理、原尺寸保真通道与各向异性超分通道双路识别，并融合结果。
    /// </summary>
    internal static CaptureOcrResult RecognizeHighAccuracy(
        byte[] origBgra,
        int origWidth,
        int origHeight,
        CaptureOcrLayoutOptions? layoutOptions = null)
    {
        if (origWidth <= 2 || origHeight <= 2 || origBgra.Length < origWidth * origHeight * 4)
            return new CaptureOcrResult(string.Empty, []);

        // 预处理：检测并镂空等宽字体中的斜杠 0（消除斜杠 0 被误识为 9 或 e）
        var cleanBgra = DeslashMonospaceZeros(origBgra, origWidth, origHeight);

        // 极小文字选区额外倍增缩放系数
        var baseBoost = (origWidth < 140 || origHeight < 42) ? 1.35 : 1.0;

        // 并行执行双通道各向异性超分，显著降低 Shift+C 识别延迟
        var taskA = Task.Run(() =>
        {
            var (pixelsA, wA, hA, sxA, syA, padA) = BuildAnisotropicBgraPass(
                cleanBgra, origWidth, origHeight, 1.42 * baseBoost, 1.78 * baseBoost, bridgeWeight: 5);
            var wordsA = RecognizeWordsCore(pixelsA, wA, hA, origWidth, origHeight, sxA, syA, padA);
            return CaptureFormatting.ClusterWordsIntoLines(wordsA);
        });

        var taskB = Task.Run(() =>
        {
            var (pixelsB, wB, hB, sxB, syB, padB) = BuildAnisotropicBgraPass(
                cleanBgra, origWidth, origHeight, 1.45 * baseBoost, 1.82 * baseBoost, bridgeWeight: 4);
            var wordsB = RecognizeWordsCore(pixelsB, wB, hB, origWidth, origHeight, sxB, syB, padB);
            return CaptureFormatting.ClusterWordsIntoLines(wordsB);
        });

        Task.WaitAll(taskA, taskB);
        var reconciledLines = CaptureFormatting.ReconcileMultiPassLines(taskA.Result, taskB.Result);

        // 若超分桥接通道出现了粗体笔画粘连（如粗体直角引号「截->贜、「最->儼、记录->记剥），则启用 1.0x 原生保真通道消解粗体粘连并找回浅色代码胶囊
        if (reconciledLines.Any(l => CaptureFormatting.HasBoldFusionOrDroppedPill(l.Text)))
        {
            var wordsNative = RecognizeWordsCore(cleanBgra, origWidth, origHeight, origWidth, origHeight, 1.0, 1.0, 0);
            var linesNative = CaptureFormatting.ClusterWordsIntoLines(wordsNative);
            reconciledLines = CaptureFormatting.ReconcileMultiPassLines(linesNative, reconciledLines);
        }

        reconciledLines = RestoreLeadingChineseNumerals(cleanBgra, origWidth, origHeight, reconciledLines);

        var tempResult = new CaptureOcrResult(string.Join(Environment.NewLine, reconciledLines.Select(l => l.Text)), reconciledLines);
        var formattedText = CaptureFormatting.FormatOcrResult(tempResult, layoutOptions ?? CaptureOcrLayoutOptions.Default);
        return new CaptureOcrResult(formattedText, reconciledLines);
    }

    /// <summary>
    /// 检测并镂空等宽字体中的斜杠零（0 内部带斜线，易被 Windows OCR 误判为 9 或 e）。
    /// 严格校验等宽数字 0 的尺寸、外圈闭合椭圆、左上与右下对角留白孔洞以及从左下到右上的内部斜线，绝不误伤 8/B/o/u。
    /// </summary>
    private static byte[] DeslashMonospaceZeros(byte[] srcBgra, int width, int height)
    {
        var dst = new byte[srcBgra.Length];
        Buffer.BlockCopy(srcBgra, 0, dst, 0, srcBgra.Length);
        if (width < 12 || height < 14) return dst;

        var lum = new int[width * height];
        for (var i = 0; i < lum.Length; i++)
        {
            var idx = i * 4;
            lum[i] = (srcBgra[idx + 2] * 77 + srcBgra[idx + 1] * 150 + srcBgra[idx] * 29) >> 8;
        }

        for (var y0 = 1; y0 < height - 14; y0++)
        {
            for (var x0 = 1; x0 < width - 10; x0++)
            {
                var matched = false;
                for (var ch = 11; ch <= 13 && !matched; ch++)
                {
                    if (y0 + ch >= height) continue;
                    for (var cw = 7; cw <= 8 && !matched; cw++)
                    {
                        if (x0 + cw >= width) continue;
                        if (!IsSlashedZeroGlyphBox(lum, width, height, x0, y0, cw, ch)) continue;

                        // 仅将椭圆中心斜线区（保留上下 2px、左右 2px 外圈轮廓）恢复为浅色背景
                        for (var yy = y0 + 2; yy <= y0 + ch - 3; yy++)
                        {
                            for (var xx = x0 + 2; xx <= x0 + cw - 3; xx++)
                            {
                                var p = (yy * width + xx) * 4;
                                dst[p] = 245;
                                dst[p + 1] = 245;
                                dst[p + 2] = 245;
                            }
                        }
                        matched = true;
                    }
                }
            }
        }

        return dst;
    }

    private static bool IsSlashedZeroGlyphBox(int[] lum, int width, int height, int x0, int y0, int cw, int ch)
    {
        if (x0 < 2 || y0 < 3 || x0 + cw + 2 >= width || y0 + ch + 3 >= height)
            return false;

        // 1. 独立字符四周隔离带校验：上下各 3 行、左右各 1 列必须全部为明亮背景（兼容紧贴括号的 (0,0) 并排除汉字内部局部笔画）
        for (var y = y0 - 3; y <= y0 - 1; y++)
        {
            for (var x = x0 - 1; x <= x0 + cw; x++)
                if (lum[y * width + x] < 195) return false;
        }
        for (var y = y0 + ch; y <= y0 + ch + 2; y++)
        {
            for (var x = x0 - 1; x <= x0 + cw; x++)
                if (lum[y * width + x] < 195) return false;
        }
        for (var y = y0; y < y0 + ch; y++)
        {
            if (lum[y * width + (x0 - 1)] < 190) return false;
            if (lum[y * width + (x0 + cw)] < 190) return false;
        }

        // 2. 椭圆四角圆弧留白（四角亮度 >= 185，排除 B/D/E/H/I/M/N 等直角字母）
        if (lum[y0 * width + x0] < 185 || lum[y0 * width + (x0 + cw - 1)] < 185) return false;
        if (lum[(y0 + ch - 1) * width + x0] < 185 || lum[(y0 + ch - 1) * width + (x0 + cw - 1)] < 185) return false;

        // 3. 顶部与底部弧线居中闭合
        int topDark = 0, botDark = 0;
        for (var x = x0 + 2; x <= x0 + cw - 3; x++)
        {
            if (lum[y0 * width + x] < 155) topDark++;
            if (lum[(y0 + ch - 1) * width + x] < 155) botDark++;
        }
        if (topDark < 2 || botDark < 2) return false;

        // 4. 左右外侧竖壁在腰部（cy）必须笔直连续（排除腰部内缩的 8，以及左下开口的 9、右下开口的 e）
        var cy = y0 + ch / 2;
        for (var y = y0 + 2; y <= y0 + ch - 3; y++)
        {
            var lMin = Math.Min(lum[y * width + x0], lum[y * width + x0 + 1]);
            var rMin = Math.Min(lum[y * width + x0 + cw - 1], lum[y * width + x0 + cw - 2]);
            if (lMin >= 165 || rMin >= 165) return false;
        }
        if (lum[cy * width + x0] >= 150 || lum[cy * width + (x0 + cw - 1)] >= 150) return false;

        // 5. 字怀内部对角特征：左上与右下孔洞存在明显高光留白 (>= 210)，且中心存在斜线暗像素
        int ulHoleMax = 0, lrHoleMax = 0;
        for (var y = y0 + 2; y <= y0 + 4; y++)
        {
            for (var x = x0 + 2; x <= x0 + 3; x++)
                ulHoleMax = Math.Max(ulHoleMax, lum[y * width + x]);
        }
        for (var y = y0 + ch - 5; y <= y0 + ch - 3; y++)
        {
            for (var x = x0 + cw - 4; x <= x0 + cw - 3; x++)
                lrHoleMax = Math.Max(lrHoleMax, lum[y * width + x]);
        }
        if (ulHoleMax < 210 || lrHoleMax < 210) return false;
        if (lum[(cy - 1) * width + (x0 + 2)] < 175) return false;

        int centerSlashDark = 0;
        for (var y = cy - 1; y <= cy + 1; y++)
        {
            for (var x = x0 + 2; x <= x0 + cw - 3; x++)
            {
                if (lum[y * width + x] < 155) centerSlashDark++;
            }
        }

        return centerSlashDark is >= 2 and <= 8;
    }

    /// <summary>
    /// 当标题行以顿号「、」开头（Windows OCR 漏检了顿号左侧由纯横线构成的汉字数字「一/二/三」）时，
    /// 直接扫描顿号左侧字符区的水平暗笔画条数并还原「一、/二、/三、」。
    /// </summary>
    private static IReadOnlyList<CaptureOcrLine> RestoreLeadingChineseNumerals(
        byte[] bgra,
        int width,
        int height,
        IReadOnlyList<CaptureOcrLine> lines)
    {
        if (lines.Count == 0) return lines;
        var result = new List<CaptureOcrLine>(lines.Count);
        foreach (var line in lines)
        {
            var trimmed = line.Text.TrimStart();
            if (trimmed.StartsWith('、') && line.Bounds.X >= 10)
            {
                var numeral = DetectHorizontalBarNumeral(bgra, width, height, line.Bounds);
                if (numeral != null)
                {
                    var newBounds = new CaptureRect(
                        Math.Max(0, line.Bounds.X - line.Bounds.Height - 4),
                        line.Bounds.Y,
                        line.Bounds.Width + Math.Min(line.Bounds.X, line.Bounds.Height + 4),
                        line.Bounds.Height);
                    result.Add(new CaptureOcrLine(numeral + trimmed, newBounds, line.Words));
                    continue;
                }
            }
            result.Add(line);
        }
        return result;
    }

    private static string? DetectHorizontalBarNumeral(byte[] bgra, int width, int height, CaptureRect lineBounds)
    {
        var scanW = Math.Clamp(lineBounds.Height + 8, 12, 36);
        var x0 = Math.Max(0, lineBounds.X - scanW);
        var x1 = Math.Max(x0, lineBounds.X - 2);
        var y0 = Math.Max(0, lineBounds.Y - 2);
        var y1 = Math.Min(height - 1, lineBounds.Bottom + 2);
        if (x1 - x0 < 8 || y1 - y0 < 8) return null;

        var bandCount = 0;
        var inBand = false;
        var gapRows = 0;
        for (var y = y0; y <= y1; y++)
        {
            var darkPixels = 0;
            for (var x = x0; x <= x1; x++)
            {
                var idx = (y * width + x) * 4;
                var lum = (bgra[idx + 2] * 77 + bgra[idx + 1] * 150 + bgra[idx] * 29) >> 8;
                if (lum < 165) darkPixels++;
            }

            if (darkPixels >= 6)
            {
                if (!inBand && (bandCount == 0 || gapRows >= 2))
                {
                    bandCount++;
                    inBand = true;
                }
                gapRows = 0;
            }
            else if (darkPixels <= 2)
            {
                inBand = false;
                gapRows++;
            }
        }

        return bandCount switch
        {
            1 => "一",
            2 => "二",
            3 => "三",
            _ => null
        };
    }

    private static (byte[] Pixels, int Width, int Height, double ScaleX, double ScaleY, int Pad) BuildAnisotropicBgraPass(
        byte[] origBgra,
        int origWidth,
        int origHeight,
        double scaleX,
        double scaleY,
        int bridgeWeight)
    {
        var outW = Math.Max(4, (int)(origWidth * scaleX));
        var outH = Math.Max(4, (int)(origHeight * scaleY));

        using var srcBmp = new Bitmap(origWidth, origHeight, DrawingPixelFormat.Format32bppArgb);
        var srcData = srcBmp.LockBits(new Rectangle(0, 0, origWidth, origHeight), ImageLockMode.WriteOnly, DrawingPixelFormat.Format32bppArgb);
        Marshal.Copy(origBgra, 0, srcData.Scan0, origBgra.Length);
        srcBmp.UnlockBits(srcData);

        using var dstBmp = new Bitmap(outW, outH, DrawingPixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(dstBmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.Clear(DrawingColor.White);
            g.DrawImage(srcBmp, 0, 0, outW, outH);
        }

        var dstData = dstBmp.LockBits(new Rectangle(0, 0, outW, outH), ImageLockMode.ReadOnly, DrawingPixelFormat.Format32bppArgb);
        var bytes = new byte[outW * outH * 4];
        Marshal.Copy(dstData.Scan0, bytes, 0, bytes.Length);
        dstBmp.UnlockBits(dstData);

        if (bridgeWeight > 1)
        {
            // 水平微桥接：在保持字怀清晰的前提下弥合中文左右偏旁 1px 缝隙，消除「钅+昔」「亻+立」拆字。
            var copy = new byte[bytes.Length];
            Buffer.BlockCopy(bytes, 0, copy, 0, bytes.Length);
            for (var y = 0; y < outH; y++)
            {
                var row = y * outW * 4;
                for (var x = 1; x < outW - 1; x++)
                {
                    var idx = row + x * 4;
                    for (var c = 0; c < 3; c++)
                    {
                        int cur = copy[idx + c];
                        int left = copy[idx - 4 + c];
                        int right = copy[idx + 4 + c];
                        var minNeighbor = Math.Min(left, right);
                        bytes[idx + c] = (byte)((cur * (bridgeWeight - 1) + Math.Min(cur, minNeighbor)) / bridgeWeight);
                    }
                }
            }
        }

        return (bytes, outW, outH, (double)outW / origWidth, (double)outH / origHeight, 0);
    }

    private static IReadOnlyList<CaptureOcrWord> RecognizeWordsCore(
        byte[] bgraPixels,
        int width,
        int height,
        int origWidth,
        int origHeight,
        double scaleX,
        double scaleY,
        int pad)
    {
        _ = RoInitialize(1);

        nint bufferFactory = 0, buffer = 0, bufferIface = 0, byteAccess = 0;
        nint sbStatics = 0, softwareBitmap = 0;
        nint ocrStatics = 0, ocrEngine = 0, asyncOp = 0, asyncInfo = 0, ocrResultObj = 0, ocrResult = 0;
        try
        {
            bufferFactory = GetActivationFactory("Windows.Storage.Streams.Buffer", ref IidIBufferFactory);
            if (bufferFactory == 0) return [];

            var createBuffer = GetMethod<CreateBufferDelegate>(bufferFactory, 6);
            if (createBuffer(bufferFactory, (uint)bgraPixels.Length, out buffer) < 0 || buffer == 0)
                return [];

            if (Marshal.QueryInterface(buffer, in IidIBufferByteAccess, out byteAccess) < 0 || byteAccess == 0)
                return [];

            var getBufferPtr = GetMethod<GetBufferPtrDelegate>(byteAccess, 3);
            if (getBufferPtr(byteAccess, out var dataPtr) < 0 || dataPtr == 0)
                return [];

            Marshal.Copy(bgraPixels, 0, dataPtr, bgraPixels.Length);

            if (Marshal.QueryInterface(buffer, in IidIBuffer, out bufferIface) < 0 || bufferIface == 0)
                return [];
            var putLength = GetMethod<PutBufferLengthDelegate>(bufferIface, 8);
            if (putLength(bufferIface, (uint)bgraPixels.Length) < 0)
                return [];

            sbStatics = GetActivationFactory("Windows.Graphics.Imaging.SoftwareBitmap", ref IidISoftwareBitmapStatics);
            if (sbStatics == 0) return [];

            var createSb = GetMethod<CreateCopyFromBufferDelegate>(sbStatics, 9);
            if (createSb(sbStatics, bufferIface, BitmapPixelFormatBgra8, width, height, out softwareBitmap) < 0 || softwareBitmap == 0)
                return [];

            ocrStatics = GetActivationFactory("Windows.Media.Ocr.OcrEngine", ref IidIOcrEngineStatics);
            if (ocrStatics == 0) return [];

            var tryCreateDefault = GetMethod<GetPtrOutDelegate>(ocrStatics, 10);
            _ = tryCreateDefault(ocrStatics, out ocrEngine);
            if (ocrEngine == 0)
            {
                var getAvailLangs = GetMethod<GetPtrOutDelegate>(ocrStatics, 7);
                if (getAvailLangs(ocrStatics, out var langsVec) >= 0 && langsVec != 0)
                {
                    try
                    {
                        if (GetVectorSize(langsVec) > 0 && TryGetVectorAt(langsVec, 0, out var firstLang))
                        {
                            try
                            {
                                var tryCreateLang = GetMethod<TryCreateFromLanguageDelegate>(ocrStatics, 9);
                                _ = tryCreateLang(ocrStatics, firstLang, out ocrEngine);
                            }
                            finally { Release(ref firstLang); }
                        }
                    }
                    finally { Release(ref langsVec); }
                }
            }
            if (ocrEngine == 0) return [];

            if (Marshal.QueryInterface(ocrEngine, in IidIOcrEngine, out var engineIface) >= 0 && engineIface != 0)
            {
                Release(ref ocrEngine);
                ocrEngine = engineIface;
            }

            var recognizeAsync = GetMethod<RecognizeAsyncDelegate>(ocrEngine, 6);
            if (recognizeAsync(ocrEngine, softwareBitmap, out asyncOp) < 0 || asyncOp == 0)
                return [];

            if (Marshal.QueryInterface(asyncOp, in IidIAsyncInfo, out asyncInfo) < 0 || asyncInfo == 0)
                return [];

            var getStatus = GetMethod<GetInt32OutDelegate>(asyncInfo, 7);
            var deadline = Environment.TickCount64 + 5000;
            var status = 0;
            while (Environment.TickCount64 < deadline)
            {
                if (getStatus(asyncInfo, out status) < 0 || status != 0) break;
                Thread.Sleep(4);
            }
            if (status != 1) return [];

            var getResults = GetMethod<GetPtrOutDelegate>(asyncOp, 8);
            if (getResults(asyncOp, out ocrResultObj) < 0 || ocrResultObj == 0)
                return [];

            if (Marshal.QueryInterface(ocrResultObj, in IidIOcrResult, out ocrResult) < 0 || ocrResult == 0)
                return [];

            var getLines = GetMethod<GetPtrOutDelegate>(ocrResult, 6);
            if (getLines(ocrResult, out var linesVec) < 0 || linesVec == 0)
                return [];

            var allWords = new List<CaptureOcrWord>();
            try
            {
                var lineCount = GetVectorSize(linesVec);
                for (uint i = 0; i < lineCount; i++)
                {
                    if (!TryGetVectorAt(linesVec, i, out var lineObj)) continue;
                    nint lineIface = 0, wordsVec = 0;
                    try
                    {
                        if (Marshal.QueryInterface(lineObj, in IidIOcrLine, out lineIface) < 0 || lineIface == 0)
                            continue;

                        var getWords = GetMethod<GetPtrOutDelegate>(lineIface, 6);
                        if (getWords(lineIface, out wordsVec) < 0 || wordsVec == 0)
                            continue;

                        var wordCount = GetVectorSize(wordsVec);
                        for (uint j = 0; j < wordCount; j++)
                        {
                            if (!TryGetVectorAt(wordsVec, j, out var wordObj)) continue;
                            nint wordIface = 0;
                            try
                            {
                                if (Marshal.QueryInterface(wordObj, in IidIOcrWord, out wordIface) < 0 || wordIface == 0)
                                    continue;

                                var getRect = GetMethod<GetBoundingRectDelegate>(wordIface, 6);
                                var getWordText = GetMethod<GetPtrOutDelegate>(wordIface, 7);
                                if (getRect(wordIface, out var wr) < 0) continue;
                                if (getWordText(wordIface, out var wordHStr) < 0) continue;
                                var wordText = ReadAndDeleteHString(wordHStr);
                                if (string.IsNullOrWhiteSpace(wordText)) continue;

                                var mapped = MapRectToOriginal(wr, origWidth, origHeight, scaleX, scaleY, pad);
                                allWords.Add(new CaptureOcrWord(wordText, mapped));
                            }
                            finally
                            {
                                Release(ref wordIface);
                                Release(ref wordObj);
                            }
                        }
                    }
                    finally
                    {
                        Release(ref wordsVec);
                        Release(ref lineIface);
                        Release(ref lineObj);
                    }
                }
            }
            finally
            {
                Release(ref linesVec);
            }

            return allWords;
        }
        catch
        {
            return [];
        }
        finally
        {
            Release(ref ocrResult);
            Release(ref ocrResultObj);
            Release(ref asyncInfo);
            Release(ref asyncOp);
            Release(ref ocrEngine);
            Release(ref ocrStatics);
            Release(ref softwareBitmap);
            Release(ref sbStatics);
            Release(ref byteAccess);
            Release(ref bufferIface);
            Release(ref buffer);
            Release(ref bufferFactory);
        }
    }

    private static CaptureRect MapRectToOriginal(WinRtRect r, int origWidth, int origHeight, double scaleX, double scaleY, int pad)
    {
        var x = Math.Clamp((int)Math.Round((r.X - pad) / scaleX), 0, Math.Max(0, origWidth - 1));
        var y = Math.Clamp((int)Math.Round((r.Y - pad) / scaleY), 0, Math.Max(0, origHeight - 1));
        var w = Math.Clamp((int)Math.Round(r.Width / scaleX), 1, Math.Max(1, origWidth - x));
        var h = Math.Clamp((int)Math.Round(r.Height / scaleY), 1, Math.Max(1, origHeight - y));
        return new CaptureRect(x, y, w, h);
    }

    private static uint GetVectorSize(nint vectorView)
    {
        var getSize = GetMethod<GetUInt32OutDelegate>(vectorView, 7);
        return getSize(vectorView, out var count) >= 0 ? count : 0;
    }

    private static bool TryGetVectorAt(nint vectorView, uint index, out nint item)
    {
        var getAt = GetMethod<VectorGetAtDelegate>(vectorView, 6);
        return getAt(vectorView, index, out item) >= 0 && item != 0;
    }

    private static T GetMethod<T>(nint comPtr, int slot) where T : Delegate
    {
        var vtable = Marshal.ReadIntPtr(comPtr);
        var fnPtr = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    private static nint GetActivationFactory(string className, ref Guid iid)
    {
        if (WindowsCreateString(className, (uint)className.Length, out var hstr) < 0 || hstr == 0)
            return 0;
        try
        {
            return RoGetActivationFactory(hstr, ref iid, out var factory) >= 0 ? factory : 0;
        }
        finally
        {
            _ = WindowsDeleteString(hstr);
        }
    }

    private static string ReadAndDeleteHString(nint hstr)
    {
        if (hstr == 0) return string.Empty;
        try
        {
            var buf = WindowsGetStringRawBuffer(hstr, out var len);
            return buf != 0 && len > 0 ? Marshal.PtrToStringUni(buf, (int)len) : string.Empty;
        }
        finally
        {
            _ = WindowsDeleteString(hstr);
        }
    }

    private static void Release(ref nint ptr)
    {
        if (ptr != 0)
        {
            Marshal.Release(ptr);
            ptr = 0;
        }
    }

    [DllImport("combase.dll")]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(nint activatableClassId, ref Guid iid, out nint factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, uint length, out nint hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(nint hstring);

    [DllImport("combase.dll")]
    private static extern nint WindowsGetStringRawBuffer(nint hstring, out uint length);
}
