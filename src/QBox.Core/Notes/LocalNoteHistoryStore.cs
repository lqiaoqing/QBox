using System.Text.Json;

namespace QBox.Core.Notes;

/// <summary>
/// 离线本地速记修订记录；草稿不进入修订历史，仅记录已保存且内容/附件实际变更的版本。
/// </summary>
public sealed record NoteLocalRevision(
    string RevisionId,
    string CardId,
    string Content,
    string[] Attachments,
    DateTimeOffset RecordedAtUtc,
    string Summary);

public sealed record NoteRevisionDiff(int AddedLines, int RemovedLines, string Summary);

public enum LocalHistoryDeleteStatus
{
    Deleted = 0,
    PendingCleanup = 1,
    Failed = 2
}

/// <summary>
/// 按卡保存离线本地修订历史（{notesDirectory}/local-history/{cardId}.json），支持对比与恢复为新卡。
/// </summary>
public sealed class LocalNoteHistoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _directory;
    private readonly Lock _gate = new();

    public LocalNoteHistoryStore(string notesDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(notesDirectory);
        _directory = Path.Combine(Path.GetFullPath(notesDirectory), "local-history");
    }

    public string HistoryDirectory => _directory;

    public bool RecordIfChanged(NoteCard card, DateTimeOffset? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (string.IsNullOrWhiteSpace(card.Id)) return false;

        lock (_gate)
        {
            var list = ReadList(card.Id);
            var normalizedAtt = (card.Attachments ?? [])
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Select(a => a.Trim().Replace('\\', '/'))
                .ToArray();

            if (list.Count > 0)
            {
                var latest = list[0];
                if (string.Equals(latest.Content, card.Content, StringComparison.Ordinal) &&
                    latest.Attachments.SequenceEqual(normalizedAtt, StringComparer.OrdinalIgnoreCase))
                {
                    // 内容与附件均未变化时不生成重复版本。
                    return false;
                }
            }

            var summary = BuildSummary(card.Content, normalizedAtt.Length);
            var rev = new NoteLocalRevision(
                RevisionId: Guid.NewGuid().ToString("N")[..12],
                CardId: card.Id,
                Content: card.Content,
                Attachments: normalizedAtt,
                RecordedAtUtc: nowUtc ?? DateTimeOffset.UtcNow,
                Summary: summary);
            list.Insert(0, rev);
            if (list.Count > 50) list.RemoveRange(50, list.Count - 50);
            WriteList(card.Id, list);
            return true;
        }
    }

    public bool IsPendingPurge(string cardId)
    {
        if (string.IsNullOrWhiteSpace(cardId)) return false;
        lock (_gate) return ReadPendingPurges().Contains(cardId);
    }

    public IReadOnlyList<NoteLocalRevision> GetRevisions(string cardId)
    {
        if (string.IsNullOrWhiteSpace(cardId)) return [];
        lock (_gate)
        {
            // 已提交永久删除并登记待清理的卡片，禁止再通过旧 ID 读回历史正文。
            if (ReadPendingPurges().Contains(cardId)) return [];
            return ReadList(cardId);
        }
    }

    public HashSet<string> GetAllReferencedAttachments()
    {
        _ = TryGetAllReferencedAttachments(out var result);
        return result;
    }

    /// <summary>
    /// 读取全部本地修订引用的附件（含 Attachments 与正文行内图）；任一修订文件读取或解析失败时返回 false，
    /// 供孤儿清理保守跳过删除。
    /// </summary>
    public bool TryGetAllReferencedAttachments(out HashSet<string> result)
    {
        result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            if (!Directory.Exists(_directory)) return true;
            try
            {
                foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
                {
                    if (Path.GetFileName(file).Equals(".pending-purge.json", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var items = JsonSerializer.Deserialize<List<NoteLocalRevision>>(File.ReadAllBytes(file), JsonOptions);
                    if (items == null) return false;
                    foreach (var rev in items)
                    {
                        if (rev.Attachments != null)
                        {
                            foreach (var att in rev.Attachments)
                                if (!string.IsNullOrWhiteSpace(att)) result.Add(att.Trim().Replace('\\', '/'));
                        }
                        if (!string.IsNullOrEmpty(rev.Content))
                        {
                            foreach (var inline in NoteMarkdownParser.ExtractInlineImagePaths(rev.Content))
                                if (!string.IsNullOrWhiteSpace(inline)) result.Add(inline.Trim().Replace('\\', '/'));
                        }
                    }
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return false;
            }
        }
    }

    public static NoteRevisionDiff Compare(NoteLocalRevision older, NoteLocalRevision newer)
    {
        ArgumentNullException.ThrowIfNull(older);
        ArgumentNullException.ThrowIfNull(newer);
        var oldLines = (older.Content ?? "").Replace("\r\n", "\n").Split('\n');
        var newLines = (newer.Content ?? "").Replace("\r\n", "\n").Split('\n');
        var oldSet = new HashSet<string>(oldLines, StringComparer.Ordinal);
        var newSet = new HashSet<string>(newLines, StringComparer.Ordinal);
        var added = newLines.Count(line => !oldSet.Contains(line));
        var removed = oldLines.Count(line => !newSet.Contains(line));
        return new(added, removed, $"+{added} 行 / -{removed} 行");
    }

    /// <summary>
    /// 永久删除指定卡片的本地历史文件；若文件被占用导致删除失败，则登记到待清理队列供下次启动重试。
    /// 返回状态明确区分「已删除」「已登记待清理」「连待办都写入失败」。
    /// </summary>
    public LocalHistoryDeleteStatus DeleteCardHistoryWithStatus(string cardId, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(cardId)) return LocalHistoryDeleteStatus.Deleted;
        lock (_gate)
        {
            var path = PathFor(cardId);
            if (!File.Exists(path))
            {
                RemovePendingPurge(cardId);
                return LocalHistoryDeleteStatus.Deleted;
            }
            try
            {
                File.Delete(path);
                RemovePendingPurge(cardId);
                return LocalHistoryDeleteStatus.Deleted;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex.Message;
                try
                {
                    AddPendingPurge(cardId);
                    return LocalHistoryDeleteStatus.PendingCleanup;
                }
                catch (Exception pendingEx) when (pendingEx is IOException or UnauthorizedAccessException)
                {
                    error = $"{ex.Message}; 待清理队列写入失败: {pendingEx.Message}";
                    return LocalHistoryDeleteStatus.Failed;
                }
            }
        }
    }

    public bool TryDeleteCardHistory(string cardId, out string? error) =>
        DeleteCardHistoryWithStatus(cardId, out error) == LocalHistoryDeleteStatus.Deleted;

    /// <summary>
    /// 重试上次因文件占用而未完成的本地历史清理，返回本次成功清理的数量。
    /// </summary>
    public int RetryPendingPurges()
    {
        lock (_gate)
        {
            var pending = ReadPendingPurges();
            if (pending.Count == 0) return 0;
            var remaining = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var purged = 0;
            foreach (var id in pending)
            {
                var path = PathFor(id);
                if (!File.Exists(path))
                {
                    purged++;
                    continue;
                }
                try
                {
                    File.Delete(path);
                    purged++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    remaining.Add(id);
                }
            }
            WritePendingPurges(remaining);
            return purged;
        }
    }

    private string PendingPurgePath => Path.Combine(_directory, ".pending-purge.json");

    private HashSet<string> ReadPendingPurges()
    {
        if (!File.Exists(PendingPurgePath)) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var list = JsonSerializer.Deserialize<string[]>(File.ReadAllBytes(PendingPurgePath), JsonOptions) ?? [];
            return new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void AddPendingPurge(string cardId)
    {
        var pending = ReadPendingPurges();
        if (pending.Add(cardId)) WritePendingPurges(pending);
    }

    private void RemovePendingPurge(string cardId)
    {
        var pending = ReadPendingPurges();
        if (pending.Remove(cardId)) WritePendingPurges(pending);
    }

    private void WritePendingPurges(HashSet<string> ids)
    {
        if (ids.Count == 0)
        {
            if (File.Exists(PendingPurgePath))
            {
                try { File.Delete(PendingPurgePath); } catch (IOException) { }
            }
            return;
        }
        Directory.CreateDirectory(_directory);
        var temp = PendingPurgePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(ids.Order(StringComparer.OrdinalIgnoreCase).ToArray(), JsonOptions));
            File.Move(temp, PendingPurgePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) try { File.Delete(temp); } catch (IOException) { }
        }
    }

    private string PathFor(string cardId)
    {
        var safe = Path.GetFileName(cardId);
        return Path.Combine(_directory, safe + ".json");
    }

    private List<NoteLocalRevision> ReadList(string cardId)
    {
        var path = PathFor(cardId);
        if (!File.Exists(path)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<NoteLocalRevision>>(File.ReadAllBytes(path), JsonOptions) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private void WriteList(string cardId, List<NoteLocalRevision> items)
    {
        Directory.CreateDirectory(_directory);
        var target = PathFor(cardId);
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(items, JsonOptions));
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch (IOException) { }
            }
        }
    }

    private static string BuildSummary(string content, int attachmentCount)
    {
        var text = (content ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        var snippet = text.Length > 48 ? text[..48] + "…" : text;
        if (attachmentCount > 0)
            return string.IsNullOrEmpty(snippet) ? $"[{attachmentCount} 个附件]" : $"{snippet} [{attachmentCount} 个附件]";
        return string.IsNullOrEmpty(snippet) ? "（空正文）" : snippet;
    }
}
