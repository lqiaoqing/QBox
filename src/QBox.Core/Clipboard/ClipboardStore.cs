using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QBox.Core.Matching;

namespace QBox.Core.Clipboard;

/// <summary>
/// 管理剪贴板历史的去重、淘汰、检索、编辑及本地原子持久化。
/// </summary>
public sealed class ClipboardStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private readonly string _directory;
    private readonly string _indexPath;
    private readonly string _blobsDirectory;
    private readonly List<ClipboardEntry> _entries = [];
    // 缓存摘要的拼音与字符预编译对象，避免 500 条检索时重复分词。
    private readonly Dictionary<string, PreparedApplicationName> _preparedSummaries = new(StringComparer.Ordinal);
    private int _maxEntries;
    private int _retentionDays;

    public ClipboardStore(
        string directory,
        int maxEntries = ClipboardLimits.DefaultMaxEntries,
        int retentionDays = ClipboardLimits.DefaultRetentionDays,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _indexPath = Path.Combine(_directory, "index.json");
        _blobsDirectory = Path.Combine(_directory, "blobs");
        _maxEntries = Math.Clamp(maxEntries, 10, 5000);
        _retentionDays = Math.Clamp(retentionDays, 1, 3650);
        _time = timeProvider ?? TimeProvider.System;
    }

    public string DirectoryPath => _directory;

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public int MaxEntries
    {
        get { lock (_gate) return _maxEntries; }
    }

    public int RetentionDays
    {
        get { lock (_gate) return _retentionDays; }
    }

    public void Load()
    {
        lock (_gate)
        {
            _entries.Clear();
            _preparedSummaries.Clear();
            if (!File.Exists(_indexPath)) return;
            var snapshot = JsonSerializer.Deserialize<ClipboardIndexSnapshot>(File.ReadAllBytes(_indexPath), JsonOptions);
            if (snapshot is { Version: 1, Entries: not null })
            {
                _entries.AddRange(snapshot.Entries.Where(IsValidEntry));
                PruneExpiredAndExcess(_time.GetUtcNow());
                PartitionPinnedInPlace();
                CleanupOrphanBlobs();
            }
        }
    }

    public void Save()
    {
        ClipboardIndexSnapshot snapshot;
        lock (_gate)
        {
            snapshot = new ClipboardIndexSnapshot(1, _entries.ToArray());
        }
        Directory.CreateDirectory(_directory);
        var temporary = _indexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions));
            File.Move(temporary, _indexPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public void UpdatePolicy(int maxEntries, int retentionDays)
    {
        lock (_gate)
        {
            _maxEntries = Math.Clamp(maxEntries, 10, 5000);
            _retentionDays = Math.Clamp(retentionDays, 1, 3650);
            if (PruneExpiredAndExcess(_time.GetUtcNow()))
                CleanupOrphanBlobs();
        }
    }

    public ClipboardEntry? Add(ClipboardCapture capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        var normalized = NormalizeCapture(capture);
        if (normalized == null) return null;

        var now = _time.GetUtcNow();
        lock (_gate)
        {
            var existingIndex = _entries.FindIndex(item => item.Hash == normalized.Hash);
            if (existingIndex >= 0)
            {
                var existing = _entries[existingIndex];
                string? updatedPayloadBlob = existing.PayloadBlobName;
                var updatedKind = existing.Kind;
                var updatedByteSize = existing.ByteSize;
                if (normalized.PayloadBytes is { } newPayload && normalized.PayloadExtension is { } newExt &&
                    capture.Kind == ClipboardEntryKind.Html)
                {
                    Directory.CreateDirectory(_blobsDirectory);
                    updatedPayloadBlob = normalized.Hash + newExt;
                    WriteBlobIfMissing(updatedPayloadBlob, newPayload, overwrite: true);
                    updatedKind = ClipboardEntryKind.Html;
                    updatedByteSize = normalized.TotalBytes;
                }
                var updated = existing with
                {
                    Kind = updatedKind,
                    PayloadBlobName = updatedPayloadBlob,
                    ByteSize = updatedByteSize,
                    UpdatedAt = now,
                    SourceApp = string.IsNullOrWhiteSpace(capture.SourceApp) ? existing.SourceApp : capture.SourceApp
                };
                _entries.RemoveAt(existingIndex);
                if (updated.IsPinned)
                {
                    // 已置顶条目保持在置顶区原位置，不破坏用户手动排好的置顶顺序。
                    _entries.Insert(Math.Min(existingIndex, CountPinned()), updated);
                }
                else
                {
                    _entries.Insert(CountPinned(), updated);
                }
                return updated;
            }

            Directory.CreateDirectory(_blobsDirectory);
            string? textBlobName = null;
            string? payloadBlobName = null;
            string? inlineText = null;

            if (normalized.Text is { } text)
            {
                if (normalized.TextBytes.Length <= ClipboardLimits.InlineTextThresholdBytes)
                    inlineText = text;
                else
                {
                    textBlobName = normalized.Hash + ".txt";
                    WriteBlobIfMissing(textBlobName, normalized.TextBytes);
                }
            }

            if (normalized.PayloadBytes is { } payload && normalized.PayloadExtension is { } ext)
            {
                payloadBlobName = normalized.Hash + ext;
                WriteBlobIfMissing(payloadBlobName, payload);
            }

            var entry = new ClipboardEntry
            {
                Id = Guid.NewGuid().ToString("N"),
                Kind = capture.Kind,
                Hash = normalized.Hash,
                Summary = normalized.Summary,
                InlineText = inlineText,
                TextBlobName = textBlobName,
                PayloadBlobName = payloadBlobName,
                Files = normalized.Files,
                ImageWidth = capture.ImageWidth,
                ImageHeight = capture.ImageHeight,
                ByteSize = normalized.TotalBytes,
                CreatedAt = now,
                UpdatedAt = now,
                IsPinned = false,
                SourceApp = string.IsNullOrWhiteSpace(capture.SourceApp) ? null : capture.SourceApp.Trim()
            };

            _entries.Insert(CountPinned(), entry);
            PruneExpiredAndExcess(now);
            PartitionPinnedInPlace();
            CleanupOrphanBlobs();
            return entry;
        }
    }

    public IReadOnlyList<ClipboardEntry> Query(string? query, ClipboardFilterKind filter = ClipboardFilterKind.All, int limit = 200)
    {
        var search = query?.Trim() ?? "";
        lock (_gate)
        {
            var filtered = _entries.Where(entry => MatchesFilter(entry.Kind, filter));
            if (search.Length == 0)
                return filtered.Take(Math.Max(1, limit)).ToArray();

            var prepared = new FuzzyMatcher().Prepare(search);
            var scored = new List<(ClipboardEntry Entry, int Score)>();
            foreach (var entry in filtered)
            {
                var score = ScoreEntry(entry, prepared);
                if (score > 0) scored.Add((entry, score));
            }
            return scored
                .OrderByDescending(item => item.Entry.IsPinned)
                .ThenByDescending(item => item.Score)
                .ThenByDescending(item => item.Entry.UpdatedAt)
                .Take(Math.Max(1, limit))
                .Select(item => item.Entry)
                .ToArray();
        }
    }

    public ClipboardEntry? FindById(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (_gate) return _entries.FirstOrDefault(entry => entry.Id == id);
    }

    public ClipboardEntry? TogglePin(string id)
    {
        lock (_gate)
        {
            var index = _entries.FindIndex(entry => entry.Id == id);
            if (index < 0) return null;
            var updated = _entries[index] with { IsPinned = !_entries[index].IsPinned };
            _entries.RemoveAt(index);
            var insertAt = updated.IsPinned ? 0 : CountPinned();
            _entries.Insert(insertAt, updated);
            return updated;
        }
    }

    public bool Move(string id, int delta)
    {
        if (delta == 0) return false;
        lock (_gate)
        {
            var index = _entries.FindIndex(entry => entry.Id == id);
            if (index < 0) return false;
            var target = index + (delta < 0 ? -1 : 1);
            if (target < 0 || target >= _entries.Count) return false;
            // 仅允许在同分组（同为置顶或同为最近）内调整顺序，避免破坏置顶区在前的不变量。
            if (_entries[index].IsPinned != _entries[target].IsPinned) return false;
            (_entries[index], _entries[target]) = (_entries[target], _entries[index]);
            return true;
        }
    }

    public ClipboardEntry? UpdateText(string id, string newText)
    {
        ArgumentNullException.ThrowIfNull(newText);
        if (newText.Length == 0) return null;
        var textBytes = Encoding.UTF8.GetBytes(newText);
        if (textBytes.Length > ClipboardLimits.MaxTextBytes) return null;

        lock (_gate)
        {
            var index = _entries.FindIndex(entry => entry.Id == id);
            if (index < 0) return null;
            var current = _entries[index];
            if (current.Kind is not (ClipboardEntryKind.Text or ClipboardEntryKind.Html)) return null;

            var hash = ComputeTextHash(ClipboardEntryKind.Text, textBytes);
            var summary = BuildTextSummary(newText);
            string? inlineText = null;
            string? textBlobName = null;
            if (textBytes.Length <= ClipboardLimits.InlineTextThresholdBytes)
                inlineText = newText;
            else
            {
                Directory.CreateDirectory(_blobsDirectory);
                textBlobName = hash + ".txt";
                WriteBlobIfMissing(textBlobName, textBytes);
            }

            // 编辑纯文本后退化为 Text 类型，避免粘贴时仍回放编辑前的旧 HTML 片段。
            var updated = current with
            {
                Kind = ClipboardEntryKind.Text,
                Hash = hash,
                Summary = summary,
                InlineText = inlineText,
                TextBlobName = textBlobName,
                PayloadBlobName = null,
                ByteSize = textBytes.Length,
                UpdatedAt = _time.GetUtcNow()
            };
            _entries.RemoveAt(index);
            _entries.Insert(updated.IsPinned ? Math.Min(index, CountPinned()) : CountPinned(), updated);
            _preparedSummaries.Remove(current.Id);
            CleanupOrphanBlobs();
            return updated;
        }
    }

    public bool Delete(string id)
    {
        lock (_gate)
        {
            var index = _entries.FindIndex(entry => entry.Id == id);
            if (index < 0) return false;
            _entries.RemoveAt(index);
            _preparedSummaries.Remove(id);
            CleanupOrphanBlobs();
            return true;
        }
    }

    public int ClearUnpinned()
    {
        lock (_gate)
        {
            var removed = _entries.RemoveAll(entry => !entry.IsPinned);
            if (removed > 0)
            {
                _preparedSummaries.Clear();
                CleanupOrphanBlobs();
            }
            return removed;
        }
    }

    public string ReadText(ClipboardEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.InlineText != null) return entry.InlineText;
        if (entry.TextBlobName != null)
        {
            var path = Path.Combine(_blobsDirectory, entry.TextBlobName);
            if (File.Exists(path)) return File.ReadAllText(path, Encoding.UTF8);
        }
        if (entry.Kind == ClipboardEntryKind.Files && entry.Files is { Length: > 0 })
            return string.Join(Environment.NewLine, entry.Files);
        return entry.Summary;
    }

    public byte[]? ReadHtmlBytes(ClipboardEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind != ClipboardEntryKind.Html || entry.PayloadBlobName == null) return null;
        var path = Path.Combine(_blobsDirectory, entry.PayloadBlobName);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    public string? GetImageBlobPath(ClipboardEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind != ClipboardEntryKind.Image || entry.PayloadBlobName == null) return null;
        var path = Path.Combine(_blobsDirectory, entry.PayloadBlobName);
        return File.Exists(path) ? path : null;
    }

    private int ScoreEntry(ClipboardEntry entry, PreparedQuery query)
    {
        if (!_preparedSummaries.TryGetValue(entry.Id, out var preparedSummary))
        {
            preparedSummary = new PreparedApplicationName(entry.Summary);
            _preparedSummaries[entry.Id] = preparedSummary;
        }
        var summaryMatch = preparedSummary.Match(query, extended: true);
        if (summaryMatch.Score > 0) return summaryMatch.Score;

        if (entry.InlineText != null && !string.Equals(entry.InlineText, entry.Summary, StringComparison.Ordinal))
        {
            var inlineScore = query.Score(entry.InlineText);
            if (inlineScore > 0) return inlineScore;
        }

        if (entry.Files is { Length: > 0 })
        {
            var best = 0;
            foreach (var file in entry.Files)
            {
                var score = query.Score(file);
                if (score > best) best = score;
            }
            if (best > 0) return best;
        }
        return 0;
    }

    private static bool MatchesFilter(ClipboardEntryKind kind, ClipboardFilterKind filter) => filter switch
    {
        ClipboardFilterKind.All => true,
        ClipboardFilterKind.Text => kind is ClipboardEntryKind.Text or ClipboardEntryKind.Html,
        ClipboardFilterKind.Image => kind == ClipboardEntryKind.Image,
        ClipboardFilterKind.Files => kind == ClipboardEntryKind.Files,
        _ => true
    };

    private int CountPinned()
    {
        var count = 0;
        for (var i = 0; i < _entries.Count && _entries[i].IsPinned; i++) count++;
        return count;
    }

    private void PartitionPinnedInPlace()
    {
        // 稳定分组：置顶条目保持原有相对顺序在前，未置顶条目保持原有相对顺序在后。
        var ordered = _entries.OrderByDescending(entry => entry.IsPinned).ToList();
        _entries.Clear();
        _entries.AddRange(ordered);
    }

    private bool PruneExpiredAndExcess(DateTimeOffset now)
    {
        var cutoff = now.AddDays(-_retentionDays);
        var changed = _entries.RemoveAll(entry => !entry.IsPinned && entry.UpdatedAt < cutoff) > 0;
        var unpinnedCount = _entries.Count(entry => !entry.IsPinned);
        if (unpinnedCount <= _maxEntries) return changed;

        var toRemove = unpinnedCount - _maxEntries;
        var oldestUnpinned = _entries
            .Where(entry => !entry.IsPinned)
            .OrderBy(entry => entry.UpdatedAt)
            .Take(toRemove)
            .Select(entry => entry.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (oldestUnpinned.Count > 0)
        {
            _entries.RemoveAll(entry => oldestUnpinned.Contains(entry.Id));
            foreach (var id in oldestUnpinned) _preparedSummaries.Remove(id);
            changed = true;
        }
        return changed;
    }

    private void CleanupOrphanBlobs()
    {
        if (!Directory.Exists(_blobsDirectory)) return;
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _entries)
        {
            if (entry.TextBlobName != null) active.Add(entry.TextBlobName);
            if (entry.PayloadBlobName != null) active.Add(entry.PayloadBlobName);
        }
        foreach (var file in Directory.GetFiles(_blobsDirectory))
        {
            var name = Path.GetFileName(file);
            if (!active.Contains(name))
            {
                try { File.Delete(file); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private void WriteBlobIfMissing(string fileName, byte[] data, bool overwrite = false)
    {
        var target = Path.Combine(_blobsDirectory, fileName);
        if (!overwrite && File.Exists(target)) return;
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, data);
            File.Move(temporary, target, overwrite: overwrite);
        }
        catch (IOException) when (!overwrite && File.Exists(target))
        {
            // 同哈希内容可能已被并发写入，保留已存在的不可变内容文件。
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static bool IsValidEntry(ClipboardEntry entry) =>
        !string.IsNullOrWhiteSpace(entry.Id) && !string.IsNullOrWhiteSpace(entry.Hash);

    private static NormalizedCapture? NormalizeCapture(ClipboardCapture capture)
    {
        switch (capture.Kind)
        {
            case ClipboardEntryKind.Text:
            {
                if (string.IsNullOrEmpty(capture.Text) || string.IsNullOrWhiteSpace(capture.Text)) return null;
                var textBytes = Encoding.UTF8.GetBytes(capture.Text);
                if (textBytes.Length > ClipboardLimits.MaxTextBytes) return null;
                var hash = ComputeTextHash(ClipboardEntryKind.Text, textBytes);
                return new(hash, BuildTextSummary(capture.Text), capture.Text, textBytes, null, null, null, textBytes.Length);
            }
            case ClipboardEntryKind.Html:
            {
                var htmlBytes = capture.HtmlBytes;
                if (htmlBytes == null || htmlBytes.Length == 0 || htmlBytes.Length > ClipboardLimits.MaxHtmlBytes) return null;
                var plain = string.IsNullOrWhiteSpace(capture.Text) ? "网页富文本片段" : capture.Text;
                var textBytes = Encoding.UTF8.GetBytes(plain);
                if (textBytes.Length > ClipboardLimits.MaxTextBytes) return null;
                // 富文本与纯文本按纯文本内容统一去重，避免网页/Electron 每次生成不同 HTML 元数据时重复入库。
                var hash = string.IsNullOrWhiteSpace(capture.Text)
                    ? ComputeTextHash(ClipboardEntryKind.Html, htmlBytes)
                    : ComputeTextHash(ClipboardEntryKind.Text, textBytes);
                return new(hash, BuildTextSummary(plain), plain, textBytes, htmlBytes, ".html", null, textBytes.Length + htmlBytes.Length);
            }
            case ClipboardEntryKind.Image:
            {
                var imageBytes = capture.ImageBytes;
                if (imageBytes == null || imageBytes.Length == 0 || imageBytes.Length > ClipboardLimits.MaxImageBytes) return null;
                var hash = ComputeTextHash(ClipboardEntryKind.Image, imageBytes);
                var dims = capture.ImageWidth > 0 && capture.ImageHeight > 0
                    ? $"图片 · {capture.ImageWidth} × {capture.ImageHeight}"
                    : "图片";
                return new(hash, dims, null, [], imageBytes, ".png", null, imageBytes.Length);
            }
            case ClipboardEntryKind.Files:
            {
                var files = capture.Files?.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (files == null || files.Length == 0 || files.Length > ClipboardLimits.MaxFilesCount) return null;
                var joined = string.Join("\n", files);
                var bytes = Encoding.UTF8.GetBytes(joined);
                var hash = ComputeTextHash(ClipboardEntryKind.Files, bytes);
                var firstName = Path.GetFileName(files[0]);
                if (string.IsNullOrEmpty(firstName)) firstName = files[0];
                var summary = files.Length == 1 ? firstName : $"{firstName} 等 {files.Length} 个文件";
                return new(hash, summary, null, [], null, null, files, bytes.Length);
            }
            default:
                return null;
        }
    }

    private static string BuildTextSummary(string text)
    {
        var builder = new StringBuilder(Math.Min(text.Length, ClipboardLimits.SummaryMaxLength));
        var lastSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (builder.Length > 0 && !lastSpace)
                {
                    builder.Append(' ');
                    lastSpace = true;
                }
            }
            else
            {
                builder.Append(ch);
                lastSpace = false;
            }
            if (builder.Length >= ClipboardLimits.SummaryMaxLength) break;
        }
        return builder.ToString().Trim();
    }

    private static string ComputeTextHash(ClipboardEntryKind kind, byte[] content)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData([(byte)kind]);
        hasher.AppendData(content);
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private static string ComputeMultiPartHash(ClipboardEntryKind kind, byte[] part1, byte[] part2)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData([(byte)kind]);
        hasher.AppendData(part1);
        hasher.AppendData([0]);
        hasher.AppendData(part2);
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private sealed record ClipboardIndexSnapshot(int Version, ClipboardEntry[] Entries);

    private sealed record NormalizedCapture(
        string Hash,
        string Summary,
        string? Text,
        byte[] TextBytes,
        byte[]? PayloadBytes,
        string? PayloadExtension,
        string[]? Files,
        long TotalBytes);
}
