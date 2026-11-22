using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QBox.Core.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 零外部 NuGet 依赖的 Windows 10/11 原生离线 OCR 引擎（直连 WinRT COM Windows.Media.Ocr）。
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
    /// 对给定 WPF 位图执行离线 OCR 识别，返回每行、每词的相对像素坐标及规范化后的中英文文本。
    /// </summary>
    public static Task<CaptureOcrResult> RecognizeAsync(BitmapSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var origW = source.PixelWidth;
        var origH = source.PixelHeight;
        if (origW <= 2 || origH <= 2)
            return Task.FromResult(new CaptureOcrResult(string.Empty, []));

        // 对极小选区自动 2x 放大，并在四周补 12px 延展留白，防止紧贴选区边缘的文字漏识。
        var scale = (origW < 140 || origH < 48) ? 2 : 1;
        const int pad = 12;
        var (paddedBytes, paddedW, paddedH) = ExtractPaddedBgraPixels(source, scale, pad);

        return Task.Run(() => RecognizeBgraCore(paddedBytes, paddedW, paddedH, origW, origH, scale, pad));
    }

    /// <summary>
    /// 直接对 BGRA32 字节数组执行离线 OCR（供检查套件与后台任务直接调用）。
    /// </summary>
    internal static CaptureOcrResult RecognizeBgra(byte[] bgraPixels, int width, int height)
    {
        if (width <= 2 || height <= 2 || bgraPixels.Length < width * height * 4)
            return new CaptureOcrResult(string.Empty, []);
        return RecognizeBgraCore(bgraPixels, width, height, width, height, 1, 0);
    }

    private static (byte[] Pixels, int Width, int Height) ExtractPaddedBgraPixels(BitmapSource source, int scale, int pad)
    {
        BitmapSource working = source;
        if (scale > 1)
        {
            working = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        }
        if (working.Format != PixelFormats.Bgra32)
        {
            working = new FormatConvertedBitmap(working, PixelFormats.Bgra32, null, 0);
        }

        var w = working.PixelWidth;
        var h = working.PixelHeight;
        var raw = new byte[w * h * 4];
        working.CopyPixels(raw, w * 4, 0);

        if (pad <= 0) return (raw, w, h);

        var outW = w + pad * 2;
        var outH = h + pad * 2;
        var padded = new byte[outW * outH * 4];

        // 取首像素底色填充留白边框
        var bgB = raw[0];
        var bgG = raw[1];
        var bgR = raw[2];
        for (var i = 0; i < padded.Length; i += 4)
        {
            padded[i] = bgB;
            padded[i + 1] = bgG;
            padded[i + 2] = bgR;
            padded[i + 3] = 255;
        }

        for (var y = 0; y < h; y++)
        {
            Buffer.BlockCopy(raw, y * w * 4, padded, ((y + pad) * outW + pad) * 4, w * 4);
        }
        return (padded, outW, outH);
    }

    private static CaptureOcrResult RecognizeBgraCore(
        byte[] bgraPixels,
        int width,
        int height,
        int origWidth,
        int origHeight,
        int scale,
        int pad)
    {
        _ = RoInitialize(1); // RO_INIT_MULTITHREADED（若线程已 STA 初始化则安全忽略返回值）

        nint bufferFactory = 0, buffer = 0, bufferIface = 0, byteAccess = 0;
        nint sbStatics = 0, softwareBitmap = 0;
        nint ocrStatics = 0, ocrEngine = 0, asyncOp = 0, asyncInfo = 0, ocrResultObj = 0, ocrResult = 0;
        try
        {
            // 1. 构建 WinRT Windows.Storage.Streams.Buffer 并拷入 BGRA 像素
            bufferFactory = GetActivationFactory("Windows.Storage.Streams.Buffer", ref IidIBufferFactory);
            if (bufferFactory == 0) return new(string.Empty, []);

            var createBuffer = GetMethod<CreateBufferDelegate>(bufferFactory, 6);
            if (createBuffer(bufferFactory, (uint)bgraPixels.Length, out buffer) < 0 || buffer == 0)
                return new(string.Empty, []);

            if (Marshal.QueryInterface(buffer, in IidIBufferByteAccess, out byteAccess) < 0 || byteAccess == 0)
                return new(string.Empty, []);

            // IBufferByteAccess 继承自 IUnknown（非 IInspectable），Buffer 方法位于 VTable[3]
            var getBufferPtr = GetMethod<GetBufferPtrDelegate>(byteAccess, 3);
            if (getBufferPtr(byteAccess, out var dataPtr) < 0 || dataPtr == 0)
                return new(string.Empty, []);

            Marshal.Copy(bgraPixels, 0, dataPtr, bgraPixels.Length);

            if (Marshal.QueryInterface(buffer, in IidIBuffer, out bufferIface) < 0 || bufferIface == 0)
                return new(string.Empty, []);
            var putLength = GetMethod<PutBufferLengthDelegate>(bufferIface, 8);
            if (putLength(bufferIface, (uint)bgraPixels.Length) < 0)
                return new(string.Empty, []);

            // 2. 构建 SoftwareBitmap (Bgra8)
            sbStatics = GetActivationFactory("Windows.Graphics.Imaging.SoftwareBitmap", ref IidISoftwareBitmapStatics);
            if (sbStatics == 0) return new(string.Empty, []);

            var createSb = GetMethod<CreateCopyFromBufferDelegate>(sbStatics, 9);
            if (createSb(sbStatics, bufferIface, BitmapPixelFormatBgra8, width, height, out softwareBitmap) < 0 || softwareBitmap == 0)
                return new(string.Empty, []);

            // 3. 创建系统离线 OcrEngine
            ocrStatics = GetActivationFactory("Windows.Media.Ocr.OcrEngine", ref IidIOcrEngineStatics);
            if (ocrStatics == 0) return new(string.Empty, []);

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
            if (ocrEngine == 0) return new(string.Empty, []);

            if (Marshal.QueryInterface(ocrEngine, in IidIOcrEngine, out var engineIface) >= 0 && engineIface != 0)
            {
                Release(ref ocrEngine);
                ocrEngine = engineIface;
            }

            // 4. 调用 RecognizeAsync 并等待完成
            var recognizeAsync = GetMethod<RecognizeAsyncDelegate>(ocrEngine, 6);
            if (recognizeAsync(ocrEngine, softwareBitmap, out asyncOp) < 0 || asyncOp == 0)
                return new(string.Empty, []);

            if (Marshal.QueryInterface(asyncOp, in IidIAsyncInfo, out asyncInfo) < 0 || asyncInfo == 0)
                return new(string.Empty, []);

            var getStatus = GetMethod<GetInt32OutDelegate>(asyncInfo, 7);
            var deadline = Environment.TickCount64 + 5000;
            var status = 0;
            while (Environment.TickCount64 < deadline)
            {
                if (getStatus(asyncInfo, out status) < 0 || status != 0) break;
                Thread.Sleep(4);
            }
            if (status != 1) return new(string.Empty, []); // 1 == AsyncStatus.Completed

            var getResults = GetMethod<GetPtrOutDelegate>(asyncOp, 8);
            if (getResults(asyncOp, out ocrResultObj) < 0 || ocrResultObj == 0)
                return new(string.Empty, []);

            if (Marshal.QueryInterface(ocrResultObj, in IidIOcrResult, out ocrResult) < 0 || ocrResult == 0)
                return new(string.Empty, []);

            // 5. 解析 IOcrResult 的行与词坐标
            var getLines = GetMethod<GetPtrOutDelegate>(ocrResult, 6);
            if (getLines(ocrResult, out var linesVec) < 0 || linesVec == 0)
                return new(string.Empty, []);

            var lines = new List<CaptureOcrLine>();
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
                        var words = new List<CaptureOcrWord>((int)wordCount);
                        CaptureRect lineBounds = default;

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

                                var mapped = MapRectToOriginal(wr, origWidth, origHeight, scale, pad);
                                words.Add(new CaptureOcrWord(wordText, mapped));
                                lineBounds = CaptureRect.Union(lineBounds, mapped);
                            }
                            finally
                            {
                                Release(ref wordIface);
                                Release(ref wordObj);
                            }
                        }

                        if (words.Count > 0)
                        {
                            var lineText = CaptureFormatting.ComposeOcrLineText(words);
                            lines.Add(new CaptureOcrLine(lineText, lineBounds, words));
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

            var fullText = string.Join(Environment.NewLine, lines.Select(l => l.Text));
            return new CaptureOcrResult(fullText, lines);
        }
        catch
        {
            return new CaptureOcrResult(string.Empty, []);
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

    private static CaptureRect MapRectToOriginal(WinRtRect r, int origWidth, int origHeight, int scale, int pad)
    {
        var x = Math.Clamp((int)Math.Round((r.X - pad) / scale), 0, Math.Max(0, origWidth - 1));
        var y = Math.Clamp((int)Math.Round((r.Y - pad) / scale), 0, Math.Max(0, origHeight - 1));
        var w = Math.Clamp((int)Math.Round(r.Width / scale), 1, Math.Max(1, origWidth - x));
        var h = Math.Clamp((int)Math.Round(r.Height / scale), 1, Math.Max(1, origHeight - y));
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
