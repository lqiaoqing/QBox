using System.Text.Json;
using QBox.Core.Notes;
using QBox.Core.Notes.Sync;

namespace QBox.Notes.Storage;

/// <summary>
/// 非破坏性旧库迁移器（2.1.0–2.1.3 JSON/侧表 → 独立 SQLite 事务库）：
/// 1. 先做一致性备份与校验，失败直接中止且不激活新库；
/// 2. 只读盘点源目录（绝不调用带孤儿清理副作用的 Load）；
/// 3. 导入到非激活旁路库（setActive: false），保留原 revisionId/parentIds/createdAt；
/// 4. 仅将归属当前账号与 vaultId 的待发修订导回 Outbox，混号/旧索引回退/无归属差异写入 Quarantine；
/// 5. 完整性校验与独立重开读回通过后才原子调用 registry.SetActive；
/// 6. 源目录始终保留只读封存，不删除任何原件。
/// </summary>
public static class LegacyMigrator
{
    private sealed record LegacyStateSnapshot(
        int Schema,
        SyncLocalBinding? Binding,
        SyncRevision[]? PendingRevisions,
        SyncRevision[]? AppliedRevisions,
        string[]? ProcessedRevisionIds);

    public sealed record MigrationResult(
        bool Success,
        string Message,
        int MigratedCards,
        int MigratedRevisions,
        int MigratedOutbox,
        int MigratedBlobs,
        int QuarantinedItems,
        string[] MissingAttachments,
        bool DraftMigrated,
        string? BackupDirectory,
        LibraryRegistryEntry? Entry);

    public static MigrationResult MigrateLegacyStoreToSqlite(
        string legacyNotesDirectory,
        string backupRootDirectory,
        LibraryRegistry registry,
        string account,
        string vaultId,
        string deviceAlias,
        Action<string>? faultInjector = null)
    {
        var missingAttachments = new List<string>();
        var backup = BackupVerifier.CreateAndVerifyBackup(legacyNotesDirectory, backupRootDirectory, "pre-sqlite-migration", isProtected: true);
        if (!backup.Success)
            return new(false, backup.ErrorMessage ?? "迁移前备份失败，已中止迁移", 0, 0, 0, 0, 0, [], false, backup.BackupDirectory, null);

        // 只读健康盘点，绝不触发孤儿附件清理。
        var legacyStore = new NotesStore(legacyNotesDirectory) { SyncProtectionEnabled = true };
        var health = legacyStore.InspectHealth();
        if (health.HasMissingIndexWithData || health.HasCorruptJson || health.HasDuplicateIds)
            return new(false, "源目录健康检查未通过，已保留原件并停止迁移", 0, 0, 0, 0, 0, [], false, backup.BackupDirectory, null);

        var targetAccountFp = SyncCanonical.ComputeAccountFingerprint(account);

        // 读取旧 index.json、draft.json 与可选的 .qbox-sync/state.json。
        NoteCard[] indexCards = [];
        var indexPath = Path.Combine(legacyNotesDirectory, "index.json");
        if (File.Exists(indexPath))
        {
            legacyStore.Load();
            indexCards = legacyStore.Query(new NoteQuery(Filter: NoteFilterKind.All))
                .Concat(legacyStore.Query(new NoteQuery(Filter: NoteFilterKind.Archived)))
                .Concat(legacyStore.Query(new NoteQuery(Filter: NoteFilterKind.Trash)))
                .DistinctBy(c => c.Id)
                .ToArray();
        }

        LegacyStateSnapshot? legacyState = null;
        var statePath = Path.Combine(legacyNotesDirectory, SyncProtocolConstants.LocalSyncFolderName, "state.json");
        if (File.Exists(statePath))
        {
            try
            {
                legacyState = JsonSerializer.Deserialize<LegacyStateSnapshot>(File.ReadAllBytes(statePath), SyncCanonical.JsonOptions);
                if (legacyState == null)
                    return new(false, "旧同步状态文件为空或格式无效，已保留原件并停止迁移", 0, 0, 0, 0, 0, [], false, backup.BackupDirectory, null);
            }
            catch (Exception error)
            {
                // 存在 state.json 但解析失败时绝不能当作“无绑定本地库”继续迁移或入队。
                return new(false, $"旧同步状态文件损坏或无法解析：{error.Message}，已保留原件并停止迁移", 0, 0, 0, 0, 0, [], false, backup.BackupDirectory, null);
            }
        }

        // 若源目录存在绑定且与目标账号/云库不符，立即拒绝迁移与激活，绝不把其他账号内容或草稿写入目标库。
        var matchesOwner = legacyState?.Binding != null &&
                           string.Equals(legacyState.Binding.AccountFingerprint, targetAccountFp, StringComparison.Ordinal) &&
                           string.Equals(legacyState.Binding.VaultId, vaultId, StringComparison.Ordinal);
        if (legacyState?.Binding != null && !matchesOwner)
        {
            return new(false, "源目录绑定属于其他账号或云库，已拒绝跨账号迁移并保留原件", 0, 0, 0, 0, 0, [], false, backup.BackupDirectory, null);
        }

        // 创建非激活状态的独立旁路库（验证全部通过前绝不 setActive: true！）。
        var entry = registry.CreateOrGetForAccount(account, vaultId, deviceAlias, setActive: false);
        int migratedRevs = 0, migratedOutbox = 0, blobCount = 0, quarantined = 0;
        bool draftMigrated = false;

        try
        {
            using (var target = new SqliteNoteLibrary(entry.LibraryDirectory))
            {
                var knownEntityLatestContent = new Dictionary<string, string>(StringComparer.Ordinal);
                var removedEntityIds = new HashSet<string>(StringComparer.Ordinal);
                var hasForeignAccountState = false;

                // 1. 导入旧 state.json 中的历史与待发（仅限匹配当前账号与 vaultId）。
                if (legacyState != null)
                {
                    if (matchesOwner)
                    {
                        var pendingIds = (legacyState.PendingRevisions ?? []).Select(p => p.RevisionId).ToHashSet(StringComparer.Ordinal);
                        var allLegacyRevs = (legacyState.AppliedRevisions ?? [])
                            .Concat(legacyState.PendingRevisions ?? [])
                            .DistinctBy(r => r.RevisionId)
                            .OrderBy(r => r.CreatedAt)
                            .ToArray();

                        foreach (var legacyRevision in allLegacyRevs)
                        {
                            var rev = CloudLayout.NormalizeRemoval(legacyRevision);
                            if (!string.Equals(rev.VaultId, vaultId, StringComparison.Ordinal))
                            {
                                target.RecordQuarantine($"q-vault-{rev.RevisionId}", "foreign-vault-revision", "旧修订所属 vaultId 不匹配，已隔离未导入 Outbox");
                                quarantined++;
                                continue;
                            }
                            if (rev.Card?.AssetRefs != null)
                            {
                                foreach (var a in rev.Card.AssetRefs)
                                {
                                    var full = legacyStore.ResolveAttachmentPath(a.RelativePath);
                                    if (!File.Exists(full))
                                    {
                                        missingAttachments.Add(a.RelativePath);
                                        continue;
                                    }
                                    var bytes = File.ReadAllBytes(full);
                                    target.SaveBlob(bytes, Path.GetExtension(full));
                                    blobCount++;
                                }
                            }
                            var isPending = pendingIds.Contains(rev.RevisionId);
                            target.ImportLegacyRevision(rev, enqueueOutbox: isPending);
                            migratedRevs++;
                            if (isPending) migratedOutbox++;
                            if (rev.EntityType == SyncEntityType.Card)
                            {
                                if (rev.Kind == SyncRevisionKind.Remove)
                                {
                                    removedEntityIds.Add(rev.EntityId);
                                    knownEntityLatestContent.Remove(rev.EntityId);
                                }
                                else if (rev.Card != null && !removedEntityIds.Contains(rev.EntityId))
                                {
                                    knownEntityLatestContent[rev.EntityId] = rev.Card.Content;
                                }
                            }
                        }
                    }
                    else if (legacyState.Binding != null)
                    {
                        // 混合/不同账号旧状态：严禁跨账号导入或发送，完整隔离留证！
                        target.RecordQuarantine($"q-acct-{Guid.NewGuid():N}", "mixed-account-state", "检测到源目录绑定属于其他账号/云库，已隔离旧历史与待发队列", JsonSerializer.Serialize(legacyState.Binding, SyncCanonical.JsonOptions));
                        quarantined++;
                    }
                }

                faultInjector?.Invoke("mid-import");

                // 2. 比对旧 index.json 卡片：若源目录属于其他账号，则仅隔离绝不写入目标库待发队列；若无已知历史且归属匹配，则作为初始卡片导入。
                foreach (var card in indexCards)
                {
                    if (hasForeignAccountState)
                    {
                        target.RecordQuarantine($"q-acct-card-{card.Id}", "mixed-account-state", $"卡片 {card.Id} 位于其他账号的旧目录中，已隔离留证未导入目标账号待发队列", JsonSerializer.Serialize(card, SyncCanonical.JsonOptions));
                        quarantined++;
                        continue;
                    }
                    if (removedEntityIds.Contains(card.Id))
                    {
                        // 已存在终态 Remove 修订的卡片，绝不允许被旧 index.json 当作新增重新入队或复活。
                        continue;
                    }
                    if (knownEntityLatestContent.TryGetValue(card.Id, out var knownContent))
                    {
                        if (!string.Equals(knownContent, card.Content, StringComparison.Ordinal))
                        {
                            target.RecordQuarantine($"q-diff-{card.Id}", "stale-index-or-unregistered-diff", $"卡片 {card.Id} 在旧 index.json 中与已知修订内容不同，已保留可信修订并隔离本地差异", JsonSerializer.Serialize(card, SyncCanonical.JsonOptions));
                            quarantined++;
                        }
                        continue;
                    }

                    // 纯新增或无历史卡片：校验图片并导入。
                    var refs = new List<SyncAssetRef>();
                    foreach (var rel in card.Attachments.Concat(NoteMarkdownParser.ExtractInlineImagePaths(card.Content)).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var full = legacyStore.ResolveAttachmentPath(rel);
                        if (!File.Exists(full))
                        {
                            missingAttachments.Add(rel);
                            continue;
                        }
                        var bytes = File.ReadAllBytes(full);
                        var sha = target.SaveBlob(bytes, Path.GetExtension(full));
                        refs.Add(new SyncAssetRef(sha, bytes.Length, Path.GetExtension(full).ToLowerInvariant(), rel));
                        blobCount++;
                    }

                    var payload = new CardSyncPayload(
                        card.Content, card.Attachments, [.. refs], card.SourceTitle,
                        card.CreatedAt, card.UpdatedAt, card.IsPinned, card.IsArchived, card.IsDeleted, card.DeletedAt);
                    target.ExecuteCommand(new NoteWriteCommand(
                        $"mig-{card.Id}",
                        NoteCommandKind.PutCard,
                        card.Id,
                        [],
                        payload,
                        null,
                        card.IsDeleted ? SyncRevisionKind.Trash : SyncRevisionKind.Put,
                        card.UpdatedAt));
                }

                // 3. 迁移本机草稿（仅进 Drafts 表，绝不进入 Outbox）。
                var draftPath = Path.Combine(legacyNotesDirectory, "draft.json");
                if (File.Exists(draftPath))
                {
                    try
                    {
                        var draft = JsonSerializer.Deserialize<NoteDraft>(File.ReadAllBytes(draftPath), SyncCanonical.JsonOptions);
                        if (draft != null)
                        {
                            target.SaveDraft(draft);
                            draftMigrated = true;
                        }
                    }
                    catch { }
                }

                // 4. 校验附件完整性及 SQLite 完整性与外键；缺图或校验失败绝不自动激活。
                if (missingAttachments.Count > 0)
                    return new(false, $"存在 {missingAttachments.Count} 个缺失附件，已中止激活以避免破图卡片", 0, migratedRevs, migratedOutbox, blobCount, quarantined, [.. missingAttachments], draftMigrated, backup.BackupDirectory, null);
                if (!target.VerifyIntegrity(out var issues))
                    return new(false, $"迁移库完整性校验失败：{string.Join("; ", issues)}", 0, migratedRevs, migratedOutbox, blobCount, quarantined, [.. missingAttachments], draftMigrated, backup.BackupDirectory, null);
            }

            // 5. 隔离重开读回验证。
            faultInjector?.Invoke("before-activate");
            int finalCardCount;
            using (var verifyOpen = new SqliteNoteLibrary(entry.LibraryDirectory))
            {
                if (!verifyOpen.VerifyIntegrity(out var issues))
                    return new(false, $"独立重开校验失败：{string.Join("; ", issues)}", 0, migratedRevs, migratedOutbox, blobCount, quarantined, [.. missingAttachments], draftMigrated, backup.BackupDirectory, null);
                finalCardCount = verifyOpen.GetCurrentCards().Length;
            }

            // 6. 全部通过后才原子切换激活指针！
            registry.SetActive(entry.LocalStoreId);
            return new(true, "迁移验证通过，原目录已保留封存", finalCardCount, migratedRevs, migratedOutbox, blobCount, quarantined, [.. missingAttachments], draftMigrated, backup.BackupDirectory, entry);
        }
        catch (Exception error)
        {
            return new(false, $"迁移中断，已保留原目录且未激活新库：{error.Message}", 0, migratedRevs, migratedOutbox, blobCount, quarantined, [.. missingAttachments], draftMigrated, backup.BackupDirectory, null);
        }
    }
}
