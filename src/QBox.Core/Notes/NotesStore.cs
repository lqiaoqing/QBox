using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QBox.Core.Matching;

namespace QBox.Core.Notes;

/// <summary>
/// 管理卡片流速记的本地持久化、检索排序、回收站软删除、图片去重附件与碎片合并。
/// </summary>
/// <summary>
/// 永久删除与清空回收站的结果汇总：Completed + PendingCleanup + FailedOrChanged 恒等于 RequestedCount。
/// </summary>
public sealed record NotePermanentDeleteResult(
    int RequestedCount,
    int CompletedCount,
    int PendingCleanupCount,
    int FailedOrChangedCount,
    string? Detail = null);

public sealed class NotesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private readonly string _directory;
    private readonly string _indexPath;
    private readonly string _draftPath;
    private readonly string _cardsDirectory;
    private readonly string _assetsDirectory;
    private readonly List<NoteCard> _cards = [];
    private readonly HashSet<string> _pinnedTags = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConditionalWeakTable<NoteCard, PreparedApplicationName> _preparedSearchText = new();
    private NoteDraft _draft = NoteDraft.Empty;
    private bool _loadBlocked;

    public NotesStore(string directory, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _indexPath = Path.Combine(_directory, "index.json");
        _draftPath = Path.Combine(_directory, "draft.json");
        _cardsDirectory = Path.Combine(_directory, "cards");
        _assetsDirectory = Path.Combine(_directory, "assets");
        _time = timeProvider ?? TimeProvider.System;
    }

    public string DirectoryPath => _directory;
    public string CardsDirectoryPath => _cardsDirectory;
    public string AssetsDirectoryPath => _assetsDirectory;

    /// <summary>启用同步保护时禁止基于当前引用的孤儿附件清理，保护历史/冲突/队列/草稿资源。</summary>
    public bool SyncProtectionEnabled { get; set; }

    public int Count
    {
        get { lock (_gate) return _cards.Count; }
    }

    /// <summary>
    /// 在执行 Load 或任何清理之前做只读健康盘点，避免把缺索引或损坏库误判为空库。
    /// </summary>
    public Sync.StoreHealthReport InspectHealth()
    {
        var issues = new List<string>();
        bool hasMissingIndexWithData = false, hasCorruptJson = false, hasDuplicateIds = false, hasMissingAssets = false;
        int cardCount = 0, assetCount = 0;
        long totalAssetBytes = 0;

        var hasCardsDir = Directory.Exists(_cardsDirectory) && Directory.EnumerateFiles(_cardsDirectory, "*.md").Any();
        var hasAssetsDir = Directory.Exists(_assetsDirectory) && Directory.EnumerateFiles(_assetsDirectory).Any();
        var syncDir = Path.Combine(_directory, Sync.SyncProtocolConstants.LocalSyncFolderName);
        // 仅当存在同步绑定/状态或事务日志时才视作已有同步记录（忽略空机只读预览写入的 budget.json）。
        var hasSyncDir = File.Exists(Path.Combine(syncDir, "state.json")) ||
                         File.Exists(Path.Combine(syncDir, Sync.SyncProtocolConstants.JournalFileName));
        var indexExists = File.Exists(_indexPath);

        if (hasAssetsDir)
        {
            foreach (var file in Directory.EnumerateFiles(_assetsDirectory))
            {
                assetCount++;
                try { totalAssetBytes += new FileInfo(file).Length; } catch { }
            }
        }

        if (!indexExists)
        {
            if (hasCardsDir || hasAssetsDir || hasSyncDir)
            {
                hasMissingIndexWithData = true;
                issues.Add("检测到 cards/assets 或同步记录存在，但 index.json 缺失；已阻止当作空库加载与自动清理");
            }
            return new Sync.StoreHealthReport(
                IsHealthy: !hasMissingIndexWithData,
                IsEmpty: !hasCardsDir && !hasAssetsDir && !hasSyncDir,
                HasMissingIndexWithData: hasMissingIndexWithData,
                HasCorruptJson: false,
                HasDuplicateIds: false,
                HasMissingAssets: false,
                HasExternalMarkdownDrift: false,
                Issues: [.. issues],
                CardCount: 0,
                AssetCount: assetCount,
                TotalAssetBytes: totalAssetBytes);
        }

        try
        {
            var snapshot = JsonSerializer.Deserialize<NotesIndexSnapshot>(File.ReadAllBytes(_indexPath), JsonOptions);
            if (snapshot is not { Version: 1, Cards: not null } ||
                snapshot.Cards.Any(card => card == null || string.IsNullOrWhiteSpace(card.Id) || card.Content == null || card.Tags == null || card.Attachments == null))
            {
                hasCorruptJson = true;
                issues.Add("index.json 结构无效，已保留原文件并阻止写入");
            }
            else
            {
                cardCount = snapshot.Cards.Length;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var card in snapshot.Cards)
                {
                    if (!seen.Add(card.Id))
                    {
                        hasDuplicateIds = true;
                        issues.Add($"发现重复卡片 ID：{card.Id}");
                    }
                    foreach (var rel in card.Attachments.Concat(NoteMarkdownParser.ExtractInlineImagePaths(card.Content)))
                    {
                        try
                        {
                            var full = ResolveAttachmentPath(rel);
                            if (!File.Exists(full)) hasMissingAssets = true;
                        }
                        catch { hasMissingAssets = true; }
                    }
                }
                if (hasMissingAssets)
                    issues.Add("部分卡片引用的图片附件缺失，已保留原记录并禁止自动清理");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            hasCorruptJson = true;
            issues.Add($"index.json 无法解析：{error.Message}");
        }

        return new Sync.StoreHealthReport(
            IsHealthy: !hasMissingIndexWithData && !hasCorruptJson && !hasDuplicateIds && !hasMissingAssets,
            IsEmpty: cardCount == 0 && assetCount == 0 && !hasCardsDir,
            HasMissingIndexWithData: hasMissingIndexWithData,
            HasCorruptJson: hasCorruptJson,
            HasDuplicateIds: hasDuplicateIds,
            HasMissingAssets: hasMissingAssets,
            HasExternalMarkdownDrift: false,
            Issues: [.. issues],
            CardCount: cardCount,
            AssetCount: assetCount,
            TotalAssetBytes: totalAssetBytes);
    }

    public void Load()
    {
        lock (_gate)
        {
            _loadBlocked = true;
            // 启动加载前先执行只读盘点：缺索引但有数据文件或重复 ID 时绝不当成空库或执行清理。
            var health = InspectHealth();
            if (health.HasMissingIndexWithData)
                throw new InvalidDataException("检测到速记数据或同步记录但缺少 index.json，已保留全部原件并停止自动清理。");
            if (health.HasDuplicateIds)
                throw new InvalidDataException("检测到重复卡片 ID，已保留原文件并阻止覆盖写入。");

            var (loaded, pinnedTags) = ReadIndex(allowMissing: true);
            _cards.Clear();
            _pinnedTags.Clear();
            _preparedSearchText.Clear();
            _cards.AddRange(loaded);
            foreach (var tag in pinnedTags)
                if (!string.IsNullOrWhiteSpace(tag)) _pinnedTags.Add(tag.Trim());
            _loadBlocked = false;
            _draft = ReadDraftLocked();
            SortCardsLocked();
            // B3 修复：只要目录存在同步状态文件，即使上层尚未构建 SyncCoordinator 也必须禁用孤儿清理以保护历史图片！
            var hasSyncState = File.Exists(Path.Combine(_directory, Sync.SyncProtocolConstants.LocalSyncFolderName, "state.json")) ||
                               File.Exists(Path.Combine(_directory, Sync.SyncProtocolConstants.LocalSyncFolderName, Sync.SyncProtocolConstants.JournalFileName));
            if (hasSyncState) SyncProtectionEnabled = true;
            if (!_loadBlocked && !SyncProtectionEnabled)
            {
                // 即使删除的是库中最后一张卡（loaded.Length == 0），重启仍必须重试待清理的本地历史队列。
                var purgedPending = new LocalNoteHistoryStore(_directory).RetryPendingPurges();
                if ((loaded.Length > 0 || purgedPending > 0) && !health.HasMissingAssets)
                    CleanupOrphanAssetsLocked();
            }
        }
    }

    /// <summary>供备份校验器在隔离目录只读试读，不触发任何清理或写入。</summary>
    internal void LoadReadOnlyForVerification()
    {
        lock (_gate)
        {
            var (loaded, pinnedTags) = ReadIndex(allowMissing: false);
            _cards.Clear();
            _pinnedTags.Clear();
            _cards.AddRange(loaded);
            foreach (var tag in pinnedTags)
                if (!string.IsNullOrWhiteSpace(tag)) _pinnedTags.Add(tag.Trim());
        }
    }

    public NoteDraft LoadDraft()
    {
        lock (_gate) return _draft;
    }

    public void SaveDraft(NoteDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var clean = new NoteDraft(draft.Text ?? "", NormalizeAttachments(draft.Attachments));
        lock (_gate)
        {
            _draft = clean;
            Directory.CreateDirectory(_directory);
            var temp = _draftPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(clean, JsonOptions));
                File.Move(temp, _draftPath, overwrite: true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    private NoteDraft ReadDraftLocked()
    {
        try
        {
            if (!File.Exists(_draftPath)) return NoteDraft.Empty;
            var loaded = JsonSerializer.Deserialize<NoteDraft>(File.ReadAllBytes(_draftPath), JsonOptions);
            return loaded == null ? NoteDraft.Empty : new NoteDraft(loaded.Text ?? "", NormalizeAttachments(loaded.Attachments));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return NoteDraft.Empty;
        }
    }

    public string SaveAttachment(byte[] imageBytes, string extension = ".png")
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        if (imageBytes.Length == 0) throw new ArgumentException("附件内容不能为空", nameof(imageBytes));
        var normalizedExt = string.IsNullOrWhiteSpace(extension) ? ".png" : (extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant());
        var fullSha = Convert.ToHexString(SHA256.HashData(imageBytes)).ToLowerInvariant();
        var hash = fullSha[..24];
        var relative = Path.Combine("assets", hash + normalizedExt);
        var fullPath = ResolveAttachmentPath(relative);
        lock (_gate)
        {
            Directory.CreateDirectory(_assetsDirectory);
            if (File.Exists(fullPath))
            {
                // 前 24 位碰撞但字节不同时绝不覆盖已有文件，自动改用完整 64 位 SHA-256 命名。
                var existingBytes = File.ReadAllBytes(fullPath);
                if (!existingBytes.AsSpan().SequenceEqual(imageBytes))
                {
                    relative = Path.Combine("assets", fullSha + normalizedExt);
                    fullPath = ResolveAttachmentPath(relative);
                }
            }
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

    /// <summary>判断目标路径是否为任一卡片的内部存储文件，导出时禁止覆盖原始卡片。</summary>
    public bool IsCardStoragePath(string path)
    {
        var full = Path.GetFullPath(path);
        lock (_gate)
            return _cards.Any(card => string.Equals(Path.GetFullPath(ResolveMarkdownPath(card)), full, StringComparison.OrdinalIgnoreCase));
    }

    public NoteCard Create(string content, string? sourceTitle = null, IReadOnlyList<string>? attachments = null, bool isPinned = false)
    {
        var normalized = NoteMarkdownParser.NormalizeLineEndings(content ?? "").TrimEnd();
        var cleanAttachments = NormalizeAttachments(attachments);
        if (string.IsNullOrWhiteSpace(normalized) && cleanAttachments.Length == 0)
            throw new ArgumentException("卡片内容与附件不能同时为空", nameof(content));

        var now = _time.GetUtcNow();
        var id = Guid.NewGuid().ToString("N")[..12];
        var card = BuildCard(id, normalized, cleanAttachments, string.IsNullOrWhiteSpace(sourceTitle) ? "手动速记" : sourceTitle.Trim(), isPinned, false, false, null, now, now);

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
                existing.IsDeleted,
                existing.DeletedAt,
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
                existing.IsDeleted,
                existing.DeletedAt,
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
            if (existing.IsDeleted) return existing;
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
            if (existing.IsDeleted) return existing;
            var nextArchived = !existing.IsArchived;
            var updated = existing with
            {
                IsArchived = nextArchived,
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

    /// <summary>
    /// 软删除卡片至回收站，保留 .md 与图片附件以便随时恢复。
    /// </summary>
    public NoteCard? MoveToTrash(string id)
    {
        lock (_gate)
        {
            var index = _cards.FindIndex(item => item.Id == id);
            if (index < 0) return null;
            var existing = _cards[index];
            if (existing.IsDeleted) return existing;
            var now = _time.GetUtcNow();
            var trashed = existing with { IsDeleted = true, IsPinned = false, DeletedAt = now, UpdatedAt = now };
            _cards[index] = trashed;
            SortCardsLocked();
            WriteMarkdownLocked(trashed);
            SaveIndexLocked();
            return trashed;
        }
    }

    public int MoveManyToTrash(IReadOnlyList<string> cardIds)
    {
        ArgumentNullException.ThrowIfNull(cardIds);
        var idSet = cardIds.Where(x => !string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.Ordinal);
        if (idSet.Count == 0) return 0;
        var moved = 0;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            for (var i = 0; i < _cards.Count; i++)
            {
                if (!idSet.Contains(_cards[i].Id) || _cards[i].IsDeleted) continue;
                var trashed = _cards[i] with { IsDeleted = true, IsPinned = false, DeletedAt = now, UpdatedAt = now };
                _cards[i] = trashed;
                WriteMarkdownLocked(trashed);
                moved++;
            }
            if (moved > 0)
            {
                SortCardsLocked();
                SaveIndexLocked();
            }
        }
        return moved;
    }

    /// <summary>
    /// 从回收站恢复卡片到常规视图。
    /// </summary>
    public NoteCard? RestoreFromTrash(string id)
    {
        lock (_gate)
        {
            var index = _cards.FindIndex(item => item.Id == id);
            if (index < 0) return null;
            var existing = _cards[index];
            if (!existing.IsDeleted) return existing;
            var restored = existing with { IsDeleted = false, DeletedAt = null, UpdatedAt = _time.GetUtcNow() };
            _cards[index] = restored;
            SortCardsLocked();
            WriteMarkdownLocked(restored);
            SaveIndexLocked();
            return restored;
        }
    }

    /// <summary>
    /// 彻底删除卡片、移除本地 .md 文件并清理孤立图片附件。
    /// </summary>
    public bool DeletePermanently(string id) => DeletePermanently(id, requireTrashed: false);

    public bool DeletePermanently(string id, bool requireTrashed) =>
        DeletePermanentlyWithResult(id, requireTrashed).CompletedCount == 1;

    public NotePermanentDeleteResult DeletePermanentlyWithResult(string id, bool requireTrashed = true)
    {
        lock (_gate)
        {
            var index = _cards.FindIndex(item => item.Id == id);
            if (index < 0) return new(1, 0, 0, 1, "卡片不存在");
            var removed = _cards[index];
            if (requireTrashed && !removed.IsDeleted) return new(1, 0, 0, 1, "卡片已不在回收站");
            _cards.RemoveAt(index);
            var mdPath = ResolveMarkdownPath(removed);
            if (File.Exists(mdPath)) File.Delete(mdPath);
            SaveIndexLocked();
            // 先移除被永久删除卡片的本地修订历史，再执行孤儿附件清理以回收其独占图片。
            var status = new LocalNoteHistoryStore(_directory).DeleteCardHistoryWithStatus(id, out var err);
            CleanupOrphanAssetsLocked();
            return status switch
            {
                LocalHistoryDeleteStatus.Deleted => new(1, 1, 0, 0),
                LocalHistoryDeleteStatus.PendingCleanup => new(1, 0, 1, 0, err),
                _ => new(1, 0, 0, 1, err)
            };
        }
    }

    public int EmptyTrash() => EmptyTrashWithResult().CompletedCount;

    public NotePermanentDeleteResult EmptyTrashWithResult()
    {
        lock (_gate)
        {
            var trashed = _cards.Where(c => c.IsDeleted).ToArray();
            if (trashed.Length == 0) return new(0, 0, 0, 0);
            _cards.RemoveAll(c => c.IsDeleted);
            var history = new LocalNoteHistoryStore(_directory);
            int completed = 0, pending = 0, failed = 0;
            string? firstError = null;
            foreach (var card in trashed)
            {
                var mdPath = ResolveMarkdownPath(card);
                if (File.Exists(mdPath)) File.Delete(mdPath);
                var status = history.DeleteCardHistoryWithStatus(card.Id, out var err);
                if (status == LocalHistoryDeleteStatus.Deleted) completed++;
                else if (status == LocalHistoryDeleteStatus.PendingCleanup) { pending++; firstError ??= err; }
                else { failed++; firstError ??= err; }
            }
            SaveIndexLocked();
            CleanupOrphanAssetsLocked();
            return new(trashed.Length, completed, pending, failed, firstError);
        }
    }

    public bool Delete(string id) => DeletePermanently(id);

    public NoteCard MergeCards(IReadOnlyList<string> cardIds, bool archiveOriginals = true)
    {
        ArgumentNullException.ThrowIfNull(cardIds);
        lock (_gate)
        {
            var idSet = cardIds.Where(x => !string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.Ordinal);
            var picked = _cards
                .Where(c => idSet.Contains(c.Id) && !c.IsDeleted)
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
                isDeleted: false,
                deletedAt: null,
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

        var filtered = snapshot.Where(card => MatchesFilter(card, query.Filter, query.Tag));
        var text = query.Text?.Trim();
        if (string.IsNullOrEmpty(text))
            return [.. ApplySort(filtered, query.Filter, query.Sort)];

        var matcher = new FuzzyMatcher();
        var preparedQuery = matcher.Prepare(text);
        var scored = new List<(NoteCard Card, int Score)>();
        foreach (var card in filtered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var score = ScoreCard(card, text, preparedQuery, cancellationToken);
            if (score > 0) scored.Add((card, score));
        }

        return [.. scored
            .OrderByDescending(item => query.Filter != NoteFilterKind.Trash && item.Card.IsPinned)
            .ThenByDescending(item => item.Score)
            .ThenByDescending(item => item.Card.UpdatedAt)
            .Select(item => item.Card)];
    }

    private static IEnumerable<NoteCard> ApplySort(IEnumerable<NoteCard> cards, NoteFilterKind filter, NoteSortKind sort)
    {
        if (filter == NoteFilterKind.Trash)
            return cards.OrderByDescending(c => c.DeletedAt ?? c.UpdatedAt);

        var byPin = cards.OrderByDescending(c => c.IsPinned);
        return sort switch
        {
            NoteSortKind.CreatedDesc => byPin.ThenByDescending(c => c.CreatedAt),
            NoteSortKind.CreatedAsc => byPin.ThenBy(c => c.CreatedAt),
            NoteSortKind.WordCountDesc => byPin.ThenByDescending(c => c.WordCount).ThenByDescending(c => c.UpdatedAt),
            _ => byPin.ThenByDescending(c => c.UpdatedAt).ThenByDescending(c => c.CreatedAt)
        };
    }

    public NoteStats GetStats()
    {
        lock (_gate)
        {
            int all = 0, untagged = 0, pinned = 0, todo = 0, image = 0, code = 0, archived = 0, trash = 0;
            foreach (var card in _cards)
            {
                if (card.IsDeleted)
                {
                    trash++;
                    continue;
                }
                if (card.IsArchived)
                {
                    archived++;
                    continue;
                }
                all++;
                if (card.Tags.Length == 0) untagged++;
                if (card.IsPinned) pinned++;
                if (card.HasUnfinishedTodo) todo++;
                if (card.HasImage) image++;
                if (card.HasCodeBlock) code++;
            }
            return new NoteStats(all, untagged, pinned, todo, image, code, archived, trash);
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
                if (card.IsDeleted || card.IsArchived) continue;
                foreach (var tag in card.Tags)
                {
                    counts[tag] = counts.TryGetValue(tag, out var count) ? count + 1 : 1;
                    displayNames.TryAdd(tag, tag);
                }
            }
            return [.. counts
                .Select(pair => new NoteTagCount(displayNames[pair.Key], pair.Value, _pinnedTags.Contains(pair.Key)))
                .OrderByDescending(item => item.IsPinned)
                .ThenByDescending(item => item.Count)
                .ThenBy(item => item.Tag, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>
    /// 置顶或取消置顶指定标签。
    /// </summary>
    public bool TogglePinTag(string tag)
    {
        var clean = CleanTagName(tag);
        if (clean.Length == 0) return false;
        lock (_gate)
        {
            var pinned = !_pinnedTags.Remove(clean);
            if (pinned) _pinnedTags.Add(clean);
            SaveIndexLocked();
            return pinned;
        }
    }

    /// <summary>
    /// 批量重命名标签：校验同名冲突并同步替换所有未删除卡片正文中的 #旧标签（与 ExtractTags 规则完全一致）。
    /// </summary>
    public TagRenameResult RenameTag(string oldTag, string newTag)
    {
        var src = CleanTagName(oldTag);
        var dst = CleanTagName(newTag);
        if (src.Length == 0 || dst.Length == 0 || dst.Length > 48 || dst.Any(char.IsWhiteSpace))
            return new(TagRenameStatus.Invalid, 0);
        if (string.Equals(src, dst, StringComparison.Ordinal))
            return new(TagRenameStatus.Unchanged, 0);

        var changed = 0;
        lock (_gate)
        {
            // 若新名称已存在于其他未删除卡片的标签中（忽略大小写且非自身仅大小写调整），拦截并提示同名冲突。
            if (!string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
            {
                var duplicateExists = _cards.Any(card =>
                    !card.IsDeleted &&
                    card.Tags.Any(t => string.Equals(t, dst, StringComparison.OrdinalIgnoreCase)));
                if (duplicateExists)
                    return new(TagRenameStatus.Duplicate, 0);
            }

            var now = _time.GetUtcNow();
            for (var i = 0; i < _cards.Count; i++)
            {
                var card = _cards[i];
                if (card.IsDeleted || !card.Tags.Any(t => string.Equals(t, src, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var nextContent = NoteMarkdownParser.ReplaceTag(card.Content, src, dst);
                if (string.Equals(nextContent, card.Content, StringComparison.Ordinal)) continue;
                var updated = BuildCard(
                    card.Id,
                    nextContent,
                    card.Attachments,
                    card.SourceTitle,
                    card.IsPinned,
                    card.IsArchived,
                    card.IsDeleted,
                    card.DeletedAt,
                    card.CreatedAt,
                    now);
                _cards[i] = updated;
                WriteMarkdownLocked(updated);
                changed++;
            }

            var wasPinned = _pinnedTags.Remove(src);
            if (wasPinned) _pinnedTags.Add(dst);
            if (changed > 0 || wasPinned)
            {
                SortCardsLocked();
                SaveIndexLocked();
            }
        }
        return new(TagRenameStatus.Success, changed);
    }

    /// <summary>
    /// 删除标签：支持仅移除卡片中的 #标签（保留卡片正文），或将含该标签的卡片一并移入回收站。
    /// </summary>
    public int DeleteTag(string tag, bool moveCardsToTrash)
    {
        var clean = CleanTagName(tag);
        if (clean.Length == 0) return 0;

        var affected = 0;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            for (var i = 0; i < _cards.Count; i++)
            {
                var card = _cards[i];
                if (card.IsDeleted || !card.Tags.Any(t => string.Equals(t, clean, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (moveCardsToTrash)
                {
                    var trashed = card with { IsDeleted = true, IsPinned = false, DeletedAt = now, UpdatedAt = now };
                    _cards[i] = trashed;
                    WriteMarkdownLocked(trashed);
                    affected++;
                }
                else
                {
                    var stripped = NoteMarkdownParser.RemoveTag(card.Content, clean);
                    var updated = BuildCard(
                        card.Id,
                        stripped,
                        card.Attachments,
                        card.SourceTitle,
                        card.IsPinned,
                        card.IsArchived,
                        card.IsDeleted,
                        card.DeletedAt,
                        card.CreatedAt,
                        now);
                    _cards[i] = updated;
                    WriteMarkdownLocked(updated);
                    affected++;
                }
            }

            var removedPin = _pinnedTags.Remove(clean);
            if (affected > 0 || removedPin)
            {
                SortCardsLocked();
                SaveIndexLocked();
            }
        }
        return affected;
    }

    private static string CleanTagName(string? tag) => (tag ?? "").Trim().TrimStart('#').Trim('/');

    private int ScoreCard(NoteCard card, string rawQuery, PreparedQuery preparedQuery, CancellationToken cancellationToken)
    {
        if (rawQuery.StartsWith('#') && rawQuery.Length > 1)
        {
            var tagQuery = rawQuery[1..];
            return card.Tags.Any(t => t.Contains(tagQuery, StringComparison.OrdinalIgnoreCase)) ? 1000 : 0;
        }

        if (card.Content.Contains(rawQuery, StringComparison.OrdinalIgnoreCase)) return 800;
        if (card.Tags.Any(t => t.Contains(rawQuery, StringComparison.OrdinalIgnoreCase))) return 700;
        if (card.SourceTitle.Contains(rawQuery, StringComparison.OrdinalIgnoreCase)) return 500;

        return SearchText(card).Match(preparedQuery, cancellationToken, extended: true).Score;
    }

    private PreparedApplicationName SearchText(NoteCard card) =>
        _preparedSearchText.GetValue(card, static item =>
        {
            var combined = $"{string.Join(' ', item.Tags)} {item.SourceTitle} {item.Content}";
            return new PreparedApplicationName(combined.Length > 400 ? combined[..400] : combined);
        });

    // 只对需要显示的结果还原命中文字，沿用查询时的拼音与模糊匹配位置。
    public string[] SearchTerms(NoteCard card, string query)
    {
        var text = query.Trim();
        if (text.Length == 0) return [];
        if (text.StartsWith('#') && text.Length > 1) return [text[1..]];
        if (card.Content.Contains(text, StringComparison.OrdinalIgnoreCase) ||
            card.SourceTitle.Contains(text, StringComparison.OrdinalIgnoreCase) ||
            card.Tags.Any(tag => tag.Contains(text, StringComparison.OrdinalIgnoreCase))) return [text];

        var name = SearchText(card);
        var prepared = new FuzzyMatcher().Prepare(text);
        var match = name.Match(prepared, extended: true).PhoneticMatch ?? prepared.Match(name.Text);
        return match.Highlights.Select(h => name.Text.Substring(h.Start, h.Length))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool MatchesFilter(NoteCard card, NoteFilterKind filter, string? tag)
    {
        if (filter == NoteFilterKind.Trash) return card.IsDeleted;
        if (card.IsDeleted) return false;

        if (!string.IsNullOrWhiteSpace(tag))
        {
            if (card.IsArchived) return false;
            return card.Tags.Any(item => string.Equals(item, tag, StringComparison.OrdinalIgnoreCase));
        }

        return filter switch
        {
            NoteFilterKind.Archived => card.IsArchived,
            NoteFilterKind.Untagged => !card.IsArchived && card.Tags.Length == 0,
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
        bool isDeleted,
        DateTimeOffset? deletedAt,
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
            hasCodeBlock,
            isDeleted,
            deletedAt);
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

    private (NoteCard[] Cards, string[] PinnedTags) ReadIndex(bool allowMissing)
    {
        try
        {
            var snapshot = JsonSerializer.Deserialize<NotesIndexSnapshot>(File.ReadAllBytes(_indexPath), JsonOptions);
            if (snapshot is not { Version: 1, Cards: not null } ||
                snapshot.Cards.Any(card => card == null || string.IsNullOrWhiteSpace(card.Id) || card.Content == null || card.Tags == null || card.Attachments == null))
                throw new InvalidDataException("速记索引格式无效，已保留原文件。");
            return (snapshot.Cards, snapshot.PinnedTags ?? []);
        }
        catch (Exception error) when (allowMissing && error is FileNotFoundException or DirectoryNotFoundException)
        {
            return ([], []);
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
        sb.AppendLine($"deleted: {(card.IsDeleted ? "true" : "false")}");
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
            var (original, pinnedTags) = ReadIndex(allowMissing: false);
            var existingIds = _cards.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var item in original)
                if (!existingIds.Contains(item.Id)) _cards.Add(item);
            foreach (var tag in pinnedTags)
                if (!string.IsNullOrWhiteSpace(tag)) _pinnedTags.Add(tag.Trim());
            _loadBlocked = false;
            SortCardsLocked();
        }

        Directory.CreateDirectory(_directory);
        var snapshot = new NotesIndexSnapshot(1, [.. _cards], [.. _pinnedTags]);
        var temp = _indexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions));
            File.Move(temp, _indexPath, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // 编辑中的行内图尚未写入卡片，清理其他卡片时也需要保留。
    public Func<IEnumerable<NoteDraft>>? PendingDrafts { get; set; }

    /// <summary>同步入站专用：按权威修订内容直接写入/更新卡片，不触发本地出站回环。</summary>
    internal NoteCard UpsertCardFromSync(
        string id,
        string content,
        string[] attachments,
        string sourceTitle,
        bool isPinned,
        bool isArchived,
        bool isDeleted,
        DateTimeOffset? deletedAt,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt)
    {
        var card = BuildCard(id, content, NormalizeAttachments(attachments), sourceTitle, isPinned, isArchived, isDeleted, deletedAt, createdAt, updatedAt);
        lock (_gate)
        {
            var index = _cards.FindIndex(item => string.Equals(item.Id, id, StringComparison.Ordinal));
            if (index >= 0) _cards[index] = card;
            else _cards.Add(card);
            SortCardsLocked();
            WriteMarkdownLocked(card);
            SaveIndexLocked();
        }
        return card;
    }

    /// <summary>同步入站专用：仅从当前卡片视图移除（保留历史/图片资产以便恢复）。</summary>
    public void RemoveCardMarkerFromSync(string id)
    {
        lock (_gate)
        {
            var removed = _cards.RemoveAll(item => string.Equals(item.Id, id, StringComparison.Ordinal));
            if (removed > 0) SaveIndexLocked();
        }
    }

    /// <summary>同步入站专用：直接应用置顶标签状态。</summary>
    internal void SetPinTagDirectFromSync(string tag, bool isPinned)
    {
        var clean = CleanTagName(tag);
        if (clean.Length == 0) return;
        lock (_gate)
        {
            if (isPinned) _pinnedTags.Add(clean);
            else _pinnedTags.Remove(clean);
            SaveIndexLocked();
        }
    }

    private void CleanupOrphanAssetsLocked()
    {
        if (_loadBlocked || SyncProtectionEnabled || !Directory.Exists(_assetsDirectory)) return;
        // 历史修订读取失败时保守跳过清理，避免误删仍被历史版本引用的附件。
        if (!new LocalNoteHistoryStore(_directory).TryGetAllReferencedAttachments(out var historyReferenced))
            return;
        // 兼容旧版 card.Attachments、新版正文行内 ![](assets/...) 引用、草稿及本地历史修订引用。
        var referenced = _cards
            .SelectMany(card => card.Attachments.Concat(NoteMarkdownParser.ExtractInlineImagePaths(card.Content)))
            .Concat((PendingDrafts?.Invoke() ?? []).SelectMany(d => d.Attachments.Concat(NoteMarkdownParser.ExtractInlineImagePaths(d.Text))))
            .Concat(_draft.Attachments)
            .Concat(NoteMarkdownParser.ExtractInlineImagePaths(_draft.Text))
            .Concat(historyReferenced)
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
