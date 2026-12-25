using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using QBox.Core.Clipboard;

namespace QBox.Windows.Clipboard;

/// <summary>
/// 剪贴板受保护写入结果，用于避免 OCR 等异步结果覆盖用户新复制的内容或误报成功。
/// </summary>
public enum ClipboardWriteStatus
{
    Written = 0,
    SkippedConflict = 1,
    Failed = 2
}

/// <summary>
/// 封装 Win32 剪贴板监听、隐私格式过滤、内容采集与回放写入。
/// </summary>
public static class NativeClipboard
{
    public const int WmClipboardUpdate = 0x031D;

    private const uint CfUnicodeText = 13;
    private const uint CfDib = 8;
    private const uint CfHDrop = 15;
    private const uint CfDibV5 = 17;
    private const uint GmemMoveable = 0x0002;

    private static readonly uint CfHtml = RegisterClipboardFormatW("HTML Format");
    private static readonly uint CfPng = RegisterClipboardFormatW("PNG");
    private static readonly uint CfExcludeMonitor = RegisterClipboardFormatW(ClipboardPrivacy.ExcludeFromMonitorFormat);
    private static readonly uint CfViewerIgnore = RegisterClipboardFormatW(ClipboardPrivacy.ViewerIgnoreFormat);
    private static readonly uint CfCanIncludeHistory = RegisterClipboardFormatW(ClipboardPrivacy.CanIncludeInHistoryFormat);

    public static bool AddListener(nint hwnd) => AddClipboardFormatListener(hwnd);

    public static bool RemoveListener(nint hwnd) => RemoveClipboardFormatListener(hwnd);

    public static uint GetSequenceNumber() => GetClipboardSequenceNumber();

    /// <summary>
    /// 锁内快速拷贝的系统剪贴板原始载荷，便于在释放系统剪贴板锁后于后台线程执行图像编码。
    /// </summary>
    public sealed record RawClipboardSnapshot(
        ClipboardEntryKind Kind,
        string? Text = null,
        byte[]? HtmlBytes = null,
        byte[]? PngBytes = null,
        byte[]? DibBytes = null,
        string[]? Files = null,
        string? SourceApp = null)
    {
        public long EstimatedBytes =>
            (HtmlBytes?.LongLength ?? 0) +
            (PngBytes?.LongLength ?? 0) +
            (DibBytes?.LongLength ?? 0) +
            (Text != null ? Text.Length * 2L : 0);
    }

    /// <summary>
    /// 仅在系统剪贴板锁内读取原始字节并立刻释放锁，避免大图编解码阻塞系统剪贴板或其他应用。
    /// </summary>
    public static RawClipboardSnapshot? ReadRawSnapshot()
    {
        if (!TryOpenClipboard()) return null;
        try
        {
            if (IsIgnoredSnapshot()) return null;

            var sourceApp = TryGetSourceAppName();
            if (IsClipboardFormatAvailable(CfHDrop))
            {
                var files = ReadDropFiles();
                if (files is { Length: > 0 })
                    return new(ClipboardEntryKind.Files, Files: files, SourceApp: sourceApp);
            }

            if (CfPng != 0 && IsClipboardFormatAvailable(CfPng))
            {
                var pngBytes = ReadGlobalBytes(CfPng);
                if (pngBytes is { Length: > 24 })
                    return new(ClipboardEntryKind.Image, PngBytes: pngBytes, SourceApp: sourceApp);
            }

            if (IsClipboardFormatAvailable(CfDib) || IsClipboardFormatAvailable(CfDibV5))
            {
                var dibBytes = ReadGlobalBytes(IsClipboardFormatAvailable(CfDib) ? CfDib : CfDibV5);
                if (dibBytes is { Length: > 0 })
                    return new(ClipboardEntryKind.Image, DibBytes: dibBytes, SourceApp: sourceApp);
            }

            var plainText = IsClipboardFormatAvailable(CfUnicodeText) ? ReadUnicodeText() : null;
            if (CfHtml != 0 && IsClipboardFormatAvailable(CfHtml))
            {
                var htmlBytes = ReadGlobalBytes(CfHtml, trimNullTerminator: true);
                if (htmlBytes is { Length: > 0 })
                    return new(ClipboardEntryKind.Html, Text: plainText, HtmlBytes: htmlBytes, SourceApp: sourceApp);
            }

            if (!string.IsNullOrWhiteSpace(plainText))
                return new(ClipboardEntryKind.Text, Text: plainText, SourceApp: sourceApp);

            return null;
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static ClipboardCapture? ReadCapture(Func<byte[], (byte[] Png, int Width, int Height)?>? dibToPng = null)
    {
        if (!TryOpenClipboard()) return null;
        try
        {
            if (IsIgnoredSnapshot()) return null;

            var sourceApp = TryGetSourceAppName();
            if (IsClipboardFormatAvailable(CfHDrop))
            {
                var files = ReadDropFiles();
                if (files is { Length: > 0 })
                    return new(ClipboardEntryKind.Files, Files: files, SourceApp: sourceApp);
            }

            if (CfPng != 0 && IsClipboardFormatAvailable(CfPng))
            {
                var pngBytes = ReadGlobalBytes(CfPng);
                if (pngBytes is { Length: > 24 } && TryReadPngDimensions(pngBytes, out var w, out var h))
                    return new(ClipboardEntryKind.Image, ImageBytes: pngBytes, ImageWidth: w, ImageHeight: h, SourceApp: sourceApp);
            }

            if ((IsClipboardFormatAvailable(CfDib) || IsClipboardFormatAvailable(CfDibV5)) && dibToPng != null)
            {
                var dibBytes = ReadGlobalBytes(IsClipboardFormatAvailable(CfDib) ? CfDib : CfDibV5);
                if (dibBytes != null && dibToPng(dibBytes) is { Png.Length: > 0 } converted)
                    return new(ClipboardEntryKind.Image, ImageBytes: converted.Png, ImageWidth: converted.Width, ImageHeight: converted.Height, SourceApp: sourceApp);
            }

            var plainText = IsClipboardFormatAvailable(CfUnicodeText) ? ReadUnicodeText() : null;
            if (CfHtml != 0 && IsClipboardFormatAvailable(CfHtml))
            {
                var htmlBytes = ReadGlobalBytes(CfHtml, trimNullTerminator: true);
                if (htmlBytes is { Length: > 0 })
                    return new(ClipboardEntryKind.Html, Text: plainText, HtmlBytes: htmlBytes, SourceApp: sourceApp);
            }

            if (!string.IsNullOrWhiteSpace(plainText))
                return new(ClipboardEntryKind.Text, Text: plainText, SourceApp: sourceApp);

            return null;
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>
    /// 在同一次剪贴板锁内核对序列号并写入纯文本；若序列号已变化则不清空原内容并返回 SkippedConflict。
    /// </summary>
    public static ClipboardWriteStatus TryWriteText(
        string text,
        nint ownerHwnd,
        out uint sequenceAfterWrite,
        uint? expectedSequence = null)
    {
        sequenceAfterWrite = 0;
        if (string.IsNullOrEmpty(text) || ownerHwnd == 0 || !TryOpenClipboard(ownerHwnd))
            return ClipboardWriteStatus.Failed;
        var written = false;
        try
        {
            if (expectedSequence.HasValue && GetClipboardSequenceNumber() != expectedSequence.Value)
                return ClipboardWriteStatus.SkippedConflict;
            if (!EmptyClipboard() || !SetUnicodeText(text))
                return ClipboardWriteStatus.Failed;
            written = true;
        }
        finally
        {
            CloseClipboard();
        }
        // CloseClipboard 会触发系统合成 CF_TEXT/CF_OEMTEXT 并递增序列号，必须在释放锁后再读取最终序列号。
        sequenceAfterWrite = written ? GetClipboardSequenceNumber() : 0;
        return written && sequenceAfterWrite != 0 ? ClipboardWriteStatus.Written : ClipboardWriteStatus.Failed;
    }

    /// <summary>
    /// 统一判断条目是否支持纯文本粘贴：文本、HTML 与文件（转为路径）允许，图片不允许发送摘要文字。
    /// </summary>
    public static bool CanWriteAsPlainText(ClipboardEntry entry) =>
        entry.Kind is ClipboardEntryKind.Text or ClipboardEntryKind.Html or ClipboardEntryKind.Files;

    public static bool WriteEntry(
        ClipboardEntry entry,
        ClipboardStore store,
        bool plainTextOnly,
        out uint sequenceAfterWrite,
        Func<byte[], byte[]?>? pngToDib = null,
        nint ownerHwnd = 0,
        byte[]? preparedPng = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(store);
        sequenceAfterWrite = 0;

        if (plainTextOnly && !CanWriteAsPlainText(entry)) return false;

        // 锁定与清空系统剪贴板之前完成所有磁盘读取和编码，避免缺图/缺正文时误清空现有剪贴板。
        var text = plainTextOnly || entry.Kind is ClipboardEntryKind.Text or ClipboardEntryKind.Html
            ? store.ReadText(entry) : null;
        if (text is { Length: 0 }) return false;

        byte[]? htmlBytes = null;
        if (!plainTextOnly && entry.Kind == ClipboardEntryKind.Html)
            htmlBytes = store.ReadHtmlBytes(entry);

        byte[]? pngBytes = null;
        byte[]? dibBytes = null;
        if (!plainTextOnly && entry.Kind == ClipboardEntryKind.Image)
        {
            pngBytes = preparedPng;
            if (pngBytes == null)
            {
                var path = store.GetImageBlobPath(entry);
                if (path == null) return false;
                pngBytes = File.ReadAllBytes(path);
            }
            if (pngBytes.Length == 0) return false;
            dibBytes = pngToDib?.Invoke(pngBytes);
        }

        // 写入时必须指定所有者窗口，否则清空后无法登记剪贴板数据。
        if (ownerHwnd == 0 || !TryOpenClipboard(ownerHwnd)) return false;
        try
        {
            if (!EmptyClipboard()) return false;

            var written = false;
            if (plainTextOnly || entry.Kind == ClipboardEntryKind.Text)
            {
                written = SetUnicodeText(text!);
            }
            else if (entry.Kind == ClipboardEntryKind.Html)
            {
                written = SetUnicodeText(text!);
                if (CfHtml != 0 && htmlBytes is { Length: > 0 })
                    written |= SetBytes(CfHtml, htmlBytes, appendNullByte: true);
            }
            else if (entry.Kind == ClipboardEntryKind.Files && entry.Files is { Length: > 0 })
            {
                written = SetDropFiles(entry.Files);
            }
            else if (entry.Kind == ClipboardEntryKind.Image)
            {
                if (CfPng != 0 && pngBytes is { Length: > 0 })
                    written = SetBytes(CfPng, pngBytes, appendNullByte: false);
                if (dibBytes is { Length: > 0 })
                    written |= SetBytes(CfDib, dibBytes, appendNullByte: false);
            }

            if (!written) return false;
        }
        finally
        {
            CloseClipboard();
        }
        // 必须在 CloseClipboard 之后读取最终序列号，避免因系统合成兼容格式导致粘贴校验误报 ClipboardChanged。
        sequenceAfterWrite = GetClipboardSequenceNumber();
        return sequenceAfterWrite != 0;
    }

    internal enum ClipboardBackupFailureReason
    {
        None = 0,
        Busy = 1,
        UnrestorableFormat = 2,
        ReadFailed = 3,
        TooLarge = 4
    }

    internal enum ClipboardReadCopyStatus
    {
        Success = 0,
        Busy = 1,
        SequenceChanged = 2,
        ThirdPartyOwner = 3,
        NoUnicodeText = 4
    }

    internal readonly record struct RestorableClipboardSnapshot(
        uint Sequence,
        string? Text,
        byte[]? HtmlBytes,
        byte[]? PngBytes,
        byte[]? DibBytes,
        byte[]? DibV5Bytes,
        string[]? Files,
        bool HasExcludeMonitor,
        bool HasViewerIgnore,
        byte[]? CanIncludeHistoryBytes,
        bool IsEmpty,
        KeyValuePair<uint, byte[]>[]? ExtraFormats = null);

    private const long MaxExtraBackupBytes = 16L * 1024 * 1024;

    private static bool IsKnownHandledFormat(uint format)
    {
        if (format is 1 /* CF_TEXT */ or 7 /* CF_OEMTEXT */ or CfUnicodeText or 16 /* CF_LOCALE */
            or 2 /* CF_BITMAP */ or CfDib or CfDibV5 or CfHDrop)
            return true;
        if (CfHtml != 0 && format == CfHtml) return true;
        if (CfPng != 0 && format == CfPng) return true;
        if (CfExcludeMonitor != 0 && format == CfExcludeMonitor) return true;
        if (CfViewerIgnore != 0 && format == CfViewerIgnore) return true;
        if (CfCanIncludeHistory != 0 && format == CfCanIncludeHistory) return true;
        return false;
    }

    /// <summary>
    /// 识别真正不可通过 HGLOBAL 字节无损还原的 GDI/OLE/Excel 专用格式。
    /// "DataObject" 与 "Ole Private Data" 由 OleSetClipboard 自动生成，在普通复制中普遍存在，单独作为可忽略包装标记处理。
    /// </summary>
    public static bool IsStrictlyUnrestorableFormat(uint format, string? formatName)
    {
        if (format is 3 /* CF_METAFILEPICT */ or 4 /* CF_SYLK */ or 5 /* CF_DIF */
            or 6 /* CF_TIFF */ or 9 /* CF_PALETTE */ or 14 /* CF_ENHMETAFILE */)
            return true;
        if (string.IsNullOrWhiteSpace(formatName)) return false;
        return formatName.Equals("Embed Source", StringComparison.OrdinalIgnoreCase)
               || formatName.Equals("Embedded Object", StringComparison.OrdinalIgnoreCase)
               || formatName.Equals("Object Descriptor", StringComparison.OrdinalIgnoreCase)
               || formatName.Equals("Link Source", StringComparison.OrdinalIgnoreCase)
               || formatName.Equals("Link Source Descriptor", StringComparison.OrdinalIgnoreCase)
               || formatName.Equals("XML Spreadsheet", StringComparison.OrdinalIgnoreCase)
               || formatName.StartsWith("Biff", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIgnorableOleWrapperFormat(string? formatName) =>
        !string.IsNullOrWhiteSpace(formatName) &&
        (formatName.Equals("DataObject", StringComparison.OrdinalIgnoreCase)
         || formatName.Equals("Ole Private Data", StringComparison.OrdinalIgnoreCase));

    private static string? GetFormatName(uint format)
    {
        if (format < 0xC000) return null;
        var buf = new char[256];
        var len = GetClipboardFormatName(format, buf, buf.Length);
        return len > 0 ? new string(buf, 0, len) : null;
    }

    internal static bool TryBackupClipboard(out RestorableClipboardSnapshot snapshot) =>
        TryBackupClipboard(out snapshot, out _);

    internal static bool TryBackupClipboard(out RestorableClipboardSnapshot snapshot, out ClipboardBackupFailureReason failure)
    {
        snapshot = default;
        failure = ClipboardBackupFailureReason.None;
        if (!TryOpenClipboard()) { failure = ClipboardBackupFailureReason.Busy; return false; }
        try
        {
            var seq = GetClipboardSequenceNumber();
            var hasBitmap = false;
            var hasAnyFormat = false;
            var extraFormats = new List<uint>();
            uint format = 0;
            while ((format = EnumClipboardFormats(format)) != 0)
            {
                hasAnyFormat = true;
                if (format == 2 /* CF_BITMAP */) hasBitmap = true;
                if (IsKnownHandledFormat(format)) continue;
                var name = GetFormatName(format);
                if (IsStrictlyUnrestorableFormat(format, name))
                {
                    failure = ClipboardBackupFailureReason.UnrestorableFormat;
                    return false;
                }
                if (IsIgnorableOleWrapperFormat(name)) continue;
                if (format >= 0xC000) extraFormats.Add(format);
                else
                {
                    // 未显式处理的标准/私有格式（<0xC000）拒绝临时覆盖，避免静默丢失。
                    failure = ClipboardBackupFailureReason.UnrestorableFormat;
                    return false;
                }
            }
            if (!hasAnyFormat)
            {
                snapshot = new(seq, null, null, null, null, null, null, false, false, null, IsEmpty: true);
                return true;
            }

            string[]? files = null;
            if (IsClipboardFormatAvailable(CfHDrop))
            {
                files = ReadDropFiles();
                if (files is not { Length: > 0 }) { failure = ClipboardBackupFailureReason.ReadFailed; return false; }
            }
            byte[]? png = null;
            if (CfPng != 0 && IsClipboardFormatAvailable(CfPng))
            {
                png = ReadGlobalBytes(CfPng);
                if (png is not { Length: > 0 }) { failure = ClipboardBackupFailureReason.ReadFailed; return false; }
            }
            byte[]? dib = null;
            if (IsClipboardFormatAvailable(CfDib))
            {
                dib = ReadGlobalBytes(CfDib);
                if (dib is not { Length: > 0 }) { failure = ClipboardBackupFailureReason.ReadFailed; return false; }
            }
            byte[]? dibV5 = null;
            if (IsClipboardFormatAvailable(CfDibV5))
            {
                dibV5 = ReadGlobalBytes(CfDibV5);
                if (dibV5 is not { Length: > 0 }) { failure = ClipboardBackupFailureReason.ReadFailed; return false; }
            }
            // 若仅有 CF_BITMAP 而没有可保真还原的 PNG/DIB/DIBV5，则拒绝临时覆盖。
            if (hasBitmap && png == null && dib == null && dibV5 == null) { failure = ClipboardBackupFailureReason.UnrestorableFormat; return false; }

            byte[]? html = null;
            if (CfHtml != 0 && IsClipboardFormatAvailable(CfHtml))
            {
                html = ReadGlobalBytes(CfHtml, trimNullTerminator: true);
                if (html is not { Length: > 0 }) { failure = ClipboardBackupFailureReason.ReadFailed; return false; }
            }
            string? text = null;
            if (IsClipboardFormatAvailable(CfUnicodeText))
            {
                text = ReadUnicodeText();
                if (text == null) { failure = ClipboardBackupFailureReason.ReadFailed; return false; }
            }

            var hasExclude = CfExcludeMonitor != 0 && IsClipboardFormatAvailable(CfExcludeMonitor);
            var hasIgnore = CfViewerIgnore != 0 && IsClipboardFormatAvailable(CfViewerIgnore);
            byte[]? canInclude = null;
            if (CfCanIncludeHistory != 0 && IsClipboardFormatAvailable(CfCanIncludeHistory))
            {
                canInclude = ReadGlobalBytes(CfCanIncludeHistory);
                if (canInclude is not { Length: >= 4 }) { failure = ClipboardBackupFailureReason.ReadFailed; return false; }
            }

            KeyValuePair<uint, byte[]>[]? extraBytes = null;
            if (extraFormats.Count > 0)
            {
                long totalExtra = 0;
                var savedExtras = new List<KeyValuePair<uint, byte[]>>(extraFormats.Count);
                foreach (var ef in extraFormats)
                {
                    var raw = ReadGlobalBytes(ef);
                    if (raw == null)
                    {
                        failure = ClipboardBackupFailureReason.UnrestorableFormat;
                        return false;
                    }
                    totalExtra += raw.LongLength;
                    if (totalExtra > MaxExtraBackupBytes)
                    {
                        failure = ClipboardBackupFailureReason.TooLarge;
                        return false;
                    }
                    savedExtras.Add(new KeyValuePair<uint, byte[]>(ef, raw));
                }
                if (savedExtras.Count > 0) extraBytes = savedExtras.ToArray();
            }

            snapshot = new(seq, text, html, png, dib, dibV5, files, hasExclude, hasIgnore, canInclude, IsEmpty: false, extraBytes);
            return true;
        }
        finally { CloseClipboard(); }
    }

    internal static bool TryReadCopiedText(uint expectedSequence, out string? text, out uint copiedSequence,
        nint expectedOwnerWindow = 0) =>
        TryReadCopiedTextWithStatus(expectedSequence, out text, out copiedSequence, expectedOwnerWindow) == ClipboardReadCopyStatus.Success;

    internal static ClipboardReadCopyStatus TryReadCopiedTextWithStatus(uint expectedSequence, out string? text,
        out uint copiedSequence, nint expectedOwnerWindow = 0)
    {
        text = null;
        copiedSequence = 0;
        if (expectedSequence == 0) return ClipboardReadCopyStatus.SequenceChanged;
        if (!TryOpenClipboard()) return ClipboardReadCopyStatus.Busy;
        try
        {
            if (GetClipboardSequenceNumber() != expectedSequence) return ClipboardReadCopyStatus.SequenceChanged;
            // 若能取得剪贴板所有者窗口且其进程与划词目标进程不一致，视作中途第三方复制，不自动恢复与翻译。
            if (expectedOwnerWindow != 0)
            {
                var owner = GetClipboardOwner();
                if (owner != 0)
                {
                    _ = GetWindowThreadProcessId(expectedOwnerWindow, out var targetPid);
                    _ = GetWindowThreadProcessId(owner, out var ownerPid);
                    if (targetPid != 0 && ownerPid != 0 && targetPid != ownerPid && !IsUwpHostProcess(targetPid))
                        return ClipboardReadCopyStatus.ThirdPartyOwner;
                }
            }
            if (!IsIgnoredSnapshot() && IsClipboardFormatAvailable(CfUnicodeText))
                text = ReadUnicodeText();
            copiedSequence = GetClipboardSequenceNumber();
            if (copiedSequence == 0) return ClipboardReadCopyStatus.Busy;
            return text == null ? ClipboardReadCopyStatus.NoUnicodeText : ClipboardReadCopyStatus.Success;
        }
        finally { CloseClipboard(); }
    }

    internal static bool TryRestoreClipboard(RestorableClipboardSnapshot original, uint expected, nint owner, out uint sequence)
    {
        sequence = 0;
        if (!TryOpenClipboard(owner)) return false;
        var ok = true;
        try
        {
            // 在同一次锁定内校验序列号并写回，避免覆盖抓取后到达的用户新内容。
            if (GetClipboardSequenceNumber() != expected || !EmptyClipboard()) return false;
            if (!original.IsEmpty)
            {
                if (original.Files is { Length: > 0 }) ok &= SetDropFiles(original.Files);
                if (original.PngBytes is { Length: > 0 } && CfPng != 0) ok &= SetBytes(CfPng, original.PngBytes, appendNullByte: false);
                if (original.DibBytes is { Length: > 0 }) ok &= SetBytes(CfDib, original.DibBytes, appendNullByte: false);
                if (original.DibV5Bytes is { Length: > 0 }) ok &= SetBytes(CfDibV5, original.DibV5Bytes, appendNullByte: false);
                if (original.HtmlBytes is { Length: > 0 } && CfHtml != 0) ok &= SetBytes(CfHtml, original.HtmlBytes, appendNullByte: true);
                if (original.Text != null) ok &= SetUnicodeText(original.Text);
                // 写回隐私标记，避免临时取词恢复后使敏感内容暴露给历史采集器。
                if (original.HasExcludeMonitor && CfExcludeMonitor != 0)
                    ok &= SetBytes(CfExcludeMonitor, new byte[4], appendNullByte: false);
                if (original.HasViewerIgnore && CfViewerIgnore != 0)
                    ok &= SetBytes(CfViewerIgnore, new byte[4], appendNullByte: false);
                if (original.CanIncludeHistoryBytes is { Length: >= 4 } && CfCanIncludeHistory != 0)
                    ok &= SetBytes(CfCanIncludeHistory, original.CanIncludeHistoryBytes, appendNullByte: false);
                if (original.ExtraFormats is { Length: > 0 })
                {
                    foreach (var extra in original.ExtraFormats)
                        ok &= SetBytes(extra.Key, extra.Value, appendNullByte: false);
                }
            }
        }
        finally { CloseClipboard(); }
        sequence = GetClipboardSequenceNumber();
        return ok && sequence != 0;
    }

    private static bool IsUwpHostProcess(uint pid)
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById((int)pid);
            return string.Equals(proc.ProcessName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClipboardFormatName(uint format, [Out] char[] lpszFormatName, int cchMaxCount);

    private static bool TryOpenClipboard(nint hwnd = 0)
    {
        // 其他软件刚完成复制时可能短暂占用剪贴板锁，进行短重试避免漏采。
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (OpenClipboard(hwnd)) return true;
            Thread.Sleep(10);
        }
        return false;
    }

    private static bool IsIgnoredSnapshot()
    {
        var names = new List<string>(2);
        if (CfExcludeMonitor != 0 && IsClipboardFormatAvailable(CfExcludeMonitor))
            names.Add(ClipboardPrivacy.ExcludeFromMonitorFormat);
        if (CfViewerIgnore != 0 && IsClipboardFormatAvailable(CfViewerIgnore))
            names.Add(ClipboardPrivacy.ViewerIgnoreFormat);

        var canIncludeInHistory = true;
        if (CfCanIncludeHistory != 0 && IsClipboardFormatAvailable(CfCanIncludeHistory))
        {
            var data = ReadGlobalBytes(CfCanIncludeHistory);
            if (data is { Length: >= 4 } && BinaryPrimitives.ReadInt32LittleEndian(data) == 0)
                canIncludeInHistory = false;
        }

        return ClipboardPrivacy.ShouldIgnore(names, canIncludeInHistory);
    }

    private static string? TryGetSourceAppName()
    {
        try
        {
            var owner = GetClipboardOwner();
            if (owner == 0) owner = GetForegroundWindow();
            if (owner == 0) return null;
            _ = GetWindowThreadProcessId(owner, out var pid);
            if (pid == 0) return null;
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadUnicodeText()
    {
        var handle = GetClipboardData(CfUnicodeText);
        if (handle == 0) return null;
        var ptr = GlobalLock(handle);
        if (ptr == 0) return null;
        try { return Marshal.PtrToStringUni(ptr); }
        finally { GlobalUnlock(handle); }
    }

    private static byte[]? ReadGlobalBytes(uint format, bool trimNullTerminator = false)
    {
        var handle = GetClipboardData(format);
        if (handle == 0) return null;
        var size = GlobalSize(handle);
        if (size == 0 || size > ClipboardLimits.MaxImageBytes) return null;
        var ptr = GlobalLock(handle);
        if (ptr == 0) return null;
        try
        {
            var buffer = new byte[(int)size];
            Marshal.Copy(ptr, buffer, 0, buffer.Length);
            if (trimNullTerminator)
            {
                // GlobalSize 返回内存块对齐大小，CF_HTML 末尾 \0 之后可能残留随机字节，需截断以保证稳定。
                var nullAt = Array.IndexOf(buffer, (byte)0);
                if (nullAt >= 0) return buffer[..nullAt];
            }
            return buffer;
        }
        finally { GlobalUnlock(handle); }
    }

    private static string[]? ReadDropFiles()
    {
        var handle = GetClipboardData(CfHDrop);
        if (handle == 0) return null;
        var count = DragQueryFileW(handle, uint.MaxValue, null, 0);
        if (count == 0 || count > ClipboardLimits.MaxFilesCount) return null;
        var files = new List<string>((int)count);
        for (uint i = 0; i < count; i++)
        {
            var len = DragQueryFileW(handle, i, null, 0);
            if (len == 0) continue;
            var buffer = new char[len + 1];
            if (DragQueryFileW(handle, i, buffer, (uint)buffer.Length) > 0)
                files.Add(new string(buffer, 0, (int)len));
        }
        return files.ToArray();
    }

    private static bool SetUnicodeText(string text)
    {
        var bytes = Encoding.Unicode.GetBytes(text + "\0");
        return SetBytes(CfUnicodeText, bytes, appendNullByte: false);
    }

    private static bool SetDropFiles(string[] files)
    {
        // DROPFILES 头 20 字节 + UTF-16LE 双空结尾文件列表。
        var joined = string.Join('\0', files) + "\0\0";
        var pathBytes = Encoding.Unicode.GetBytes(joined);
        var buffer = new byte[20 + pathBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), 20); // pFiles offset
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(16, 4), 1); // fWide = TRUE
        Buffer.BlockCopy(pathBytes, 0, buffer, 20, pathBytes.Length);
        return SetBytes(CfHDrop, buffer, appendNullByte: false);
    }

    private static bool SetBytes(uint format, byte[] data, bool appendNullByte)
    {
        var total = data.Length + (appendNullByte ? 1 : 0);
        var hGlobal = GlobalAlloc(GmemMoveable, (nuint)total);
        if (hGlobal == 0) return false;
        var ptr = GlobalLock(hGlobal);
        if (ptr == 0)
        {
            GlobalFree(hGlobal);
            return false;
        }
        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
            if (appendNullByte) Marshal.WriteByte(ptr, data.Length, 0);
        }
        finally { GlobalUnlock(hGlobal); }

        if (SetClipboardData(format, hGlobal) != 0) return true;
        GlobalFree(hGlobal);
        return false;
    }

    private static bool TryReadPngDimensions(byte[] png, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (png.Length < 24) return false;
        // PNG 魔数 + IHDR 宽高位于偏移 16..24（大端序）。
        if (png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47) return false;
        width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
        return width > 0 && height > 0;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")]
    private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")]
    private static extern nint SetClipboardData(uint format, nint hMem);
    [DllImport("user32.dll")]
    private static extern nint GetClipboardOwner();
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(nint hDrop, uint iFile, [Out] char[]? file, uint cch);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint hMem);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint hMem);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint hMem);
    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(nint hMem);
}
