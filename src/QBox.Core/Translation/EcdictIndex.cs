using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32.SafeHandles;

namespace QBox.Core.Translation;

public sealed class EcdictIndex : IDisposable
{
    private const int HeaderSize = 22;
    private const int IndexSize = 14;
    private const int MaxRecordBytes = 1024 * 1024;
    private readonly SafeFileHandle _file;
    private readonly int _count;
    private readonly long _indexOffset;

    public EcdictIndex(string path)
    {
        _file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
        try
        {
            Span<byte> header = stackalloc byte[HeaderSize];
            ReadExactly(header, 0);
            _count = BinaryPrimitives.ReadInt32LittleEndian(header[10..]);
            _indexOffset = BinaryPrimitives.ReadInt64LittleEndian(header[14..]);
            var length = RandomAccess.GetLength(_file);
            if (!header[..8].SequenceEqual("QBOXDICT"u8) || BinaryPrimitives.ReadUInt16LittleEndian(header[8..]) != 1
                || _count < 0 || _indexOffset < HeaderSize || _indexOffset > length
                || length - _indexOffset != (long)_count * IndexSize)
                throw new InvalidDataException("离线词典索引格式无效。");
        }
        catch
        {
            _file.Dispose();
            throw;
        }
    }

    public static void BuildFromCsv(string csvPath, string outputQdictPath, CancellationToken cancellationToken = default)
    {
        using var parser = new TextFieldParser(csvPath, Encoding.UTF8) { TrimWhiteSpace = false, HasFieldsEnclosedInQuotes = true };
        parser.SetDelimiters(",");
        var columns = parser.ReadFields() ?? throw new InvalidDataException("ECDICT 文件没有表头。");
        int Column(string name) => Array.FindIndex(columns, column => column.Equals(name, StringComparison.OrdinalIgnoreCase));
        var wordIndex = Column("word");
        var translationIndex = Column("translation");
        if (wordIndex < 0 || translationIndex < 0)
            throw new InvalidDataException("ECDICT 文件缺少 word 或 translation 列。");
        var fieldIndices = new[] { Column("phonetic"), translationIndex, Column("definition"), Column("pos"),
            Column("exchange"), Column("tag"), Column("collins"), Column("oxford") };
        outputQdictPath = Path.GetFullPath(outputQdictPath);
        Directory.CreateDirectory(Path.GetDirectoryName(outputQdictPath)!);
        var temporary = outputQdictPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true))
            {
                output.Position = HeaderSize;
                // 构建时只保留词头和记录位置，释义数据直接写入临时文件。
                var records = new Dictionary<string, (long Offset, ushort WordLength, int RecordLength)>(StringComparer.Ordinal);
                while (!parser.EndOfData)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var fields = parser.ReadFields()!;
                    string Field(int index) => index >= 0 && index < fields.Length ? fields[index] : "";
                    var word = Field(wordIndex).Trim().ToLowerInvariant();
                    var wordBytes = Encoding.UTF8.GetBytes(word);
                    if (wordBytes.Length is 0 or > ushort.MaxValue || records.ContainsKey(word)) continue;
                    var offset = output.Position;
                    writer.Write(wordBytes);
                    foreach (var index in fieldIndices) writer.Write(Field(index));
                    var recordLength = checked((int)(output.Position - offset));
                    if (recordLength > MaxRecordBytes) throw new InvalidDataException("ECDICT 词条超出索引记录大小。");
                    records.Add(word, (offset, (ushort)wordBytes.Length, recordLength));
                }
                if (records.Count == 0) throw new InvalidDataException("ECDICT 文件没有词条。");
                var indexOffset = output.Position;
                foreach (var record in records.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => item.Value))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.Write(record.Offset);
                    writer.Write(record.WordLength);
                    writer.Write(record.RecordLength);
                }
                output.Position = 0;
                writer.Write("QBOXDICT"u8);
                writer.Write((ushort)1);
                writer.Write(records.Count);
                writer.Write(indexOffset);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, outputQdictPath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public bool TryLookup(string word, out DictionaryEntry? entry)
    {
        var normalized = word.Trim().ToLowerInvariant();
        if (TryLookupExact(normalized, out entry)) return true;
        foreach (var candidate in Inflections(normalized))
            if (TryLookupExact(candidate, out entry)) return true;
        return false;
    }

    private bool TryLookupExact(string word, out DictionaryEntry? entry)
    {
        entry = null;
        Span<byte> index = stackalloc byte[IndexSize];
        Span<byte> smallWord = stackalloc byte[256];
        var left = 0;
        var right = _count - 1;
        while (left <= right)
        {
            var middle = left + (right - left) / 2;
            ReadExactly(index, _indexOffset + (long)middle * IndexSize);
            var offset = BinaryPrimitives.ReadInt64LittleEndian(index);
            var wordLength = BinaryPrimitives.ReadUInt16LittleEndian(index[8..]);
            var recordLength = BinaryPrimitives.ReadInt32LittleEndian(index[10..]);
            if (wordLength == 0 || recordLength < wordLength || recordLength > MaxRecordBytes
                || offset < HeaderSize || offset > _indexOffset - recordLength)
                throw new InvalidDataException("离线词典记录损坏。");
            var wordBytes = wordLength <= smallWord.Length ? smallWord[..wordLength] : new byte[wordLength].AsSpan();
            ReadExactly(wordBytes, offset);
            var headword = Encoding.UTF8.GetString(wordBytes);
            var comparison = StringComparer.Ordinal.Compare(headword, word);
            if (comparison < 0) left = middle + 1;
            else if (comparison > 0) right = middle - 1;
            else
            {
                var bytes = new byte[recordLength - wordLength];
                ReadExactly(bytes, offset + wordLength);
                using var reader = new BinaryReader(new MemoryStream(bytes, writable: false), Encoding.UTF8);
                var phonetic = reader.ReadString();
                var translation = reader.ReadString();
                var definition = reader.ReadString();
                var pos = reader.ReadString();
                var exchange = reader.ReadString();
                var tag = reader.ReadString();
                _ = int.TryParse(reader.ReadString(), CultureInfo.InvariantCulture, out var collins);
                var oxford = reader.ReadString() == "1";
                entry = new(headword, phonetic, translation, definition, pos, exchange, collins, oxford, tag);
                return true;
            }
        }
        return false;
    }

    private void ReadExactly(Span<byte> destination, long offset)
    {
        while (!destination.IsEmpty)
        {
            var read = RandomAccess.Read(_file, destination, offset);
            if (read == 0) throw new EndOfStreamException("离线词典数据不完整。");
            destination = destination[read..];
            offset += read;
        }
    }

    private static IEnumerable<string> Inflections(string word)
    {
        if (word.Length < 4 || !word.All(char.IsAsciiLetter)) yield break;
        if (word.EndsWith("ies", StringComparison.Ordinal) || word.EndsWith("ied", StringComparison.Ordinal))
            yield return word[..^3] + "y";
        var suffixLength = word.EndsWith("ing", StringComparison.Ordinal) ? 3 :
            word.EndsWith("ed", StringComparison.Ordinal) ? 2 : 0;
        if (suffixLength != 0 && word.Length - suffixLength >= 2)
        {
            var stem = word[..^suffixLength];
            yield return stem;
            if (stem.Length > 2 && stem[^1] == stem[^2]) yield return stem[..^1];
            yield return stem + "e";
        }
        if (word.EndsWith('s')) yield return word[..^1];
        if (word.EndsWith("es", StringComparison.Ordinal)) yield return word[..^2];
    }

    public void Dispose() => _file.Dispose();
}
