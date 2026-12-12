using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QBox.Core.Matching;

namespace QBox.Core.Notes;

/// <summary>
/// 管理卡片流速记的本地持久化、检索筛选、图片去重附件与碎片合并。
/// 每张卡片同时落盘为标准 Markdown 文件与原子索引，兼顾秒级检索与零数据锁定。
/// </summary>
public sealed class NotesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private readonly string _directory;
    private readonly string _indexPath;
    private readonly string _cardsDirectory;
    private readonly string _assetsDirectory;
    private readonly List<NoteCard> _cards = [];
    private readonly ConditionalWeakTable<NoteCard, PreparedApplicationName> _preparedSearchText = new();
    private bool _loadBlocked;

    public NotesStore(string directory, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _indexPath = Path.Combine(_directory, "index.json");
        _cardsDirectory = Path.Combine(_directory, "cards");
        _assetsDirectory = Path.Combine(_directory, "assets");
        _time = timeProvider ?? TimeProvider.System;
    }

    public string DirectoryPath => _directory;
    public string CardsDirectoryPath => _cardsDirectory;
    public string AssetsDirectoryPath => _assetsDirectory;

    public int Count
    {
        get { lock (_gate) return _cards.Count; }
    }

    public void Load()
    {
        lock (_gate)
        {
            _loadBlocked = true;
            var loaded = ReadIndex(allowMissing: true);
            _cards.Clear();
            _preparedSearchText.Clear();
            _cards.AddRange(loaded);
            _loadBlocked = false;
            SortCardsLocked();
            if (loaded.Length > 0) CleanupOrphanAssetsLocked();
        }
    }

    /// <summary>
    /// 将图片字节按内容哈希去重写入 assets 目录，返回相对路径（例如 assets/ab12...png）。
    /// </summary>
    public string SaveAttachment(byte[] imageBytes, string extension = ".png")
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        if (imageBytes.Length == 0) throw new ArgumentException("附件内容不能为空", nameof(imageBytes));
        var normalizedExt = string.IsNullOrWhiteSpace(extension) ? ".png" : (extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant());
        var hash = Convert.ToHexString(SHA256.HashData(imageBytes)).ToLowerInvariant()[..24];
        var relative = Path.Combine("assets", hash + normalizedExt);
        var fullPath = ResolveAttachmentPath(relative);
        lock (_gate)
        {
            Directory.CreateDirectory(_assetsDirectory);
            if (!File.Exists(fullPath))
            {
                var temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(temp, imageBytes);
                    File.Move(temp, fullPath, overwrite: true);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
        }
        return relative.Replace('\\', '/');
    }

    public string ResolveAttachmentPath(string relativePath)
    {
        var safe = relativePath.Replace('/', Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(_directory, safe));
        var root = Path.GetFullPath(_directory) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("附件路径超出笔记目录范围");
        return full;
    }

    public string ResolveMarkdownPath(NoteCard card)
    {
        var datePrefix = card.CreatedAt.ToLocalTime().ToString("yyyyMMdd");
        return Path.Combine(_cardsDirectory, $"{datePrefix}-{card.Id}.md");
    }

    public NoteCard Create(string content, string? sourceTitle = null, IReadOnlyList<string>? attachments = null, bool isPinned = false)
    {
        var normalized = NoteMarkdownParser.NormalizeLineEndings(content ?? "").TrimEnd();
        var cleanAttachments = NormalizeAttachments(attachments);
        if (string.IsNullOrWhiteSpace(normalized) && cleanAttachments.Length == 0)
            throw new ArgumentException("卡片内容与附件不能同时为空", nameof(content));

        var now = _time.GetUtcNow();
        var id = Guid.NewGuid().ToString("N")[..12];
        var card = BuildCard(id, normalized, cleanAttachments, string.IsNullOrWhiteSpace(sourceTitle) ? "手动速记" : sourceTitle.Trim(), isPinned, false, now, now);

        lock (_gate)
        {
            _cards.Insert(0, card);
            SortCardsLocked();
            WriteMarkdownLocked(card);
            SaveIndexLocked();
        }
        return card;
    }

    public NoteCard? Update(string id, string content, IReadOnlyList<string>? attachments = null)
    {
        var normalized = NoteMarkdownParser.NormalizeLineEndings(content ?? "").TrimEnd();
        lock (_gate)
        {
            var index = _cards.FindIndex(item => item.Id == id);
            if (index < 0) return null;
            var existing = _cards[index];
            var nextAttachments = attachments == null ? existing.Attachments : NormalizeAttachments(attachments);
            if (string.IsNullOrWhiteSpace(normalized) && nextAttachments.Length == 0)
                throw new ArgumentException("卡片内容与附件不能同时为空", nameof(content));

            var updated = BuildCard(
                existing.Id,
                normalized,
                nextAttachments,
                existing.SourceTitle,
                existing.IsPinned,
                existing.IsArchived,
                existing.CreatedAt,
                _time.GetUtcNow());

            _cards[index] = updated;
            SortCardsLocked();
            WriteMarkdownLocked(updated);
            SaveIndexLocked();
            if (attachments != null) CleanupOrphanAssetsLocked();
            return updated;
        }
    }

    public NoteCard? ToggleTodo(string id, int lineIndex)
    {
        lock (_gate)
        {
            var index = _cards.FindIndex(item => item.Id == id);
            if (index < 0) return null;
            var existing = _cards[index];
            var nextContent = NoteMarkdownParser.ToggleTodoAtLine(existing.Content, lineIndex);
            if (string.Equals(nextContent, existing.Content, StringComparison.Ordinal)) return existing;

            var updated = BuildCard(
                existing.Id,
                nextContent,
                existing.Attachments,
                existing.SourceTitle,
                existing.IsPinned,
                existing.IsArchived,
                existing.CreatedAt,
                _time.GetUtcNow());
            _cards[index] = updated;
            SortCardsLocked();
            WriteMarkdownLocked(updated);
            SaveIndexLocked();
            return updated;
        }
    }

    public NoteCard? TogglePin(string id)
    {
        lock (_gate)
        {
            var index = _cards.FindIndex(item => item.Id == id);
            if (index < 0) return null;
            var existing = _cards[index];
            var updated = existing with { IsPinned = !existing.IsPinned, UpdatedAt = _time.GetUtcNow() };
            _cards[index] = updated;
            SortCardsLocked();
            WriteMarkdownLocked(updated);
            SaveIndexLocked();
            return updated;
        }
    }

    public NoteCard? ToggleArchive(string id)
    {
        lock (_gate)
        {
            var index = _cards.FindIndex(item => item.Id == id);
            if (index < 0) return null;
            var existing = _cards[index];
            var nextArchived = !existing.IsArchived;
            var updated = existing with
            {
                IsArchived = nextArchived,
                // 归档后自动取消置顶，避免归档卡片占领置顶位。
                IsPinned = nextArchived ? false : existing.IsPinned,
                UpdatedAt = _time.GetUtcNow()
            };
            _cards[index] = updated;
            SortCardsLocked();
            WriteMarkdownLocked(updated);
            SaveIndexLocked();
            return updated;
        }
    }

    public bool Delete(string id)
    {
        lock (_gate)
        {
            var index = _cards.FindIndex(item => item.Id == id);
            if (index < 0) return false;
            var removed = _cards[index];
            _cards.RemoveAt(index);
            var mdPath = ResolveMarkdownPath(removed);
            if (File.Exists(mdPath)) File.Delete(mdPath);
            SaveIndexLocked();
            CleanupOrphanAssetsLocked();
            return true;
        }
    }

    /// <summary>
    /// 将多张碎片卡片按创建时间正序合并为一张新卡片，可选自动归档原卡片。
    /// </summary>
    public NoteCard MergeCards(IReadOnlyList<string> cardIds, bool archiveOriginals = true)
    {
        ArgumentNullException.ThrowIfNull(cardIds);
        lock (_gate)
        {
            var idSet = cardIds.Where(x => !string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.Ordinal);
            var picked = _cards
                .Where(c => idSet.Contains(c.Id))
                .OrderBy(c => c.CreatedAt)
                .ToArray();
            if (picked.Length < 2)
                throw new InvalidOperationException("至少需要选择 2 张卡片才能合并");

            var mergedBody = string.Join("\n\n---\n\n", picked.Select(c => c.Content).Where(s => !string.IsNullOrWhiteSpace(s)));
            var mergedAttachments = picked.SelectMany(c => c.Attachments).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var now = _time.GetUtcNow();
            var merged = BuildCard(
                Guid.NewGuid().ToString("N")[..12],
                mergedBody,
                mergedAttachments,
                $"合并自 {picked.Length} 张卡片",
                isPinned: picked.Any(c => c.IsPinned),
                isArchived: false,
                createdAt: now,
                updatedAt: now);

            if (archiveOriginals)
            {
                for (var i = 0; i < _cards.Count; i++)
                {
                    if (!idSet.Contains(_cards[i].Id)) continue;
                    var archived = _cards[i] with { IsArchived = true, IsPinned = false, UpdatedAt = now };
                    _cards[i] = archived;
                    WriteMarkdownLocked(archived);
                }
            }

            _cards.Insert(0, merged);
            SortCardsLocked();
            WriteMarkdownLocked(merged);
            SaveIndexLocked();
            return merged;
        }
    }

    public NoteCard? GetById(string id)
    {
        lock (_gate) return _cards.FirstOrDefault(item => item.Id == id);
    }

    public NoteCard[] Query(NoteQuery? query = null, CancellationToken cancellationToken = default)
    {
        query ??= new NoteQuery();
        NoteCard[] snapshot;
        lock (_gate) snapshot = [.. _cards];

        IEnumerable<NoteCard> filtered = snapshot.Where(card => MatchesFilter(card, query.Filter, query.Tag));
        var text = query.Text?.Trim();
        if (string.IsNullOrEmpty(text))
            return [.. filtered];

        var matcher = new FuzzyMatcher();
        var preparedQuery = matcher.Prepare(text);
        var scored = new List<(NoteCard Card, int Score, int Order)>();
        var order = 0;
        foreach (var card in filtered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var score = ScoreCard(card, text, preparedQuery, cancellationToken);
            if (score > 0) scored.Add((card, score, order));
            order++;
        }

        return [.. scored
            .OrderByDescending(item => item.Card.IsPinned)
            .ThenByDescending(item => item.Score)
            .ThenBy(item => item.Order)
            .Select(item => item.Card)];
    }

    public NoteStats GetStats()
    {
        lock (_gate)
        {
            int all = 0, inbox = 0, pinned = 0, todo = 0, image = 0, code = 0, archived = 0;
            foreach (var card in _cards)
            {
                if (card.IsArchived)
                {
                    archived++;
                    continue;
                }
                all++;
                if (card.Tags.Length == 0) inbox++;
                if (card.IsPinned) pinned++;
                if (card.HasUnfinishedTodo) todo++;
                if (card.HasImage) image++;
                if (card.HasCodeBlock) code++;
            }
            return new NoteStats(all, inbox, pinned, todo, image, code, archived);
        }
    }

    public NoteTagCount[] GetTagCounts()
    {
        lock (_gate)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var displayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var card in _cards)
            {
                if (card.IsArchived) continue;
                foreach (var tag in card.Tags)
                {
                    counts[tag] = counts.TryGetValue(tag, out var count) ? count + 1 : 1;
                    displayNames.TryAdd(tag, tag);
                }
            }
            return [.. counts
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => displayNames[pair.Key], StringComparer.OrdinalIgnoreCase)
                .Select(pair => new NoteTagCount(displayNames[pair.Key], pair.Value))];
        }
    }

    private int ScoreCard(NoteCard card, string rawQuery, PreparedQuery preparedQuery, CancellationToken cancellationToken)
    {
        // 支持带 # 前缀直接搜标签，或用中文/拼音混合匹配正文与来源。
        if (rawQuery.StartsWith('#') && rawQuery.Length > 1)
        {
            var tagQuery = rawQuery[1..];
            return card.Tags.Any(t => t.Contains(tagQuery, StringComparison.OrdinalIgnoreCase)) ? 1000 : 0;
        }

        if (card.Content.Contains(rawQuery, StringComparison.OrdinalIgnoreCase)) return 800;
        if (card.Tags.Any(t => t.Contains(rawQuery, StringComparison.OrdinalIgnoreCase))) return 700;
        if (card.SourceTitle.Contains(rawQuery, StringComparison.OrdinalIgnoreCase)) return 500;

        var preparedName = _preparedSearchText.GetValue(card, static item =>
        {
            var combined = $"{string.Join(' ', item.Tags)} {item.SourceTitle} {item.Content}";
            return new PreparedApplicationName(combined.Length > 400 ? combined[..400] : combined);
        });
        return preparedName.Match(preparedQuery, cancellationToken, extended: true).Score;
    }

    private static bool MatchesFilter(NoteCard card, NoteFilterKind filter, string? tag)
    {
        if (!string.IsNullOrWhiteSpace(tag))
        {
            if (card.IsArchived) return false;
            return card.Tags.Any(item => string.Equals(item, tag, StringComparison.OrdinalIgnoreCase));
        }

        return filter switch
        {
            NoteFilterKind.Archived => card.IsArchived,
            NoteFilterKind.Inbox => !card.IsArchived && card.Tags.Length == 0,
            NoteFilterKind.Pinned => !card.IsArchived && card.IsPinned,
            NoteFilterKind.Todo => !card.IsArchived && card.HasUnfinishedTodo,
            NoteFilterKind.Image => !card.IsArchived && card.HasImage,
            NoteFilterKind.Code => !card.IsArchived && card.HasCodeBlock,
            _ => !card.IsArchived
        };
    }

    private static NoteCard BuildCard(
        string id,
        string content,
        string[] attachments,
        string sourceTitle,
        bool isPinned,
        bool isArchived,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt)
    {
        var tags = NoteMarkdownParser.ExtractTags(content);
        var (hasTodo, hasUnfinishedTodo, hasCodeBlock) = NoteMarkdownParser.AnalyzeFeatures(content);
        return new NoteCard(
            id,
            content,
            tags,
            attachments,
            sourceTitle,
            isPinned,
            isArchived,
            createdAt,
            updatedAt,
            hasTodo,
            hasUnfinishedTodo,
            hasCodeBlock);
    }

    private static string[] NormalizeAttachments(IReadOnlyList<string>? attachments)
    {
        if (attachments == null || attachments.Count == 0) return [];
        return [.. attachments
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim().Replace('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private void SortCardsLocked()
    {
        _cards.Sort(static (left, right) =>
        {
            var pinOrder = right.IsPinned.CompareTo(left.IsPinned);
            if (pinOrder != 0) return pinOrder;
            var updatedOrder = right.UpdatedAt.CompareTo(left.UpdatedAt);
            return updatedOrder != 0 ? updatedOrder : right.CreatedAt.CompareTo(left.CreatedAt);
        });
    }

    private NoteCard[] ReadIndex(bool allowMissing)
    {
        try
        {
            var snapshot = JsonSerializer.Deserialize<NotesIndexSnapshot>(File.ReadAllBytes(_indexPath), JsonOptions);
            if (snapshot is not { Version: 1, Cards: not null } ||
                snapshot.Cards.Any(card => card == null || string.IsNullOrWhiteSpace(card.Id) || card.Content == null || card.Tags == null || card.Attachments == null))
                throw new InvalidDataException("速记索引格式无效，已保留原文件。");
            return snapshot.Cards;
        }
        catch (Exception error) when (allowMissing && error is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
    }

    private void WriteMarkdownLocked(NoteCard card)
    {
        Directory.CreateDirectory(_cardsDirectory);
        var path = ResolveMarkdownPath(card);
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"id: {card.Id}");
        sb.AppendLine($"created: {card.CreatedAt:O}");
        sb.AppendLine($"updated: {card.UpdatedAt:O}");
        sb.AppendLine($"pinned: {(card.IsPinned ? "true" : "false")}");
        sb.AppendLine($"archived: {(card.IsArchived ? "true" : "false")}");
        sb.AppendLine($"source: {card.SourceTitle.Replace('\n', ' ')}");
        if (card.Tags.Length > 0)
            sb.AppendLine($"tags: [{string.Join(", ", card.Tags)}]");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(card.Content);
        if (card.Attachments.Length > 0)
        {
            sb.AppendLine();
            foreach (var attachment in card.Attachments)
                sb.AppendLine($"![](../{attachment})");
        }

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void SaveIndexLocked()
    {
        if (_loadBlocked)
        {
            // 读取异常期间禁止覆盖原有 index.json，直到重新读到完整索引后再合并保存。
            var original = ReadIndex(allowMissing: false);
            var existingIds = _cards.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var item in original)
                if (!existingIds.Contains(item.Id)) _cards.Add(item);
            _loadBlocked = false;
            SortCardsLocked();
        }

        Directory.CreateDirectory(_directory);
        var snapshot = new NotesIndexSnapshot(1, [.. _cards]);
        var temp = _indexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions));
            File.Move(temp, _indexPath, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void CleanupOrphanAssetsLocked()
    {
        if (_loadBlocked || !Directory.Exists(_assetsDirectory)) return;
        var referenced = _cards
            .SelectMany(card => card.Attachments)
            .Select(ResolveAttachmentPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var file in Directory.EnumerateFiles(_assetsDirectory))
        {
            if (referenced.Contains(file)) continue;
            try { File.Delete(file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
