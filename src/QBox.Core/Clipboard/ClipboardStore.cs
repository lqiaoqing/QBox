using System.Buffers;
using System.Runtime.CompilerServices;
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
    // 以不可变条目为键，旧查询与编辑后的同 ID 条目不会互相覆盖，也不会阻止淘汰。
    private readonly ConditionalWeakTable<ClipboardEntry, PreparedApplicationName> _preparedSummaries = new();
    private bool _loadBlocked;
    private readonly bool _policyAvailable;
    private int _maxEntries;
    private int _retentionDays;
    private int _imageRetentionDays;

    public ClipboardStore(
        string directory,
        int maxEntries = ClipboardLimits.DefaultMaxEntries,
        int retentionDays = ClipboardLimits.DefaultRetentionDays,
        TimeProvider? timeProvider = null, bool policyAvailable = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _indexPath = Path.Combine(_directory, "index.json");
        _blobsDirectory = Path.Combine(_directory, "blobs");
        _maxEntries = Math.Clamp(maxEntries, 10, 5000);
        _retentionDays = Math.Clamp(retentionDays, 1, 3650);
        _time = timeProvider ?? TimeProvider.System;
        _policyAvailable = policyAvailable;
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
            _loadBlocked = true;
            var entries = ReadIndex(allowMissing: true);
            _entries.Clear();
            _preparedSummaries.Clear();
            _entries.AddRange(entries);
            _loadBlocked = false;
            PartitionPinnedInPlace();
            if (PruneExpiredAndExcess(_time.GetUtcNow())) SaveLocked();
            else if (entries.Length != 0) CleanupOrphanBlobs();
        }
    }

    private ClipboardEntry[] ReadIndex(bool allowMissing)
    {
        try
        {
            var snapshot = JsonSerializer.Deserialize<ClipboardIndexSnapshot>(File.ReadAllBytes(_indexPath), JsonOptions);
            if (snapshot is not { Version: 1, Entries: not null } ||
                snapshot.Entries.Any(entry => entry == null || !IsValidEntry(entry) || entry.Summary == null))
                throw new InvalidDataException("剪贴板索引无效，已保留原文件。");
            return snapshot.Entries;
        }
        catch (Exception error) when (allowMissing && error is FileNotFoundException or DirectoryNotFoundException)
        { return []; }
    }

    public void Save()
    {
        lock (_gate) SaveLocked();
    }

    private void SaveLocked()
    {
        if (_loadBlocked)
        {
            // 读取失败期间只积累新记录。重新读到完整索引后才允许覆盖和回收正文。
            var original = ReadIndex(allowMissing: false);
            var pending = _entries.Select(item => item.Hash).ToHashSet(StringComparer.Ordinal);
            foreach (var item in original)
            {
                if (!pending.Contains(item.Hash)) _entries.Add(item);
                else if (item.IsPinned)
                {
                    var index = _entries.FindIndex(entry => entry.Hash == item.Hash);
                    _entries[index] = _entries[index] with { IsPinned = true };
                }
            }
            _loadBlocked = false;
            PartitionPinnedInPlace();
            PruneExpiredAndExcess(_time.GetUtcNow());
        }
        var snapshot = new ClipboardIndexSnapshot(1, _entries.ToArray());
        Directory.CreateDirectory(_directory);
        var temporary = _indexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions));
            File.Move(temporary, _indexPath, overwrite: true);
            // 原子替换完成前，磁盘索引仍可能引用旧正文。
            CleanupOrphanBlobs();
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public void UpdatePolicy(int maxEntries, int retentionDays, int imageRetentionDays = 0)
    {
        lock (_gate)
        {
            _maxEntries = Math.Clamp(maxEntries, 10, 5000);
            _retentionDays = Math.Clamp(retentionDays, 1, 3650);
            _imageRetentionDays = imageRetentionDays <= 0 ? 0 : Math.Clamp(imageRetentionDays, 1, 3650);
            PruneExpiredAndExcess(_time.GetUtcNow());
        }
    }

    /// <summary>
    /// 按时间范围预览或清理剪贴板记录，默认保留置顶条目。
    /// </summary>
    public (int Count, long Bytes) PruneByTimeRange(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        bool keepPinned = true,
        bool dryRun = false)
    {
        lock (_gate)
        {
            var matched = _entries.Where(e =>
                (!keepPinned || !e.IsPinned) &&
                e.UpdatedAt >= fromUtc &&
                e.UpdatedAt <= toUtc).ToArray();
            var totalBytes = matched.Sum(e => e.ByteSize);
            if (!dryRun && matched.Length > 0)
            {
                var ids = matched.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
                _entries.RemoveAll(e => ids.Contains(e.Id));
            }
            return (matched.Length, totalBytes);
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
                string? updatedTextBlob = existing.TextBlobName;
                string? updatedPayloadBlob = existing.PayloadBlobName;
                var updatedKind = existing.Kind;
                var updatedByteSize = existing.ByteSize;

                // 重复采集同一内容时补齐磁盘上缺失的正文或图片附件，避免索引与 blobs 长期不一致。
                if (normalized.Text is { } existingText &&
                    normalized.TextBytes.Length > ClipboardLimits.InlineTextThresholdBytes)
                {
                    Directory.CreateDirectory(_blobsDirectory);
                    updatedTextBlob = existing.TextBlobName ?? normalized.Hash + ".txt";
                    WriteBlobIfMissing(updatedTextBlob, normalized.TextBytes);
                }

                if (existing.Kind == ClipboardEntryKind.Image && normalized.PayloadBytes is { } imageBytes)
                {
                    Directory.CreateDirectory(_blobsDirectory);
                    updatedPayloadBlob = existing.PayloadBlobName ?? normalized.Hash + ".png";
                    WriteBlobIfMissing(updatedPayloadBlob, imageBytes);
                }
                else if (normalized.PayloadBytes is { } newPayload && normalized.PayloadExtension is { } newExt &&
                         capture.Kind == ClipboardEntryKind.Html)
                {
                    Directory.CreateDirectory(_blobsDirectory);
                    // HTML 的去重键只包含纯文本，新格式需另写文件，避免改动已提交的载荷。
                    updatedPayloadBlob = normalized.Hash + "-" + Guid.NewGuid().ToString("N") + newExt;
                    WriteBlobIfMissing(updatedPayloadBlob, newPayload);
                    updatedKind = ClipboardEntryKind.Html;
                    updatedByteSize = normalized.TotalBytes;
                }
                var updated = existing with
                {
                    Kind = updatedKind,
                    TextBlobName = updatedTextBlob,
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
                PruneExpiredAndExcess(now);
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
            return entry;
        }
    }

    public IReadOnlyList<ClipboardEntry> Query(string? query, ClipboardFilterKind filter = ClipboardFilterKind.All,
        int limit = 200, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var search = query?.Trim() ?? "";
        ClipboardEntry[] snapshot;
        lock (_gate)
        {
            var filtered = _entries.Where(entry => MatchesFilter(entry.Kind, filter));
            if (search.Length == 0)
                return filtered.Take(Math.Max(1, limit)).ToArray();
            snapshot = filtered.ToArray();
        }
        // 磁盘正文读取与拼音打分均在锁外，避免查询阻塞采集、置顶或保存。
        var prepared = new FuzzyMatcher().Prepare(search);
        var numericSearch = search.All(char.IsAsciiDigit);
        var scored = new List<(ClipboardEntry Entry, int LiteralRank, int Score)>();
        char[]? buffer = null;
        try
        {
            foreach (var entry in snapshot)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var literalRank = GetLiteralRank(entry, search, numericSearch, ref buffer, cancellationToken);
                var score = ScoreEntry(entry, prepared, cancellationToken);
                if (literalRank > 0 || score > 0) scored.Add((entry, literalRank, score));
            }
        }
        finally
        {
            if (buffer != null) ArrayPool<char>.Shared.Return(buffer, clearArray: true);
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

            var duplicateIndex = _entries.FindIndex(i => i != current && i.Hash == hash);
            if (duplicateIndex >= 0)
            {
                var other = _entries[duplicateIndex];
                // 编辑导致与已有条目同内容时合并为一条，保留置顶与仍有效的富文本载荷。
                var keepHtml = other.Kind == ClipboardEntryKind.Html &&
                    IsSafeBlobName(other.PayloadBlobName) &&
                    File.Exists(Path.Combine(_blobsDirectory, other.PayloadBlobName!));
                var merged = other with
                {
                    Kind = keepHtml ? ClipboardEntryKind.Html : ClipboardEntryKind.Text,
                    Summary = keepHtml ? other.Summary : summary,
                    InlineText = keepHtml && other.InlineText != null ? other.InlineText : inlineText,
                    TextBlobName = keepHtml && other.TextBlobName != null &&
                                   File.Exists(Path.Combine(_blobsDirectory, other.TextBlobName))
                        ? other.TextBlobName
                        : textBlobName,
                    PayloadBlobName = keepHtml ? other.PayloadBlobName : null,
                    ByteSize = keepHtml ? other.ByteSize : textBytes.Length,
                    IsPinned = current.IsPinned || other.IsPinned,
                    UpdatedAt = _time.GetUtcNow()
                };

                // 先移除索引较大者，保证另一索引不发生偏移。
                if (duplicateIndex > index)
                {
                    _entries.RemoveAt(duplicateIndex);
                    _entries.RemoveAt(index);
                }
                else
                {
                    _entries.RemoveAt(index);
                    _entries.RemoveAt(duplicateIndex);
                }

                if (merged.IsPinned)
                {
                    var insertAt = other.IsPinned ? duplicateIndex : index;
                    if (other.IsPinned && duplicateIndex > index) insertAt--;
                    _entries.Insert(Math.Clamp(insertAt, 0, CountPinned()), merged);
                }
                else
                {
                    _entries.Insert(CountPinned(), merged);
                }
                PartitionPinnedInPlace();
                return merged;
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
            return string.Empty;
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

    /// <summary>
    /// 只读导出剪贴板归档：直接读取磁盘 index.json 与 blobs，绝不触发裁剪、回写或孤儿清理，用于统一备份与恢复点。
    /// </summary>
    public static ClipboardExportResult ExportArchiveReadOnly(string clipboardDirectory, string archivePath, bool pinnedOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clipboardDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);

        var dir = Path.GetFullPath(clipboardDirectory);
        var indexPath = Path.Combine(dir, "index.json");
        var blobsDir = Path.Combine(dir, "blobs");
        ClipboardEntry[] entries;
        if (!File.Exists(indexPath))
        {
            entries = [];
        }
        else
        {
            var snapshot = JsonSerializer.Deserialize<ClipboardIndexSnapshot>(File.ReadAllBytes(indexPath), JsonOptions);
            if (snapshot is not { Version: 1, Entries: not null } ||
                snapshot.Entries.Any(entry => entry == null || !IsValidEntry(entry) || entry.Summary == null))
                throw new InvalidDataException("剪贴板索引无效，已中止只读导出。");
            entries = (pinnedOnly ? snapshot.Entries.Where(e => e.IsPinned) : snapshot.Entries).ToArray();
        }

        var missingCount = 0;
        foreach (var item in entries)
        {
            if (item.Kind is ClipboardEntryKind.Text or ClipboardEntryKind.Html)
            {
                if (item.InlineText == null && !IsBlobPresentAt(blobsDir, item.TextBlobName)) missingCount++;
                else if (item.Kind == ClipboardEntryKind.Html && !IsBlobPresentAt(blobsDir, item.PayloadBlobName)) missingCount++;
            }
            else if (item.Kind == ClipboardEntryKind.Image && !IsBlobPresentAt(blobsDir, item.PayloadBlobName)) missingCount++;
            else if (item.Kind == ClipboardEntryKind.Files && (item.Files == null || item.Files.Length == 0)) missingCount++;
        }
        if (missingCount > 0)
            throw new InvalidDataException($"只读导出中止：有 {missingCount} 条记录缺少正文或附件文件，已保留原备份。");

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
                    JsonSerializer.Serialize(entryStream, new ClipboardIndexSnapshot(1, entries), JsonOptions);

                var writtenBlobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in entries)
                {
                    AddBlobFromDirectory(zip, blobsDir, item.TextBlobName, writtenBlobs);
                    AddBlobFromDirectory(zip, blobsDir, item.PayloadBlobName, writtenBlobs);
                }
            }
            VerifyArchiveFile(temporary, entries.Length);
            File.Move(temporary, fullTarget, overwrite: true);
            return new(entries.Length, entries.Count(e => e.IsPinned));
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); } catch (IOException) { }
            }
        }
    }

    private static bool IsBlobPresentAt(string blobsDirectory, string? blobName) =>
        IsSafeBlobName(blobName) && File.Exists(Path.Combine(blobsDirectory, blobName!));

    private static void AddBlobFromDirectory(ZipArchive zip, string blobsDirectory, string? blobName, HashSet<string> writtenBlobs)
    {
        if (!IsSafeBlobName(blobName) || !writtenBlobs.Add(blobName!)) return;
        var path = Path.Combine(blobsDirectory, blobName!);
        if (!File.Exists(path))
            throw new InvalidDataException($"缺少正文或附件文件：{blobName}");
        var entry = zip.CreateEntry("blobs/" + blobName, CompressionLevel.Optimal);
        using var source = File.OpenRead(path);
        using var dest = entry.Open();
        source.CopyTo(dest);
    }

    public ClipboardExportResult ExportArchive(string archivePath, bool pinnedOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ClipboardEntry[] exported;
        lock (_gate)
        {
            exported = (pinnedOnly ? _entries.Where(e => e.IsPinned) : _entries).ToArray();
        }

        // 写包前先核对所有必要正文与附件均存在，避免静默生成损坏备份覆盖旧好包。
        var missingCount = 0;
        foreach (var item in exported)
        {
            if (HasMissingRequiredBlob(item)) missingCount++;
        }
        if (missingCount > 0)
            throw new InvalidDataException($"导出中止：有 {missingCount} 条记录缺少正文或附件文件，已保留原备份。");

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
            VerifyArchiveFile(temporary, exported.Length);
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
                if (item == null || !IsValidEntry(item)) continue;
                ReadBlobFromZip(zip, item.TextBlobName, ClipboardLimits.MaxTextBytes, stagedBlobs);
                ReadBlobFromZip(zip, item.PayloadBlobName, ClipboardLimits.MaxImageBytes, stagedBlobs);
            }
        }

        // 在暂存区先区分有效条目与损坏条目，损坏项绝不进入可粘贴历史。
        var validEntries = new List<ClipboardEntry>(snapshot.Entries!.Length);
        var corrupted = 0;
        foreach (var raw in snapshot.Entries!)
        {
            if (IsArchiveEntryHealthy(raw, stagedBlobs)) validEntries.Add(raw);
            else corrupted++;
        }

        var added = 0;
        var merged = 0;
        var pruned = 0;
        var total = 0;
        lock (_gate)
        {
            var wasEmpty = _entries.Count == 0;
            if (stagedBlobs.Count > 0 && validEntries.Count > 0) Directory.CreateDirectory(_blobsDirectory);

            var newlyPinnedFromArchive = new List<ClipboardEntry>();
            var addedUnpinnedFromArchive = new List<ClipboardEntry>();

            foreach (var raw in validEntries)
            {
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

                    var created = raw with
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        TextBlobName = textBlob,
                        PayloadBlobName = payloadBlob
                    };
                    if (wasEmpty)
                    {
                        // 空库恢复保留备份原始顺序（含置顶与未置顶）。
                        _entries.Add(created);
                    }
                    else if (created.IsPinned)
                    {
                        newlyPinnedFromArchive.Add(created);
                    }
                    else
                    {
                        addedUnpinnedFromArchive.Add(created);
                    }
                    added++;
                }
            }

            if (wasEmpty)
            {
                PartitionPinnedInPlace();
            }
            else
            {
                // 合并时保留本地已有置顶顺序，新增置顶按备份顺序追加在后；未置顶按时间降序。
                var localPinned = _entries.Where(e => e.IsPinned).ToList();
                var unpinned = _entries.Where(e => !e.IsPinned).Concat(addedUnpinnedFromArchive)
                    .OrderByDescending(e => e.UpdatedAt)
                    .ToList();
                _entries.Clear();
                _entries.AddRange(localPinned);
                _entries.AddRange(newlyPinnedFromArchive);
                _entries.AddRange(unpinned);
            }

            var beforePrune = _entries.Count;
            PruneExpiredAndExcess(_time.GetUtcNow());
            pruned = Math.Max(0, beforePrune - _entries.Count);
            total = _entries.Count;
        }

        Save();
        return new(added, merged, total, corrupted, pruned);
    }

    private bool HasMissingRequiredBlob(ClipboardEntry entry)
    {
        if (entry.Kind is ClipboardEntryKind.Text or ClipboardEntryKind.Html)
        {
            if (entry.InlineText == null && !IsLocalBlobPresent(entry.TextBlobName))
                return true;
            if (entry.Kind == ClipboardEntryKind.Html && !IsLocalBlobPresent(entry.PayloadBlobName))
                return true;
            return false;
        }
        if (entry.Kind == ClipboardEntryKind.Image)
            return !IsLocalBlobPresent(entry.PayloadBlobName);
        if (entry.Kind == ClipboardEntryKind.Files)
            return entry.Files == null || entry.Files.Length == 0;
        return false;
    }

    private bool IsLocalBlobPresent(string? blobName)
    {
        if (!IsSafeBlobName(blobName)) return false;
        var path = Path.Combine(_blobsDirectory, blobName!);
        return File.Exists(path);
    }

    private static bool IsArchiveEntryHealthy(ClipboardEntry? entry, Dictionary<string, byte[]> stagedBlobs)
    {
        if (entry == null || !IsValidEntry(entry) || entry.Summary == null) return false;
        if (entry.Kind == ClipboardEntryKind.Image)
        {
            return IsSafeBlobName(entry.PayloadBlobName) &&
                   stagedBlobs.TryGetValue(entry.PayloadBlobName!, out var img) && img.Length > 0;
        }
        if (entry.Kind == ClipboardEntryKind.Files)
            return entry.Files is { Length: > 0 };
        if (entry.Kind is ClipboardEntryKind.Text or ClipboardEntryKind.Html)
        {
            if (entry.InlineText == null)
            {
                if (!IsSafeBlobName(entry.TextBlobName) || !stagedBlobs.ContainsKey(entry.TextBlobName!))
                    return false;
            }
            if (entry.Kind == ClipboardEntryKind.Html && entry.PayloadBlobName != null)
            {
                if (!IsSafeBlobName(entry.PayloadBlobName) ||
                    !stagedBlobs.TryGetValue(entry.PayloadBlobName, out var html) || html.Length == 0)
                    return false;
            }
            return true;
        }
        return false;
    }

    private static void VerifyArchiveFile(string archivePath, int expectedCount)
    {
        using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var indexEntry = zip.GetEntry("index.json") ?? throw new InvalidDataException("临时备份包缺少 index.json，已中止覆盖。");
        ClipboardIndexSnapshot? snapshot;
        using (var indexStream = indexEntry.Open())
            snapshot = JsonSerializer.Deserialize<ClipboardIndexSnapshot>(indexStream, JsonOptions);
        if (snapshot is not { Version: 1, Entries: not null } || snapshot.Entries.Length != expectedCount)
            throw new InvalidDataException("临时备份包校验失败：记录数不一致，已中止覆盖。");

        var missing = 0;
        foreach (var entry in snapshot.Entries)
        {
            if (entry.TextBlobName != null && zip.GetEntry("blobs/" + entry.TextBlobName) == null) missing++;
            else if (entry.PayloadBlobName != null && zip.GetEntry("blobs/" + entry.PayloadBlobName) == null) missing++;
        }
        if (missing > 0)
            throw new InvalidDataException($"临时备份包校验失败：缺少 {missing} 个正文或附件文件，已中止覆盖。");
    }

    private void AddBlobToZip(ZipArchive zip, string? blobName, HashSet<string> writtenBlobs)
    {
        if (!IsSafeBlobName(blobName) || !writtenBlobs.Add(blobName!)) return;
        var path = Path.Combine(_blobsDirectory, blobName!);
        if (!File.Exists(path))
            throw new InvalidDataException($"缺少正文或附件文件：{blobName}");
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

    private int GetLiteralRank(ClipboardEntry entry, string search, bool numericSearch, ref char[]? buffer,
        CancellationToken cancellationToken)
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

        // 每块保留查询长度减一的尾部，跨块的连续匹配仍与整串 Contains 一致。
        if (search.Length > ClipboardLimits.MaxTextBytes) return 0;
        buffer ??= ArrayPool<char>.Shared.Rent(Math.Max(16384, search.Length * 2));
        try
        {
            using var file = new FileStream(Path.Combine(_blobsDirectory, entry.TextBlobName!), FileMode.Open,
                FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.SequentialScan);
            using var reader = new StreamReader(file, Encoding.UTF8, true, 4096);
            var retained = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = reader.Read(buffer.AsSpan(retained));
                if (count == 0) return 0;
                var chunk = buffer.AsSpan(0, retained + count);
                if (chunk.Contains(search.AsSpan(), comparison)) return 1;
                retained = Math.Min(chunk.Length, search.Length - 1);
                chunk[^retained..].CopyTo(buffer);
            }
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    private int ScoreEntry(ClipboardEntry entry, PreparedQuery query, CancellationToken cancellationToken)
    {
        var preparedSummary = _preparedSummaries.GetValue(entry, static item => new(item.Summary));
        var summaryMatch = preparedSummary.Match(query, cancellationToken, extended: true);
        if (summaryMatch.Score > 0) return summaryMatch.Score;

        if (entry.InlineText != null && !string.Equals(entry.InlineText, entry.Summary, StringComparison.Ordinal))
        {
            var inlineScore = query.Score(entry.InlineText, cancellationToken);
            if (inlineScore > 0) return inlineScore;
        }

        if (entry.Files is { Length: > 0 })
        {
            var best = 0;
            foreach (var file in entry.Files)
            {
                var score = query.Score(file, cancellationToken);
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
            return true;
        }
    }

    private bool PruneExpiredAndExcess(DateTimeOffset now)
    {
        if (!_policyAvailable || _loadBlocked) return false;
        var cutoff = now.AddDays(-_retentionDays);
        var imageCutoff = _imageRetentionDays > 0 ? now.AddDays(-_imageRetentionDays) : cutoff;
        var changed = _entries.RemoveAll(entry =>
            !entry.IsPinned &&
            entry.UpdatedAt < (entry.Kind == ClipboardEntryKind.Image ? imageCutoff : cutoff)) > 0;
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
