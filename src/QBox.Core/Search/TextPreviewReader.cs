using System.Text;

namespace QBox.Core.Search;

/// <summary>
/// 有界文本预览读取器：优先识别 BOM 与严格 UTF-8，回退 GB18030，并保护二进制内容不被误渲染为乱码。
/// </summary>
public static class TextPreviewReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly object EncodingGate = new();
    private static Encoding? _gb18030;

    public static (string Text, bool Truncated, string EncodingName) ReadBoundedTextPreview(
        Stream stream,
        int maxBytes = 16384,
        int maxChars = 2048)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (maxBytes <= 0 || maxChars <= 0) return ("", false, "empty");

        var buffer = new byte[maxBytes + 1];
        var readTotal = 0;
        while (readTotal < buffer.Length)
        {
            var n = stream.Read(buffer, readTotal, buffer.Length - readTotal);
            if (n <= 0) break;
            readTotal += n;
        }
        if (readTotal == 0) return ("", false, "empty");

        var byteTruncated = readTotal > maxBytes;
        var length = byteTruncated ? maxBytes : readTotal;
        var span = buffer.AsSpan(0, length);

        string encodingName;
        string decoded;

        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            encodingName = "UTF-8 BOM";
            decoded = DecodeUtf8Prefix(span[3..], byteTruncated, strict: false);
        }
        else if (span.Length >= 4 && span[0] == 0xFF && span[1] == 0xFE && span[2] == 0x00 && span[3] == 0x00)
        {
            encodingName = "UTF-32 LE";
            decoded = Encoding.UTF32.GetString(span[4..((span.Length - 4) / 4 * 4 + 4)]);
        }
        else if (span.Length >= 4 && span[0] == 0x00 && span[1] == 0x00 && span[2] == 0xFE && span[3] == 0xFF)
        {
            encodingName = "UTF-32 BE";
            var utf32Be = new UTF32Encoding(bigEndian: true, byteOrderMark: false);
            decoded = utf32Be.GetString(span[4..((span.Length - 4) / 4 * 4 + 4)]);
        }
        else if (span.Length >= 2 && span[0] == 0xFF && span[1] == 0xFE)
        {
            encodingName = "UTF-16 LE";
            decoded = Encoding.Unicode.GetString(span[2..((span.Length - 2) / 2 * 2 + 2)]);
        }
        else if (span.Length >= 2 && span[0] == 0xFE && span[1] == 0xFF)
        {
            encodingName = "UTF-16 BE";
            decoded = Encoding.BigEndianUnicode.GetString(span[2..((span.Length - 2) / 2 * 2 + 2)]);
        }
        else
        {
            if (LooksBinary(span))
                return ("", false, "binary");

            try
            {
                // 截断处可能切开多字节 UTF-8 字符，先裁掉最多 3 字节的不完整尾部再做严格校验。
                decoded = DecodeUtf8Prefix(span, byteTruncated, strict: true);
                encodingName = "UTF-8";
            }
            catch (DecoderFallbackException)
            {
                encodingName = "GB18030";
                decoded = GetGb18030().GetString(span);
            }
        }

        if (decoded.Contains('\0'))
            return ("", false, "binary");

        var charTruncated = decoded.Length > maxChars;
        var text = charTruncated ? decoded[..maxChars] : decoded;
        return (text, byteTruncated || charTruncated, encodingName);
    }

    private static string DecodeUtf8Prefix(ReadOnlySpan<byte> span, bool truncated, bool strict)
    {
        if (truncated && span.Length > 0)
        {
            var trailing = 0;
            while (trailing < 3 && trailing < span.Length && (span[^(trailing + 1)] & 0xC0) == 0x80)
                trailing++;
            if (trailing < span.Length && (span[^(trailing + 1)] & 0xC0) == 0xC0)
                span = span[..^(trailing + 1)];
        }
        return (strict ? StrictUtf8 : Encoding.UTF8).GetString(span);
    }

    private static bool LooksBinary(ReadOnlySpan<byte> span)
    {
        var suspicious = 0;
        foreach (var b in span)
        {
            if (b == 0) return true;
            if (b < 0x20 && b is not (0x09 or 0x0A or 0x0D or 0x0C or 0x08))
                suspicious++;
        }
        return suspicious > 0 && suspicious * 10 > span.Length;
    }

    private static Encoding GetGb18030()
    {
        if (_gb18030 != null) return _gb18030;
        lock (EncodingGate)
        {
            if (_gb18030 == null)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                _gb18030 = Encoding.GetEncoding(54936);
            }
            return _gb18030;
        }
    }
}
