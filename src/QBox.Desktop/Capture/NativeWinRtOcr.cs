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
    /// 对给定 WPF 位图执行双通道离线 OCR 识别，返回视觉聚类与智能分段后的高准确度结果。
    /// </summary>
    public static Task<CaptureOcrResult> RecognizeAsync(BitmapSource source, CaptureOcrLayoutOptions? layoutOptions = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var origW = source.PixelWidth;
        var origH = source.PixelHeight;
        if (origW <= 2 || origH <= 2)
            return Task.FromResult(new CaptureOcrResult(string.Empty, []));

        BitmapSource bgraSource = source.Format == MediaPixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, MediaPixelFormats.Bgra32, null, 0);
        var rawBgra = new byte[origW * origH * 4];
        bgraSource.CopyPixels(rawBgra, origW * 4, 0);

        return Task.Run(() => RecognizeHighAccuracy(rawBgra, origW, origH, layoutOptions));
    }

    /// <summary>
    /// 对原始 BGRA32 图像执行双通道各向异性超分（消除中文左右偏旁拆字与内联代码底色错行）并融合结果。
    /// </summary>
    internal static CaptureOcrResult RecognizeHighAccuracy(
        byte[] origBgra,
        int origWidth,
        int origHeight,
        CaptureOcrLayoutOptions? layoutOptions = null)
    {
        if (origWidth <= 2 || origHeight <= 2 || origBgra.Length < origWidth * origHeight * 4)
            return new CaptureOcrResult(string.Empty, []);

        // 极小文字选区额外倍增缩放系数
        var baseBoost = (origWidth < 140 || origHeight < 42) ? 1.35 : 1.0;

        // 通道 A (1.42x / 1.78x, Weight=5)：擅长标题大字、行尾折行与复杂笔画（如「验证」「渲染」）
        var (pixelsA, wA, hA, sxA, syA, padA) = BuildAnisotropicBgraPass(
            origBgra, origWidth, origHeight, 1.42 * baseBoost, 1.78 * baseBoost, bridgeWeight: 5);
        var wordsA = RecognizeWordsCore(pixelsA, wA, hA, origWidth, origHeight, sxA, syA, padA);
        var linesA = CaptureFormatting.ClusterWordsIntoLines(wordsA);

        // 通道 B (1.45x / 1.82x, Weight=4)：擅长等宽代码胶囊、斜杠数字 0 与标点顿号（如「0警告、0错误」「2970/2970」）
        var (pixelsB, wB, hB, sxB, syB, padB) = BuildAnisotropicBgraPass(
            origBgra, origWidth, origHeight, 1.45 * baseBoost, 1.82 * baseBoost, bridgeWeight: 4);
        var wordsB = RecognizeWordsCore(pixelsB, wB, hB, origWidth, origHeight, sxB, syB, padB);
        var linesB = CaptureFormatting.ClusterWordsIntoLines(wordsB);

        var reconciledLines = CaptureFormatting.ReconcileMultiPassLines(linesA, linesB);
        var tempResult = new CaptureOcrResult(string.Join(Environment.NewLine, reconciledLines.Select(l => l.Text)), reconciledLines);
        var formattedText = CaptureFormatting.FormatOcrResult(tempResult, layoutOptions ?? CaptureOcrLayoutOptions.Default);
        return new CaptureOcrResult(formattedText, reconciledLines);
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
