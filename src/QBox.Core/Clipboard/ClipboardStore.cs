using System.IO.Compression;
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
                if (PruneExpiredAndExcess(now)) CleanupOrphanBlobs();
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
            var numericSearch = search.All(char.IsAsciiDigit);
            var scored = new List<(ClipboardEntry Entry, int LiteralRank, int Score)>();
            foreach (var entry in filtered)
            {
                var literalRank = GetLiteralRank(entry, search, numericSearch);
                var score = ScoreEntry(entry, prepared);
                if (literalRank > 0 || score > 0) scored.Add((entry, literalRank, score));
            }
            return scored
                .OrderByDescending(item => item.Entry.IsPinned)
                .ThenByDescending(item => item.LiteralRank)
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

    public ClipboardExportResult ExportArchive(string archivePath, bool pinnedOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ClipboardEntry[] exported;
        lock (_gate)
        {
            exported = (pinnedOnly ? _entries.Where(e => e.IsPinned) : _entries).ToArray();
        }

        var fullTarget = Path.GetFullPath(archivePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullTarget)!);
        var temporary = fullTarget + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var indexEntry = zip.CreateEntry("index.json", CompressionLevel.Optimal);
                using (var entryStream = indexEntry.Open())
                    JsonSerializer.Serialize(entryStream, new ClipboardIndexSnapshot(1, exported), JsonOptions);

                var writtenBlobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in exported)
                {
                    AddBlobToZip(zip, item.TextBlobName, writtenBlobs);
                    AddBlobToZip(zip, item.PayloadBlobName, writtenBlobs);
                }
            }
            File.Move(temporary, fullTarget, overwrite: true);
            return new(exported.Length, exported.Count(e => e.IsPinned));
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public ClipboardImportResult ImportArchive(string archivePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        var fullSource = Path.GetFullPath(archivePath);
        if (!File.Exists(fullSource)) throw new FileNotFoundException("找不到剪贴板备份文件", fullSource);

        ClipboardIndexSnapshot? snapshot;
        var stagedBlobs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        using (var stream = new FileStream(fullSource, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
        {
            var indexEntry = zip.GetEntry("index.json") ?? throw new InvalidDataException("备份包缺少 index.json");
            using (var indexStream = indexEntry.Open())
                snapshot = JsonSerializer.Deserialize<ClipboardIndexSnapshot>(indexStream, JsonOptions);

            if (snapshot is not { Version: 1, Entries: not null })
                throw new InvalidDataException("备份包版本无效或格式损坏");

            foreach (var item in snapshot.Entries)
            {
                if (!IsValidEntry(item)) continue;
                ReadBlobFromZip(zip, item.TextBlobName, ClipboardLimits.MaxTextBytes, stagedBlobs);
                ReadBlobFromZip(zip, item.PayloadBlobName, ClipboardLimits.MaxImageBytes, stagedBlobs);
            }
        }

        var added = 0;
        var merged = 0;
        var total = 0;
        lock (_gate)
        {
            if (stagedBlobs.Count > 0) Directory.CreateDirectory(_blobsDirectory);

            foreach (var raw in snapshot.Entries!)
            {
                if (!IsValidEntry(raw)) continue;
                // 过滤非法或含路径穿越字符的 blob 名，避免写入外部目录。
                var textBlob = IsSafeBlobName(raw.TextBlobName) && stagedBlobs.ContainsKey(raw.TextBlobName!) ? raw.TextBlobName : null;
                var payloadBlob = IsSafeBlobName(raw.PayloadBlobName) && stagedBlobs.ContainsKey(raw.PayloadBlobName!) ? raw.PayloadBlobName : null;

                var existingIndex = _entries.FindIndex(item => item.Hash == raw.Hash);
                if (existingIndex >= 0)
                {
                    var existing = _entries[existingIndex];
                    var updatedTextBlob = existing.TextBlobName ?? textBlob;
                    var updatedPayloadBlob = existing.PayloadBlobName ?? payloadBlob;
                    // 纯文本与同正文的 HTML 共用哈希，只有备份确实带有 HTML 数据时才升级。
                    var promoteHtml = existing.Kind == ClipboardEntryKind.Text && raw.Kind == ClipboardEntryKind.Html &&
                        payloadBlob != null && payloadBlob.EndsWith(".html", StringComparison.OrdinalIgnoreCase);
                    if (promoteHtml) updatedPayloadBlob = payloadBlob;
                    if (updatedTextBlob != null && stagedBlobs.TryGetValue(updatedTextBlob, out var tb))
                        WriteBlobIfMissing(updatedTextBlob, tb);
                    if (updatedPayloadBlob != null && stagedBlobs.TryGetValue(updatedPayloadBlob, out var pb))
                        WriteBlobIfMissing(updatedPayloadBlob, pb);

                    _entries[existingIndex] = existing with
                    {
                        Kind = promoteHtml ? ClipboardEntryKind.Html : existing.Kind,
                        ByteSize = promoteHtml ? raw.ByteSize : existing.ByteSize,
                        IsPinned = existing.IsPinned || raw.IsPinned,
                        UpdatedAt = raw.UpdatedAt > existing.UpdatedAt ? raw.UpdatedAt : existing.UpdatedAt,
                        TextBlobName = updatedTextBlob,
                        PayloadBlobName = updatedPayloadBlob
                    };
                    merged++;
                }
                else
                {
                    if (textBlob != null) WriteBlobIfMissing(textBlob, stagedBlobs[textBlob]);
                    if (payloadBlob != null) WriteBlobIfMissing(payloadBlob, stagedBlobs[payloadBlob]);

                    _entries.Add(raw with
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        TextBlobName = textBlob,
                        PayloadBlobName = payloadBlob
                    });
                    added++;
                }
            }

            // 合并后按置顶在前 + 时间降序规范排列，并按当前保留策略裁剪未置顶溢出项。
            var normalized = _entries
                .OrderByDescending(e => e.IsPinned)
                .ThenByDescending(e => e.UpdatedAt)
                .ToList();
            _entries.Clear();
            _entries.AddRange(normalized);
            PruneExpiredAndExcess(_time.GetUtcNow());
            CleanupOrphanBlobs();
            total = _entries.Count;
        }

        Save();
        return new(added, merged, total);
    }

    private void AddBlobToZip(ZipArchive zip, string? blobName, HashSet<string> writtenBlobs)
    {
        if (!IsSafeBlobName(blobName) || !writtenBlobs.Add(blobName!)) return;
        var path = Path.Combine(_blobsDirectory, blobName!);
        if (!File.Exists(path)) return;
        var entry = zip.CreateEntry("blobs/" + blobName, CompressionLevel.Optimal);
        using var source = File.OpenRead(path);
        using var dest = entry.Open();
        source.CopyTo(dest);
    }

    private static void ReadBlobFromZip(ZipArchive zip, string? blobName, int maxBytes, Dictionary<string, byte[]> staged)
    {
        if (!IsSafeBlobName(blobName) || staged.ContainsKey(blobName!)) return;
        var entry = zip.GetEntry("blobs/" + blobName);
        if (entry == null || entry.Length < 0 || entry.Length > maxBytes) return;
        using var stream = entry.Open();
        using var ms = new MemoryStream((int)Math.Min(entry.Length, maxBytes));
        var buffer = new byte[8192];
        int read;
        long total = 0;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes) throw new InvalidDataException("备份包内单个资源超出体积限制");
            ms.Write(buffer, 0, read);
        }
        staged[blobName!] = ms.ToArray();
    }

    private static bool IsSafeBlobName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        Path.GetFileName(name) == name &&
        !name.Contains("..", StringComparison.Ordinal);

    private int GetLiteralRank(ClipboardEntry entry, string search, bool numericSearch)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (entry.InlineText is { } text)
        {
            if (string.Equals(text, search, comparison)) return 3;
            if (!text.Contains(search, comparison)) return 0;
            // 输入编号片段时，单独复制的编号优先于包含同样片段的日志。
            return numericSearch && text.All(char.IsAsciiDigit) ? 2 : 1;
        }
        if (entry.Files is { Length: > 0 } files)
            return files.Any(file => file.Contains(search, comparison)) ? 1 : 0;
        if (entry.Summary.Contains(search, comparison)) return 1;
        if (!IsSafeBlobName(entry.TextBlobName)) return 0;

        // 摘要可能截掉日志后半段。大文本只做连续匹配，避免在正文上运行模糊对齐。
        try { return ReadText(entry).Contains(search, comparison) ? 1 : 0; }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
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

    public bool PruneExpired()
    {
        lock (_gate)
        {
            if (!PruneExpiredAndExcess(_time.GetUtcNow())) return false;
            CleanupOrphanBlobs();
            return true;
        }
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
