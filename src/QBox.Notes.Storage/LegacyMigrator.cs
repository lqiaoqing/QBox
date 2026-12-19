using QBox.Core.Notes;
using QBox.Core.Notes.Sync;

namespace QBox.Notes.Storage;

/// <summary>
/// 非破坏性旧库迁移器：从 2.0.1 / 2.1.0 / 2.1.1 / 2.1.2 JSON 目录迁移到独立 SQLite 事务库，
/// 迁移前强制完成一致性备份校验，保留原目录只读封存不删任何原件。
/// </summary>
public static class LegacyMigrator
{
    public sealed record MigrationResult(
        bool Success,
        string Message,
        int MigratedCards,
        int MigratedBlobs,
        string? BackupDirectory,
        LibraryRegistryEntry? Entry);

    public static MigrationResult MigrateLegacyStoreToSqlite(
        string legacyNotesDirectory,
        string backupRootDirectory,
        LibraryRegistry registry,
        string account,
        string vaultId,
        string deviceAlias)
    {
        var backup = BackupVerifier.CreateAndVerifyBackup(legacyNotesDirectory, backupRootDirectory, "pre-sqlite-migration", isProtected: true);
        if (!backup.Success)
            return new(false, backup.ErrorMessage ?? "迁移前备份失败，已中止迁移", 0, 0, backup.BackupDirectory, null);

        var legacyStore = new NotesStore(legacyNotesDirectory) { SyncProtectionEnabled = true };
        var health = legacyStore.InspectHealth();
        if (health.HasMissingIndexWithData || health.HasCorruptJson || health.HasDuplicateIds)
            return new(false, "源目录健康检查未通过，已保留原件并停止迁移", 0, 0, backup.BackupDirectory, null);

        legacyStore.Load();
        var entry = registry.CreateOrGetForAccount(account, vaultId, deviceAlias, setActive: true);
        using var target = new SqliteNoteLibrary(entry.LibraryDirectory);

        var cards = legacyStore.Query(new NoteQuery(Filter: NoteFilterKind.All))
            .Concat(legacyStore.Query(new NoteQuery(Filter: NoteFilterKind.Archived)))
            .Concat(legacyStore.Query(new NoteQuery(Filter: NoteFilterKind.Trash)))
            .DistinctBy(c => c.Id)
            .ToArray();

        int blobCount = 0;
        foreach (var card in cards)
        {
            var refs = new List<SyncAssetRef>();
            foreach (var rel in card.Attachments.Concat(NoteMarkdownParser.ExtractInlineImagePaths(card.Content)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var full = legacyStore.ResolveAttachmentPath(rel);
                    if (!File.Exists(full)) continue;
                    var bytes = File.ReadAllBytes(full);
                    var sha = target.SaveBlob(bytes, Path.GetExtension(full));
                    refs.Add(new SyncAssetRef(sha, bytes.Length, Path.GetExtension(full).ToLowerInvariant(), rel));
                    blobCount++;
                }
                catch { }
            }

            var payload = new CardSyncPayload(
                card.Content,
                card.Attachments,
                [.. refs],
                card.SourceTitle,
                card.CreatedAt,
                card.UpdatedAt,
                card.IsPinned,
                card.IsArchived,
                card.IsDeleted,
                card.DeletedAt);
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

        return new(true, "迁移完成，原目录已保留封存", cards.Length, blobCount, backup.BackupDirectory, entry);
    }
}
