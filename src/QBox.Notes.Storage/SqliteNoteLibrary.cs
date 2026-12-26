using System.Text.Json;
using Microsoft.Data.Sqlite;
using QBox.Core.Notes;
using QBox.Core.Notes.Sync;

namespace QBox.Notes.Storage;

/// <summary>
/// 同步库唯一权威本地存储（SQLite WAL + synchronous=FULL + foreign_keys=ON）：
/// 修订、父关系、投影、BLOB 图片、待发队列、入站游标与命令去重在同一数据库事务内原子提交。
/// </summary>
public sealed class SqliteNoteLibrary : INoteLibrary
{
    public const int CurrentSchemaVersion = 1;
    private readonly Lock _writeGate = new();
    private readonly SqliteConnection _connection;
    private readonly string _libraryDir;
    private readonly string _dbPath;
    private NoteLibraryIdentity _identity;
    private bool _disposed;

    public SqliteNoteLibrary(string libraryDirectory, NoteLibraryIdentity? createIdentity = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryDirectory);
        _libraryDir = Path.GetFullPath(libraryDirectory);
        Directory.CreateDirectory(_libraryDir);
        _dbPath = Path.Combine(_libraryDir, "notes.db");

        var markerPath = Path.Combine(_libraryDir, "library.marker");
        if (File.Exists(markerPath) && !File.Exists(_dbPath))
            throw new InvalidDataException("检测到库身份标记但 notes.db 缺失，已阻止创建空库掩盖数据丢失");

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _connection = new SqliteConnection(builder.ToString());
        _connection.Open();

        ApplyPragmas();
        EnsureSchema();
        RepairResidualRemovedCards();

        var existing = TryReadIdentity();
        if (existing != null)
        {
            if (createIdentity != null &&
                (!string.Equals(existing.AccountFingerprint, createIdentity.AccountFingerprint, StringComparison.Ordinal) ||
                 !string.Equals(existing.VaultId, createIdentity.VaultId, StringComparison.Ordinal)))
            {
                _connection.Dispose();
                throw new InvalidOperationException("单库禁止更换所有者账号或云库 ID");
            }
            _identity = existing;
        }
        else if (createIdentity != null)
        {
            InsertIdentity(createIdentity);
            _identity = createIdentity;
            File.WriteAllText(markerPath, createIdentity.LocalStoreId);
        }
        else
        {
            _connection.Dispose();
            throw new InvalidDataException("数据库缺少库身份元数据，已进入只读保护");
        }
    }

    public NoteLibraryIdentity Identity { get { lock (_writeGate) return _identity; } }
    public string DatabasePath => _dbPath;
    public string LibraryDirectory => _libraryDir;

    private void ApplyPragmas()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            PRAGMA foreign_keys=ON;
            PRAGMA busy_timeout=5000;
            """;
        cmd.ExecuteNonQuery();
    }

    private void EnsureSchema()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Library (
                local_store_id TEXT PRIMARY KEY,
                account_fingerprint TEXT NOT NULL,
                masked_account TEXT NOT NULL,
                vault_id TEXT NOT NULL,
                device_id TEXT NOT NULL,
                device_alias TEXT NOT NULL,
                generation INTEGER NOT NULL,
                schema_version INTEGER NOT NULL,
                is_paused INTEGER NOT NULL,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS SchemaMigration (
                version INTEGER PRIMARY KEY,
                applied_at TEXT NOT NULL,
                note TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Blobs (
                sha256 TEXT PRIMARY KEY,
                byte_length INTEGER NOT NULL,
                extension TEXT NOT NULL,
                content BLOB NOT NULL,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Revisions (
                revision_id TEXT PRIMARY KEY,
                vault_id TEXT NOT NULL,
                entity_type TEXT NOT NULL,
                entity_id TEXT NOT NULL,
                operation_id TEXT NOT NULL,
                device_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                payload_hash TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_Revisions_Entity ON Revisions(entity_type, entity_id);

            CREATE TABLE IF NOT EXISTS Parents (
                revision_id TEXT NOT NULL REFERENCES Revisions(revision_id),
                parent_id TEXT NOT NULL,
                PRIMARY KEY (revision_id, parent_id)
            );

            CREATE TABLE IF NOT EXISTS Heads (
                entity_type TEXT NOT NULL,
                entity_id TEXT NOT NULL,
                revision_id TEXT NOT NULL REFERENCES Revisions(revision_id),
                PRIMARY KEY (entity_type, entity_id, revision_id)
            );

            CREATE TABLE IF NOT EXISTS RevisionAssets (
                revision_id TEXT NOT NULL REFERENCES Revisions(revision_id),
                sha256 TEXT NOT NULL REFERENCES Blobs(sha256),
                sort_order INTEGER NOT NULL,
                relative_path TEXT NOT NULL,
                extension TEXT NOT NULL,
                byte_length INTEGER NOT NULL,
                PRIMARY KEY (revision_id, sha256, relative_path)
            );

            CREATE TABLE IF NOT EXISTS CurrentCards (
                card_id TEXT PRIMARY KEY,
                revision_id TEXT NOT NULL REFERENCES Revisions(revision_id),
                content TEXT NOT NULL,
                attachments_json TEXT NOT NULL,
                tags_json TEXT NOT NULL,
                source_title TEXT NOT NULL,
                is_pinned INTEGER NOT NULL,
                is_archived INTEGER NOT NULL,
                is_deleted INTEGER NOT NULL,
                has_todo INTEGER NOT NULL,
                has_unfinished_todo INTEGER NOT NULL,
                has_code_block INTEGER NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                deleted_at TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS TagPins (
                tag_key TEXT PRIMARY KEY,
                display_tag TEXT NOT NULL,
                is_pinned INTEGER NOT NULL,
                revision_id TEXT NOT NULL REFERENCES Revisions(revision_id)
            );

            CREATE TABLE IF NOT EXISTS Commands (
                operation_id TEXT PRIMARY KEY,
                revision_id TEXT NOT NULL REFERENCES Revisions(revision_id),
                committed_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Outbox (
                revision_id TEXT PRIMARY KEY REFERENCES Revisions(revision_id),
                batch_id TEXT NULL,
                stage TEXT NOT NULL,
                enqueued_at TEXT NOT NULL,
                retry_at TEXT NULL,
                last_error TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS Inbound (
                seq INTEGER PRIMARY KEY,
                commit_hash TEXT NOT NULL,
                prev_hash TEXT NOT NULL,
                applied_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Checkpoints (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                verified_cursor_seq INTEGER NOT NULL,
                verified_last_hash TEXT NOT NULL,
                highest_seen_seq INTEGER NOT NULL,
                last_verified_at TEXT NULL,
                deep_check_from_seq INTEGER NOT NULL,
                deep_check_to_seq INTEGER NOT NULL,
                deep_check_at TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS ConflictSets (
                conflict_id TEXT PRIMARY KEY,
                entity_type TEXT NOT NULL,
                entity_id TEXT NOT NULL,
                tip_ids_json TEXT NOT NULL,
                has_delete_intent INTEGER NOT NULL,
                detected_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS DeletionReviews (
                review_id TEXT PRIMARY KEY,
                commit_seq INTEGER NOT NULL,
                removed_count INTEGER NOT NULL,
                reason TEXT NOT NULL,
                status TEXT NOT NULL,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Quarantine (
                quarantine_id TEXT PRIMARY KEY,
                kind TEXT NOT NULL,
                detail TEXT NOT NULL,
                raw_json TEXT NULL,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS SyncEvents (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                occurred_at TEXT NOT NULL,
                direction TEXT NOT NULL,
                stage TEXT NOT NULL,
                result TEXT NOT NULL,
                item_count INTEGER NOT NULL,
                duration_ms INTEGER NOT NULL,
                error_code TEXT NULL,
                verified_range TEXT NULL,
                retry_at TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS IntegrityIssues (
                issue_id TEXT PRIMARY KEY,
                detected_at TEXT NOT NULL,
                kind TEXT NOT NULL,
                detail TEXT NOT NULL,
                affected_seq INTEGER NULL,
                is_resolved INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Drafts (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                text TEXT NOT NULL,
                attachments_json TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public SyncRevision ExecuteCommand(NoteWriteCommand command) => ExecuteCommandWithStage1Hook(command);

    /// <summary>
    /// 批量原子事务：所有命令在同一 SQLite 事务内提交，任意子项失败则整批回滚。
    /// </summary>
    public SyncRevision[] ExecuteBatch(IReadOnlyList<NoteWriteCommand> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        if (commands.Count == 0) return [];
        lock (_writeGate)
        {
            using var tx = _connection.BeginTransaction();
            var results = new List<SyncRevision>(commands.Count);
            foreach (var command in commands)
            {
                var entityType = command.Kind == NoteCommandKind.SetPinTag ? SyncEntityType.PinTag : SyncEntityType.Card;
                var payloadHash = SyncCanonical.ComputePayloadHash(command.RevisionKind, entityType, command.Card, command.PinTag);

                using (var dupCmd = _connection.CreateCommand())
                {
                    dupCmd.Transaction = tx;
                    dupCmd.CommandText = "SELECT revision_id FROM Commands WHERE operation_id = $op";
                    dupCmd.Parameters.AddWithValue("$op", command.OperationId);
                    var existingRevId = dupCmd.ExecuteScalar() as string;
                    if (!string.IsNullOrEmpty(existingRevId))
                    {
                        var existingRev = ReadRevisionInternal(existingRevId, tx);
                        if (existingRev != null)
                        {
                            if (!string.Equals(existingRev.PayloadHash, payloadHash, StringComparison.OrdinalIgnoreCase))
                            {
                                tx.Rollback();
                                throw new InvalidOperationException($"重复命令 ID（{command.OperationId}）但载荷内容不一致，已拒绝覆盖");
                            }
                            results.Add(existingRev);
                            continue;
                        }
                    }
                }

                Stage1FaultHook?.Invoke($"batch-item-{results.Count + 1}");
                var rev = ExecuteCommandCore(command, entityType, payloadHash, tx);
                results.Add(rev);
            }

            Stage1FaultHook?.Invoke("before-commit");
            tx.Commit();
            _identity = _identity with { Generation = _identity.Generation + 1 };
            Stage1FaultHook?.Invoke("after-commit-before-notify");
            return [.. results];
        }
    }

    /// <summary>
    /// 供第一阶段隔离子进程强退验证使用的受控测试钩子（与正式 ExecuteCommand 共用唯一事务实现）。
    /// </summary>
    public Action<string>? Stage1FaultHook { get; set; }

    public SyncRevision ExecuteCommandWithStage1Hook(NoteWriteCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        lock (_writeGate)
        {
            using var tx = _connection.BeginTransaction();
            var entityType = command.Kind == NoteCommandKind.SetPinTag ? SyncEntityType.PinTag : SyncEntityType.Card;
            var payloadHash = SyncCanonical.ComputePayloadHash(command.RevisionKind, entityType, command.Card, command.PinTag);

            using (var dupCmd = _connection.CreateCommand())
            {
                dupCmd.Transaction = tx;
                dupCmd.CommandText = "SELECT revision_id FROM Commands WHERE operation_id = $op";
                dupCmd.Parameters.AddWithValue("$op", command.OperationId);
                var existingRevId = dupCmd.ExecuteScalar() as string;
                if (!string.IsNullOrEmpty(existingRevId))
                {
                    var existingRev = ReadRevisionInternal(existingRevId, tx);
                    if (existingRev != null)
                    {
                        if (!string.Equals(existingRev.PayloadHash, payloadHash, StringComparison.OrdinalIgnoreCase))
                        {
                            tx.Rollback();
                            throw new InvalidOperationException($"重复命令 ID（{command.OperationId}）但载荷内容不一致，已拒绝覆盖");
                        }
                        tx.Commit();
                        return existingRev;
                    }
                }
            }

            var rev = ExecuteCommandCore(command, entityType, payloadHash, tx);
            Stage1FaultHook?.Invoke("before-commit");
            tx.Commit();
            _identity = _identity with { Generation = _identity.Generation + 1 };
            Stage1FaultHook?.Invoke("after-commit-before-notify");
            return rev;
        }
    }

    private SyncRevision ExecuteCommandCore(NoteWriteCommand command, SyncEntityType entityType, string payloadHash, SqliteTransaction tx)
    {
        var revId = Guid.NewGuid().ToString("N");
        var rev = new SyncRevision(
            SyncProtocolConstants.SchemaVersion,
            _identity.VaultId,
            entityType,
            command.EntityId,
            revId,
            command.ExpectedParentIds,
            command.OperationId,
            _identity.DeviceId,
            command.Timestamp,
            command.RevisionKind,
            command.Card,
            command.PinTag,
            payloadHash);

        using (var ins = _connection.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO Revisions (revision_id, vault_id, entity_type, entity_id, operation_id, device_id, kind, payload_json, payload_hash, created_at)
                VALUES ($rid, $vid, $et, $eid, $op, $did, $kind, $json, $hash, $at)
                """;
            ins.Parameters.AddWithValue("$rid", rev.RevisionId);
            ins.Parameters.AddWithValue("$vid", rev.VaultId);
            ins.Parameters.AddWithValue("$et", rev.EntityType.ToString());
            ins.Parameters.AddWithValue("$eid", rev.EntityId);
            ins.Parameters.AddWithValue("$op", rev.OperationId);
            ins.Parameters.AddWithValue("$did", rev.DeviceId);
            ins.Parameters.AddWithValue("$kind", rev.Kind.ToString());
            ins.Parameters.AddWithValue("$json", JsonSerializer.Serialize(rev, SyncCanonical.JsonOptions));
            ins.Parameters.AddWithValue("$hash", rev.PayloadHash);
            ins.Parameters.AddWithValue("$at", rev.CreatedAt.ToUniversalTime().ToString("O"));
            ins.ExecuteNonQuery();
        }
        foreach (var pid in rev.ParentIds)
        {
            using var pIns = _connection.CreateCommand();
            pIns.Transaction = tx;
            pIns.CommandText = "INSERT OR IGNORE INTO Parents (revision_id, parent_id) VALUES ($rid, $pid)";
            pIns.Parameters.AddWithValue("$rid", rev.RevisionId);
            pIns.Parameters.AddWithValue("$pid", pid);
            pIns.ExecuteNonQuery();
            using var delHead = _connection.CreateCommand();
            delHead.Transaction = tx;
            delHead.CommandText = "DELETE FROM Heads WHERE entity_type=$et AND entity_id=$eid AND revision_id=$pid";
            delHead.Parameters.AddWithValue("$et", rev.EntityType.ToString());
            delHead.Parameters.AddWithValue("$eid", rev.EntityId);
            delHead.Parameters.AddWithValue("$pid", pid);
            delHead.ExecuteNonQuery();
        }
        using (var headIns = _connection.CreateCommand())
        {
            headIns.Transaction = tx;
            headIns.CommandText = "INSERT OR REPLACE INTO Heads (entity_type, entity_id, revision_id) VALUES ($et, $eid, $rid)";
            headIns.Parameters.AddWithValue("$et", rev.EntityType.ToString());
            headIns.Parameters.AddWithValue("$eid", rev.EntityId);
            headIns.Parameters.AddWithValue("$rid", rev.RevisionId);
            headIns.ExecuteNonQuery();
        }
        if (rev.Card?.AssetRefs is { Length: > 0 } refs)
        {
            for (var i = 0; i < refs.Length; i++)
            {
                var r = refs[i];
                using var aIns = _connection.CreateCommand();
                aIns.Transaction = tx;
                aIns.CommandText = """
                    INSERT OR IGNORE INTO RevisionAssets (revision_id, sha256, sort_order, relative_path, extension, byte_length)
                    VALUES ($rid, $sha, $ord, $rel, $ext, $len)
                    """;
                aIns.Parameters.AddWithValue("$rid", rev.RevisionId);
                aIns.Parameters.AddWithValue("$sha", r.Sha256.ToLowerInvariant());
                aIns.Parameters.AddWithValue("$ord", i);
                aIns.Parameters.AddWithValue("$rel", r.RelativePath);
                aIns.Parameters.AddWithValue("$ext", r.Extension);
                aIns.Parameters.AddWithValue("$len", r.ByteLength);
                aIns.ExecuteNonQuery();
            }
        }
        if (rev.EntityType == SyncEntityType.Card)
        {
            if (rev.Kind == SyncRevisionKind.Remove)
            {
                using var del = _connection.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM CurrentCards WHERE card_id = $id";
                del.Parameters.AddWithValue("$id", rev.EntityId);
                del.ExecuteNonQuery();
            }
            else if (rev.Card != null)
            {
                var tags = NoteMarkdownParser.ExtractTags(rev.Card.Content);
                var (hasTodo, hasUnfinished, hasCode) = NoteMarkdownParser.AnalyzeFeatures(rev.Card.Content);
                using var up = _connection.CreateCommand();
                up.Transaction = tx;
                up.CommandText = """
                    INSERT OR REPLACE INTO CurrentCards
                    (card_id, revision_id, content, attachments_json, tags_json, source_title, is_pinned, is_archived, is_deleted, has_todo, has_unfinished_todo, has_code_block, created_at, updated_at, deleted_at)
                    VALUES ($id, $rid, $content, $att, $tags, $src, $pin, $arch, $del, $todo, $utodo, $code, $cat, $uat, $dat)
                    """;
                up.Parameters.AddWithValue("$id", rev.EntityId);
                up.Parameters.AddWithValue("$rid", rev.RevisionId);
                up.Parameters.AddWithValue("$content", rev.Card.Content);
                up.Parameters.AddWithValue("$att", JsonSerializer.Serialize(rev.Card.Attachments, SyncCanonical.JsonOptions));
                up.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(tags, SyncCanonical.JsonOptions));
                up.Parameters.AddWithValue("$src", rev.Card.SourceTitle);
                up.Parameters.AddWithValue("$pin", rev.Card.IsPinned ? 1 : 0);
                up.Parameters.AddWithValue("$arch", rev.Card.IsArchived ? 1 : 0);
                up.Parameters.AddWithValue("$del", rev.Card.IsDeleted ? 1 : 0);
                up.Parameters.AddWithValue("$todo", hasTodo ? 1 : 0);
                up.Parameters.AddWithValue("$utodo", hasUnfinished ? 1 : 0);
                up.Parameters.AddWithValue("$code", hasCode ? 1 : 0);
                up.Parameters.AddWithValue("$cat", rev.Card.CreatedAt.ToUniversalTime().ToString("O"));
                up.Parameters.AddWithValue("$uat", rev.Card.UpdatedAt.ToUniversalTime().ToString("O"));
                up.Parameters.AddWithValue("$dat", rev.Card.DeletedAt.HasValue ? rev.Card.DeletedAt.Value.ToUniversalTime().ToString("O") : DBNull.Value);
                up.ExecuteNonQuery();
            }
        }
        else if (rev.EntityType == SyncEntityType.PinTag && rev.PinTag != null)
        {
            using var tp = _connection.CreateCommand();
            tp.Transaction = tx;
            tp.CommandText = "INSERT OR REPLACE INTO TagPins (tag_key, display_tag, is_pinned, revision_id) VALUES ($k, $d, $p, $rid)";
            tp.Parameters.AddWithValue("$k", rev.PinTag.Tag.Trim().ToLowerInvariant());
            tp.Parameters.AddWithValue("$d", rev.PinTag.Tag.Trim());
            tp.Parameters.AddWithValue("$p", rev.PinTag.IsPinned ? 1 : 0);
            tp.Parameters.AddWithValue("$rid", rev.RevisionId);
            tp.ExecuteNonQuery();
        }
        using (var cIns = _connection.CreateCommand())
        {
            cIns.Transaction = tx;
            cIns.CommandText = "INSERT INTO Commands (operation_id, revision_id, committed_at) VALUES ($op, $rid, $at)";
            cIns.Parameters.AddWithValue("$op", command.OperationId);
            cIns.Parameters.AddWithValue("$rid", rev.RevisionId);
            cIns.Parameters.AddWithValue("$at", command.Timestamp.ToUniversalTime().ToString("O"));
            cIns.ExecuteNonQuery();
        }
        if (command.Kind != NoteCommandKind.ApplyInboundCommit)
        {
            using var oIns = _connection.CreateCommand();
            oIns.Transaction = tx;
            oIns.CommandText = "INSERT INTO Outbox (revision_id, stage, enqueued_at) VALUES ($rid, 'queued', $at)";
            oIns.Parameters.AddWithValue("$rid", rev.RevisionId);
            oIns.Parameters.AddWithValue("$at", command.Timestamp.ToUniversalTime().ToString("O"));
            oIns.ExecuteNonQuery();
        }
        using (var gCmd = _connection.CreateCommand())
        {
            gCmd.Transaction = tx;
            gCmd.CommandText = "UPDATE Library SET generation = $gen WHERE local_store_id = $id";
            gCmd.Parameters.AddWithValue("$gen", _identity.Generation + 1);
            gCmd.Parameters.AddWithValue("$id", _identity.LocalStoreId);
            gCmd.ExecuteNonQuery();
        }
        return rev;
    }

    public NoteCard? GetById(string cardId) => GetCurrentCards().FirstOrDefault(c => string.Equals(c.Id, cardId, StringComparison.Ordinal));

    public string[] GetCurrentTipIds(string cardId)
    {
        lock (_writeGate)
        {
            var list = new List<string>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT revision_id FROM Heads WHERE entity_type = 'Card' AND entity_id = $eid ORDER BY revision_id";
            cmd.Parameters.AddWithValue("$eid", cardId);
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
            return [.. list];
        }
    }

    public SyncRevision[] GetCardHistory(string cardId)
    {
        lock (_writeGate)
        {
            var list = new List<SyncRevision>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT payload_json FROM Revisions WHERE entity_type = 'Card' AND entity_id = $eid ORDER BY created_at DESC";
            cmd.Parameters.AddWithValue("$eid", cardId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var rev = JsonSerializer.Deserialize<SyncRevision>(r.GetString(0), SyncCanonical.JsonOptions);
                if (rev != null) list.Add(rev);
            }
            return [.. list];
        }
    }

    public void SaveDraft(NoteDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO Drafts (id, text, attachments_json, updated_at)
                VALUES (1, $t, $a, $at)
                """;
            cmd.Parameters.AddWithValue("$t", draft.Text ?? "");
            cmd.Parameters.AddWithValue("$a", JsonSerializer.Serialize(draft.Attachments ?? [], SyncCanonical.JsonOptions));
            cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    public NoteDraft LoadDraft()
    {
        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT text, attachments_json FROM Drafts WHERE id = 1";
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return NoteDraft.Empty;
            var text = r.GetString(0);
            var att = JsonSerializer.Deserialize<string[]>(r.GetString(1), SyncCanonical.JsonOptions) ?? [];
            return new NoteDraft(text, att);
        }
    }

    /// <summary>执行 SQLite integrity_check 与 foreign_key_check，返回全部异常项。</summary>
    public bool VerifyIntegrity(out string[] issues)
    {
        var list = new List<string>();
        lock (_writeGate)
        {
            using (var c1 = _connection.CreateCommand())
            {
                c1.CommandText = "PRAGMA integrity_check;";
                using var r = c1.ExecuteReader();
                while (r.Read())
                {
                    var line = r.GetString(0);
                    if (!string.Equals(line, "ok", StringComparison.OrdinalIgnoreCase))
                        list.Add($"integrity_check: {line}");
                }
            }
            using (var c2 = _connection.CreateCommand())
            {
                c2.CommandText = "PRAGMA foreign_key_check;";
                using var r = c2.ExecuteReader();
                while (r.Read())
                    list.Add($"foreign_key_check: table={r.GetString(0)} rowid={r.GetInt64(1)}");
            }
        }
        issues = [.. list];
        return list.Count == 0;
    }

    /// <summary>
    /// 迁移专用：幂等导入旧版本已验证修订（保留原 revisionId / parentIds / payloadHash / createdAt），可选是否进入原账号 Outbox。
    /// </summary>
    public void ImportLegacyRevision(SyncRevision rev, bool enqueueOutbox)
    {
        ArgumentNullException.ThrowIfNull(rev);
        lock (_writeGate)
        {
            using var tx = _connection.BeginTransaction();
            using (var exists = _connection.CreateCommand())
            {
                exists.Transaction = tx;
                exists.CommandText = "SELECT payload_hash FROM Revisions WHERE revision_id = $rid";
                exists.Parameters.AddWithValue("$rid", rev.RevisionId);
                var existingHash = exists.ExecuteScalar() as string;
                if (!string.IsNullOrEmpty(existingHash))
                {
                    if (!string.Equals(existingHash, rev.PayloadHash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"迁移修订 {rev.RevisionId} 存在同 ID 不同哈希冲突");
                    // 幂等修复旧版遗留：若该终态 Remove 修订是唯一有效头且无冲突，清除残留 CurrentCards 行。
                    if (rev.EntityType == SyncEntityType.Card && rev.Kind == SyncRevisionKind.Remove)
                        RemoveResidualCurrentCardIfSoleRemoveHead(rev.EntityId, tx);
                    tx.Commit();
                    return;
                }
            }

            using (var ins = _connection.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO Revisions (revision_id, vault_id, entity_type, entity_id, operation_id, device_id, kind, payload_json, payload_hash, created_at)
                    VALUES ($rid, $vid, $et, $eid, $op, $did, $kind, $json, $hash, $at)
                    """;
                ins.Parameters.AddWithValue("$rid", rev.RevisionId);
                ins.Parameters.AddWithValue("$vid", rev.VaultId);
                ins.Parameters.AddWithValue("$et", rev.EntityType.ToString());
                ins.Parameters.AddWithValue("$eid", rev.EntityId);
                ins.Parameters.AddWithValue("$op", rev.OperationId);
                ins.Parameters.AddWithValue("$did", rev.DeviceId);
                ins.Parameters.AddWithValue("$kind", rev.Kind.ToString());
                ins.Parameters.AddWithValue("$json", JsonSerializer.Serialize(rev, SyncCanonical.JsonOptions));
                ins.Parameters.AddWithValue("$hash", rev.PayloadHash);
                ins.Parameters.AddWithValue("$at", rev.CreatedAt.ToUniversalTime().ToString("O"));
                ins.ExecuteNonQuery();
            }

            foreach (var pid in rev.ParentIds)
            {
                using var pIns = _connection.CreateCommand();
                pIns.Transaction = tx;
                pIns.CommandText = "INSERT OR IGNORE INTO Parents (revision_id, parent_id) VALUES ($rid, $pid)";
                pIns.Parameters.AddWithValue("$rid", rev.RevisionId);
                pIns.Parameters.AddWithValue("$pid", pid);
                pIns.ExecuteNonQuery();

                using var delHead = _connection.CreateCommand();
                delHead.Transaction = tx;
                delHead.CommandText = "DELETE FROM Heads WHERE entity_type=$et AND entity_id=$eid AND revision_id=$pid";
                delHead.Parameters.AddWithValue("$et", rev.EntityType.ToString());
                delHead.Parameters.AddWithValue("$eid", rev.EntityId);
                delHead.Parameters.AddWithValue("$pid", pid);
                delHead.ExecuteNonQuery();
            }
            using (var headIns = _connection.CreateCommand())
            {
                headIns.Transaction = tx;
                headIns.CommandText = "INSERT OR REPLACE INTO Heads (entity_type, entity_id, revision_id) VALUES ($et, $eid, $rid)";
                headIns.Parameters.AddWithValue("$et", rev.EntityType.ToString());
                headIns.Parameters.AddWithValue("$eid", rev.EntityId);
                headIns.Parameters.AddWithValue("$rid", rev.RevisionId);
                headIns.ExecuteNonQuery();
            }

            if (rev.Card?.AssetRefs is { Length: > 0 } refs)
            {
                for (var i = 0; i < refs.Length; i++)
                {
                    var r = refs[i];
                    using var aIns = _connection.CreateCommand();
                    aIns.Transaction = tx;
                    aIns.CommandText = """
                        INSERT OR IGNORE INTO RevisionAssets (revision_id, sha256, sort_order, relative_path, extension, byte_length)
                        VALUES ($rid, $sha, $ord, $rel, $ext, $len)
                        """;
                    aIns.Parameters.AddWithValue("$rid", rev.RevisionId);
                    aIns.Parameters.AddWithValue("$sha", r.Sha256.ToLowerInvariant());
                    aIns.Parameters.AddWithValue("$ord", i);
                    aIns.Parameters.AddWithValue("$rel", r.RelativePath);
                    aIns.Parameters.AddWithValue("$ext", r.Extension);
                    aIns.Parameters.AddWithValue("$len", r.ByteLength);
                    aIns.ExecuteNonQuery();
                }
            }

            // 统一复用 ProjectRevisionNoLock，确保 Remove 修订在同一事务内清除残留 CurrentCards 行。
            ProjectRevisionNoLock(rev, tx);

            if (enqueueOutbox)
            {
                using var oIns = _connection.CreateCommand();
                oIns.Transaction = tx;
                oIns.CommandText = "INSERT OR IGNORE INTO Outbox (revision_id, stage, enqueued_at) VALUES ($rid, 'queued', $at)";
                oIns.Parameters.AddWithValue("$rid", rev.RevisionId);
                oIns.Parameters.AddWithValue("$at", rev.CreatedAt.ToUniversalTime().ToString("O"));
                oIns.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>
    /// 2.1.6 第一阶段幂等修复：清除已受影响 2.1.5 库中唯一有效头为 Remove 且无冲突的残留 CurrentCards 行。
    /// 仅修本地投影错误，保留 Revisions/Heads 删除标记，不补发任何 Outbox 或云端 DELETE。
    /// </summary>
    public int RepairResidualRemovedCards()
    {
        lock (_writeGate)
        {
            using var tx = _connection.BeginTransaction();
            using var del = _connection.CreateCommand();
            del.Transaction = tx;
            del.CommandText = """
                DELETE FROM CurrentCards
                WHERE card_id IN (
                    SELECT h.entity_id
                    FROM Heads h
                    INNER JOIN Revisions r ON r.revision_id = h.revision_id
                    WHERE h.entity_type = 'Card'
                      AND NOT EXISTS (
                          SELECT 1 FROM ConflictSets c
                          WHERE c.entity_type = 'Card' AND c.entity_id = h.entity_id
                      )
                    GROUP BY h.entity_id
                    HAVING COUNT(*) = 1 AND MAX(r.kind) = 'Remove'
                );
                """;
            var removed = del.ExecuteNonQuery();

            using var mig = _connection.CreateCommand();
            mig.Transaction = tx;
            mig.CommandText = """
                INSERT OR IGNORE INTO SchemaMigration (version, applied_at, note)
                VALUES (2, $at, 'repair-residual-removed-cards');
                """;
            mig.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            mig.ExecuteNonQuery();

            tx.Commit();
            return removed;
        }
    }

    private void RemoveResidualCurrentCardIfSoleRemoveHead(string cardId, SqliteTransaction tx)
    {
        using var del = _connection.CreateCommand();
        del.Transaction = tx;
        del.CommandText = """
            DELETE FROM CurrentCards
            WHERE card_id = $eid
              AND NOT EXISTS (
                  SELECT 1 FROM ConflictSets c
                  WHERE c.entity_type = 'Card' AND c.entity_id = $eid
              )
              AND (
                  SELECT COUNT(*) FROM Heads h WHERE h.entity_type = 'Card' AND h.entity_id = $eid
              ) = 1
              AND EXISTS (
                  SELECT 1 FROM Heads h
                  INNER JOIN Revisions r ON r.revision_id = h.revision_id
                  WHERE h.entity_type = 'Card' AND h.entity_id = $eid AND r.kind = 'Remove'
              );
            """;
        del.Parameters.AddWithValue("$eid", cardId);
        del.ExecuteNonQuery();
    }

    public sealed record PendingCloudDeleteJob(string JobId, string CardId, string[] RemainingPaths, DateTimeOffset CreatedAt);

    /// <summary>判断卡片当前是否已处于终态 Remove（唯一有效头为 Remove、无未决冲突且投影行已移除）。</summary>
    public bool IsCardRemoved(string cardId)
    {
        lock (_writeGate)
            return IsCardRemovedNoLock(cardId, null);
    }

    private bool IsCardRemovedNoLock(string cardId, SqliteTransaction? tx)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT COUNT(*) FROM Heads h
            INNER JOIN Revisions r ON r.revision_id = h.revision_id
            WHERE h.entity_type = 'Card' AND h.entity_id = $cid
              AND NOT EXISTS (
                  SELECT 1 FROM ConflictSets c
                  WHERE c.entity_type = 'Card' AND c.entity_id = $cid
              )
              AND NOT EXISTS (
                  SELECT 1 FROM CurrentCards cc
                  WHERE cc.card_id = $cid
              )
              AND (SELECT COUNT(*) FROM Heads h2 WHERE h2.entity_type = 'Card' AND h2.entity_id = $cid) = 1
              AND r.kind = 'Remove';
            """;
        cmd.Parameters.AddWithValue("$cid", cardId);
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }

    /// <summary>事务提交后按卡清除已确认永久删除的本地历史文件，复用既有缺失跳过与占用登记逻辑。</summary>
    private void DeleteLocalCardHistories(IReadOnlyList<string>? cardIds)
    {
        if (cardIds == null || cardIds.Count == 0) return;
        var history = new LocalNoteHistoryStore(_libraryDir);
        foreach (var cardId in cardIds)
            history.DeleteCardHistoryWithStatus(cardId, out _);
    }

    /// <summary>
    /// 2.1.8-delete-fix: 沿 Parents 图从当前 Heads 反向回溯，返回最近已发布（不在 Outbox 中）的非 Remove 祖先修订 ID。
    /// 若 T 未发布且父为已发布 P，则返回 [P]（形成 P → R）；若 T 已发布，则返回 [T]（形成 P → T → R）。
    /// </summary>
    public string[] GetLastPublishedTipIds(string cardId)
    {
        lock (_writeGate)
        {
            var unpublished = new HashSet<string>(StringComparer.Ordinal);
            using (var uCmd = _connection.CreateCommand())
            {
                uCmd.CommandText = """
                    SELECT o.revision_id
                    FROM Outbox o
                    INNER JOIN Revisions r ON r.revision_id = o.revision_id
                    WHERE r.entity_type = 'Card' AND r.entity_id = $cid;
                    """;
                uCmd.Parameters.AddWithValue("$cid", cardId);
                using var ur = uCmd.ExecuteReader();
                while (ur.Read()) unpublished.Add(ur.GetString(0));
            }

            var starts = new List<string>();
            using (var hCmd = _connection.CreateCommand())
            {
                hCmd.CommandText = "SELECT revision_id FROM Heads WHERE entity_type = 'Card' AND entity_id = $cid;";
                hCmd.Parameters.AddWithValue("$cid", cardId);
                using var hr = hCmd.ExecuteReader();
                while (hr.Read()) starts.Add(hr.GetString(0));
            }

            var foundPublished = new SortedSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>(starts);
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                if (!visited.Add(cur)) continue;
                if (!unpublished.Contains(cur))
                {
                    foundPublished.Add(cur);
                    continue; // 已到达该分支最近已发布祖先，停止继续向更老历史回溯。
                }
                using var pCmd = _connection.CreateCommand();
                pCmd.CommandText = "SELECT parent_id FROM Parents WHERE revision_id = $rid;";
                pCmd.Parameters.AddWithValue("$rid", cur);
                using var pr = pCmd.ExecuteReader();
                while (pr.Read())
                {
                    var pid = pr.GetString(0);
                    if (!visited.Contains(pid)) queue.Enqueue(pid);
                }
            }

            return [.. foundPublished];
        }
    }

    /// <summary>
    /// 彻底删除本地清理与云端待删登记（单事务）：
    /// 1. 先移除同一卡片仍在 Outbox 中的未发布非 Remove 修订（防止连续删除损坏待发队列）；
    /// 2. 清除 CurrentCards 中目标行；
    /// 3. 抹除该卡历史修订的 payload_json 正文/附件清单（保留 Remove 终态元数据供 Outbox 上传）；
    /// 4. 删除不再被任何其他卡片/修订引用的孤儿 Blobs（共享图片严格保留！）；
    /// 5. 将已发布对象的待清理云端路径持久化到 Quarantine(kind='pending-cloud-delete')。
    /// </summary>
    public (int PurgedBlobs, string[] QueuedPaths) PurgeCardLocalContentAndQueueCloudCleanup(string cardId, IReadOnlyList<string>? extraCloudPaths = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cardId);
        lock (_writeGate)
        {
            var revIds = new List<string>();
            var unpublishedRevIds = new HashSet<string>(StringComparer.Ordinal);
            var assetShas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using (var uCmd = _connection.CreateCommand())
            {
                uCmd.CommandText = """
                    SELECT o.revision_id
                    FROM Outbox o
                    INNER JOIN Revisions r ON r.revision_id = o.revision_id
                    WHERE r.entity_type = 'Card' AND r.entity_id = $cid AND r.kind <> 'Remove';
                    """;
                uCmd.Parameters.AddWithValue("$cid", cardId);
                using var ur = uCmd.ExecuteReader();
                while (ur.Read()) unpublishedRevIds.Add(ur.GetString(0));
            }
            using (var rCmd = _connection.CreateCommand())
            {
                rCmd.CommandText = "SELECT revision_id FROM Revisions WHERE entity_type = 'Card' AND entity_id = $cid AND kind <> 'Remove';";
                rCmd.Parameters.AddWithValue("$cid", cardId);
                using var rr = rCmd.ExecuteReader();
                while (rr.Read()) revIds.Add(rr.GetString(0));
            }
            using (var aCmd = _connection.CreateCommand())
            {
                aCmd.CommandText = """
                    SELECT DISTINCT ra.sha256
                    FROM RevisionAssets ra
                    INNER JOIN Revisions r ON r.revision_id = ra.revision_id
                    WHERE r.entity_type = 'Card' AND r.entity_id = $cid;
                    """;
                aCmd.Parameters.AddWithValue("$cid", cardId);
                using var ar = aCmd.ExecuteReader();
                while (ar.Read()) assetShas.Add(ar.GetString(0));
            }

            // 仅对已发布（不在未发布集合中）的修订登记云端 v2 删除路径。
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rid in revIds)
            {
                if (unpublishedRevIds.Contains(rid)) continue;
                if (SyncCanonical.IsValidId(_identity.VaultId) && SyncCanonical.IsValidId(cardId) && SyncCanonical.IsValidId(rid))
                    paths.Add(SyncCanonical.BuildCardRevisionRemotePath(_identity.VaultId, cardId, rid));
            }
            // 若该卡有已发布历史，也清理对应 v2 图片副本。
            if (revIds.Any(id => !unpublishedRevIds.Contains(id)))
            {
                foreach (var sha in assetShas)
                {
                    if (SyncCanonical.IsValidId(_identity.VaultId) && SyncCanonical.IsValidId(cardId) && SyncCanonical.IsValidSha256Hex(sha))
                        paths.Add(SyncCanonical.BuildCardAssetRemotePath(_identity.VaultId, cardId, sha));
                }
            }
            if (extraCloudPaths != null)
            {
                foreach (var p in extraCloudPaths)
                {
                    if (!string.IsNullOrWhiteSpace(p) && !p.EndsWith('/') && !p.Contains('*'))
                        paths.Add(p);
                }
            }

            using var tx = _connection.BeginTransaction();

            // 0. 原子移除被本次 Remove 取代的未发布非 Remove 待发修订及其残留 Head（防止形成假双头 T, R！）。
            foreach (var urid in unpublishedRevIds)
            {
                using var delOut = _connection.CreateCommand();
                delOut.Transaction = tx;
                delOut.CommandText = "DELETE FROM Outbox WHERE revision_id = $rid;";
                delOut.Parameters.AddWithValue("$rid", urid);
                delOut.ExecuteNonQuery();

                using var delHead = _connection.CreateCommand();
                delHead.Transaction = tx;
                delHead.CommandText = "DELETE FROM Heads WHERE entity_type = 'Card' AND entity_id = $cid AND revision_id = $rid;";
                delHead.Parameters.AddWithValue("$cid", cardId);
                delHead.Parameters.AddWithValue("$rid", urid);
                delHead.ExecuteNonQuery();
            }

            // 1. 删除 CurrentCards 残留行。
            using (var delCard = _connection.CreateCommand())
            {
                delCard.Transaction = tx;
                delCard.CommandText = "DELETE FROM CurrentCards WHERE card_id = $cid;";
                delCard.Parameters.AddWithValue("$cid", cardId);
                delCard.ExecuteNonQuery();
            }

            // 2. 删除该卡所有历史修订的 RevisionAssets 引用。
            using (var delRa = _connection.CreateCommand())
            {
                delRa.Transaction = tx;
                delRa.CommandText = """
                    DELETE FROM RevisionAssets
                    WHERE revision_id IN (SELECT revision_id FROM Revisions WHERE entity_type = 'Card' AND entity_id = $cid);
                    """;
                delRa.Parameters.AddWithValue("$cid", cardId);
                delRa.ExecuteNonQuery();
            }

            // 3. 清空该卡历史修订正文（保留 Remove 终态标记自身元数据供 Outbox 正常发送，绝不保留正文/标题/附件）。
            using (var scrub = _connection.CreateCommand())
            {
                scrub.Transaction = tx;
                scrub.CommandText = """
                    UPDATE Revisions
                    SET payload_json = $empty
                    WHERE entity_type = 'Card' AND entity_id = $cid AND kind <> 'Remove';
                    """;
                scrub.Parameters.AddWithValue("$empty", "{\"card\":null,\"pinTag\":null}");
                scrub.Parameters.AddWithValue("$cid", cardId);
                scrub.ExecuteNonQuery();
            }

            // 4. 仅删除不再被任何其他修订引用的孤儿图片 BLOB（共享图片严格保留）。
            var purgedBlobs = 0;
            foreach (var sha in assetShas)
            {
                using var refCountCmd = _connection.CreateCommand();
                refCountCmd.Transaction = tx;
                refCountCmd.CommandText = "SELECT COUNT(*) FROM RevisionAssets WHERE sha256 = $sha;";
                refCountCmd.Parameters.AddWithValue("$sha", sha.ToLowerInvariant());
                var remaining = Convert.ToInt32(refCountCmd.ExecuteScalar());
                if (remaining == 0)
                {
                    using var delBlob = _connection.CreateCommand();
                    delBlob.Transaction = tx;
                    delBlob.CommandText = "DELETE FROM Blobs WHERE sha256 = $sha;";
                    delBlob.Parameters.AddWithValue("$sha", sha.ToLowerInvariant());
                    purgedBlobs += delBlob.ExecuteNonQuery();
                }
            }

            // 5. 写入持久化云端待清理任务（复用 Quarantine 表，零 schema 变更）。
            var pathArray = paths.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            if (pathArray.Length > 0)
            {
                var jobId = $"del-{cardId}-{Guid.NewGuid():N}"[..Math.Min(64, 5 + cardId.Length + 32)];
                using var insJob = _connection.CreateCommand();
                insJob.Transaction = tx;
                insJob.CommandText = """
                    INSERT INTO Quarantine (quarantine_id, kind, detail, raw_json, created_at)
                    VALUES ($id, 'pending-cloud-delete', $cid, $json, $at);
                    """;
                insJob.Parameters.AddWithValue("$id", jobId);
                insJob.Parameters.AddWithValue("$cid", cardId);
                insJob.Parameters.AddWithValue("$json", JsonSerializer.Serialize(pathArray, SyncCanonical.JsonOptions));
                insJob.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
                insJob.ExecuteNonQuery();
            }

            tx.Commit();
            return (purgedBlobs, pathArray);
        }
    }

    /// <summary>读取全部尚未完成的云端物理删除待办。</summary>
    public PendingCloudDeleteJob[] GetPendingCloudDeleteJobs()
    {
        var list = new List<PendingCloudDeleteJob>();
        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT quarantine_id, detail, raw_json, created_at FROM Quarantine WHERE kind = 'pending-cloud-delete' ORDER BY created_at ASC;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var raw = r.IsDBNull(2) ? "[]" : r.GetString(2);
                var paths = JsonSerializer.Deserialize<string[]>(raw, SyncCanonical.JsonOptions) ?? [];
                list.Add(new(r.GetString(0), r.GetString(1), paths, DateTimeOffset.Parse(r.GetString(3))));
            }
        }
        return [.. list];
    }

    /// <summary>更新指定云端清理任务剩余未确认删除的路径；为空时自动删除该任务记录。</summary>
    public void UpdatePendingCloudDeleteRemaining(string jobId, string[] remainingPaths)
    {
        lock (_writeGate)
        {
            if (remainingPaths.Length == 0)
            {
                using var del = _connection.CreateCommand();
                del.CommandText = "DELETE FROM Quarantine WHERE quarantine_id = $id AND kind = 'pending-cloud-delete';";
                del.Parameters.AddWithValue("$id", jobId);
                del.ExecuteNonQuery();
                return;
            }
            using var upd = _connection.CreateCommand();
            upd.CommandText = "UPDATE Quarantine SET raw_json = $json WHERE quarantine_id = $id AND kind = 'pending-cloud-delete';";
            upd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(remainingPaths, SyncCanonical.JsonOptions));
            upd.Parameters.AddWithValue("$id", jobId);
            upd.ExecuteNonQuery();
        }
    }

    public sealed record QuarantineItem(string QuarantineId, string Kind, string Detail, string? RawJson, DateTimeOffset CreatedAt);

    public sealed record SyncCheckpointState(long VerifiedCursorSeq, string VerifiedLastHash, long HighestSeenSeq, DateTimeOffset? LastVerifiedAt);

    public sealed record ConflictSetRecord(string ConflictId, string EntityType, string EntityId, string[] TipIds, bool HasDeleteIntent, DateTimeOffset DetectedAt);

    public sealed record PendingPublishBatch(string LocalStoreId, string BatchId, SyncRevision[] Revisions, Dictionary<string, byte[]> RequiredBlobs);

    /// <summary>读取当前检查点游标与上次完整核验时间。</summary>
    public SyncCheckpointState GetCheckpoint()
    {
        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT verified_cursor_seq, verified_last_hash, highest_seen_seq, last_verified_at FROM Checkpoints WHERE id = 1;";
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return new(0, "", 0, null);
            var lastAt = reader.IsDBNull(3) ? (DateTimeOffset?)null : DateTimeOffset.Parse(reader.GetString(3));
            return new(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), lastAt);
        }
    }

    /// <summary>读取所有未解决的并发冲突集。</summary>
    public ConflictSetRecord[] GetOpenConflicts()
    {
        var list = new List<ConflictSetRecord>();
        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT conflict_id, entity_type, entity_id, tip_ids_json, has_delete_intent, detected_at FROM ConflictSets ORDER BY detected_at ASC;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var tips = JsonSerializer.Deserialize<string[]>(reader.GetString(3), SyncCanonical.JsonOptions) ?? [];
                list.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), tips, reader.GetInt64(4) != 0, DateTimeOffset.Parse(reader.GetString(5))));
            }
        }
        return [.. list];
    }

    public sealed record AutoResolveSummary(int ResolvedCount, int CreatedCopiesCount, int RemainingConflicts, string[] CreatedCopyIds);

    /// <summary>
    /// 2.1.8 自动处理所有新旧冲突与多头实体（单事务、幂等、按图可达关系而非设备时间）：
    /// - 仅 1 个有效头（被后代包含的旧冲突记录）：直接清除记录，不产生副本或新提交；
    /// - 相同正文/图片或双删除：合并为一份（Remove 优先于 Trash）；
    /// - 不同正文/删除撞编辑：1 份留在原卡（删除优先时原卡执行删除），其余独立内容以稳定派生 ID 另存新卡；
    /// - PinTag 并发冲突：按修订 ID 稳定顺序选定一致结果。
    /// </summary>
    public AutoResolveSummary AutoResolveConflicts()
    {
        lock (_writeGate)
        {
            var targets = new List<(string EntityType, string EntityId, string? ConflictId)>();
            var seen = new HashSet<(string, string)>();

            // 1. 收集所有旧 ConflictSets 记录与实际多头实体。
            using (var cCmd = _connection.CreateCommand())
            {
                cCmd.CommandText = "SELECT conflict_id, entity_type, entity_id FROM ConflictSets ORDER BY detected_at ASC;";
                using var r = cCmd.ExecuteReader();
                while (r.Read())
                {
                    var key = (r.GetString(1), r.GetString(2));
                    if (seen.Add(key)) targets.Add((key.Item1, key.Item2, r.GetString(0)));
                }
            }
            using (var hCmd = _connection.CreateCommand())
            {
                hCmd.CommandText = """
                    SELECT entity_type, entity_id
                    FROM Heads
                    GROUP BY entity_type, entity_id
                    HAVING COUNT(*) > 1;
                    """;
                using var r = hCmd.ExecuteReader();
                while (r.Read())
                {
                    var key = (r.GetString(0), r.GetString(1));
                    if (seen.Add(key)) targets.Add((key.Item1, key.Item2, null));
                }
            }

            if (targets.Count == 0)
                return new(0, 0, 0, []);

            var resolved = 0;
            var createdIds = new List<string>();
            var now = DateTimeOffset.UtcNow;
            HashSet<string>? removedCardIds = null;

            using var tx = _connection.BeginTransaction();
            foreach (var (entityType, entityId, _) in targets)
            {
                // 读取当前全部 Heads 修订。
                var headIds = new List<string>();
                using (var cmd = _connection.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "SELECT revision_id FROM Heads WHERE entity_type = $et AND entity_id = $eid;";
                    cmd.Parameters.AddWithValue("$et", entityType);
                    cmd.Parameters.AddWithValue("$eid", entityId);
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) headIds.Add(r.GetString(0));
                }

                // 若 Heads 为空但有旧 ConflictSets 记录，直接清理残留标记。
                if (headIds.Count == 0)
                {
                    DeleteConflictRowsNoLock(entityType, entityId, tx);
                    resolved++;
                    continue;
                }

                // 依据 Parents 图可达性剔除已被其他头包含的祖先修订（绝不使用设备时间判断！）。
                var effectiveIds = FilterMaximalTipsNoLock(headIds, tx);
                var effectiveRevs = new List<SyncRevision>();
                var outboxSet = new HashSet<string>(StringComparer.Ordinal);
                foreach (var rid in effectiveIds)
                {
                    var rev = ReadRevisionInternal(rid, tx);
                    if (rev != null) effectiveRevs.Add(rev);
                    using var oCmd = _connection.CreateCommand();
                    oCmd.Transaction = tx;
                    oCmd.CommandText = "SELECT 1 FROM Outbox WHERE revision_id = $rid LIMIT 1;";
                    oCmd.Parameters.AddWithValue("$rid", rid);
                    if (oCmd.ExecuteScalar() != null) outboxSet.Add(rid);
                }

                if (effectiveRevs.Count == 0)
                {
                    DeleteConflictRowsNoLock(entityType, entityId, tx);
                    resolved++;
                    continue;
                }

                // Case 1: 仅 1 个有效头（旧记录残留或祖先误判）。
                if (effectiveRevs.Count == 1)
                {
                    var sole = effectiveRevs[0];
                    ReplaceHeadsAndProjectNoLock(entityType, entityId, sole, tx);
                    DeleteConflictRowsNoLock(entityType, entityId, tx);
                    if (string.Equals(entityType, SyncEntityType.Card.ToString(), StringComparison.Ordinal) &&
                        sole.Kind == SyncRevisionKind.Remove)
                    {
                        (removedCardIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(entityId);
                    }
                    resolved++;
                    continue;
                }

                // Case 2: PinTag 并发冲突：按修订 ID 稳定顺序选定一致结果，不生成卡片。
                if (string.Equals(entityType, SyncEntityType.PinTag.ToString(), StringComparison.Ordinal))
                {
                    var winner = effectiveRevs.OrderBy(r => r.RevisionId, StringComparer.Ordinal).First();
                    ReplaceHeadsAndProjectNoLock(entityType, entityId, winner, tx);
                    DeleteConflictRowsNoLock(entityType, entityId, tx);
                    resolved++;
                    continue;
                }

                // Case 3: Card 并发分支自动决策。
                var removes = effectiveRevs.Where(r => r.Kind == SyncRevisionKind.Remove).OrderBy(r => r.RevisionId, StringComparer.Ordinal).ToList();
                var trashes = effectiveRevs.Where(r => r.Kind == SyncRevisionKind.Trash).OrderBy(r => r.RevisionId, StringComparer.Ordinal).ToList();
                var actives = effectiveRevs
                    .Where(r => r.Kind is SyncRevisionKind.Put or SyncRevisionKind.Restore && r.Card != null)
                    .OrderBy(r => outboxSet.Contains(r.RevisionId) ? 1 : 0) // 优先保留已发布版本在原卡 ID
                    .ThenBy(r => r.RevisionId, StringComparer.Ordinal)
                    .ToList();

                SyncRevision primaryWinner;
                var branchesToCopy = new List<SyncRevision>();

                if (removes.Count > 0)
                {
                    // Remove 对原卡 ID 是终态；计算可证明被 Remove 覆盖的祖先内容签名集合（忽略置顶、归档、时间）。
                    // 仅当独立分支的正文、来源、有序附件或图片摘要确实不同于基线时才另存副本！
                    primaryWinner = removes[0];
                    var removeAncestorSigs = CollectAncestorContentSignaturesNoLock(removes.Select(r => r.RevisionId), tx);
                    foreach (var act in DeduplicateByContent(actives))
                    {
                        var actSig = ComputeContentSignature(act.Card!);
                        if (removeAncestorSigs.Contains(actSig))
                            continue; // 仅未改原文、仅置顶或仅归档：不生成副本！
                        branchesToCopy.Add(act);
                    }
                }
                else if (trashes.Count > 0)
                {
                    // Trash 撞编辑：原卡遵从 Trash，与 Trash 内容确实不同的独立修改另存新卡。
                    primaryWinner = trashes[0];
                    var trashContentKey = trashes[0].Card != null ? ComputeContentSignature(trashes[0].Card!) : "";
                    foreach (var act in DeduplicateByContent(actives))
                    {
                        var key = ComputeContentSignature(act.Card!);
                        if (!string.Equals(key, trashContentKey, StringComparison.Ordinal))
                            branchesToCopy.Add(act);
                    }
                }
                else if (actives.Count > 0)
                {
                    // 多个主动编辑：按内容指纹去重；相同合并为 1 份，不同则 1 份留原卡、其余另存新卡。
                    var deduped = DeduplicateByContent(actives);
                    primaryWinner = deduped[0];
                    if (deduped.Count > 1)
                        branchesToCopy.AddRange(deduped.Skip(1));
                }
                else
                {
                    // 无可读正文指针兜底：按稳定 RevisionId 合并。
                    primaryWinner = effectiveRevs.OrderBy(r => r.RevisionId, StringComparer.Ordinal).First();
                }

                // 为每个需要保留的独立分支派生稳定副本 ID（幂等：已存在绝不重复创建！）。
                foreach (var src in branchesToCopy)
                {
                    if (src.Card == null) continue;
                    var copyId = SyncCanonical.ComputeSha256Hex($"{_identity.VaultId}|{entityId}|{src.RevisionId}")[..12];
                    if (RevisionEntityExistsNoLock(copyId, tx)) continue;

                    var copyPayload = src.Card with
                    {
                        IsDeleted = false,
                        DeletedAt = null,
                        UpdatedAt = now
                    };
                    var copyRevId = SyncCanonical.ComputeSha256Hex($"copy-rev|{_identity.VaultId}|{entityId}|{src.RevisionId}")[..32];
                    var copyHash = SyncCanonical.ComputePayloadHash(SyncRevisionKind.Put, SyncEntityType.Card, copyPayload, null);
                    var copyRev = new SyncRevision(
                        SyncProtocolConstants.SchemaVersion,
                        _identity.VaultId,
                        SyncEntityType.Card,
                        copyId,
                        copyRevId,
                        [],
                        $"auto-copy-{copyId}",
                        _identity.DeviceId,
                        now,
                        SyncRevisionKind.Put,
                        copyPayload,
                        null,
                        copyHash);

                    using (var rIns = _connection.CreateCommand())
                    {
                        rIns.Transaction = tx;
                        rIns.CommandText = """
                            INSERT OR IGNORE INTO Revisions (revision_id, vault_id, entity_type, entity_id, operation_id, device_id, kind, payload_json, payload_hash, created_at)
                            VALUES ($rid, $vid, $et, $eid, $op, $dev, $kind, $json, $hash, $cat);
                            """;
                        rIns.Parameters.AddWithValue("$rid", copyRev.RevisionId);
                        rIns.Parameters.AddWithValue("$vid", copyRev.VaultId);
                        rIns.Parameters.AddWithValue("$et", copyRev.EntityType.ToString());
                        rIns.Parameters.AddWithValue("$eid", copyRev.EntityId);
                        rIns.Parameters.AddWithValue("$op", copyRev.OperationId);
                        rIns.Parameters.AddWithValue("$dev", copyRev.DeviceId);
                        rIns.Parameters.AddWithValue("$kind", copyRev.Kind.ToString());
                        rIns.Parameters.AddWithValue("$json", JsonSerializer.Serialize(copyRev, SyncCanonical.JsonOptions));
                        rIns.Parameters.AddWithValue("$hash", copyRev.PayloadHash);
                        rIns.Parameters.AddWithValue("$cat", copyRev.CreatedAt.ToUniversalTime().ToString("O"));
                        rIns.ExecuteNonQuery();
                    }
                    if (copyPayload.AssetRefs is { Length: > 0 } refs)
                    {
                        for (var i = 0; i < refs.Length; i++)
                        {
                            var a = refs[i];
                            using var aIns = _connection.CreateCommand();
                            aIns.Transaction = tx;
                            aIns.CommandText = """
                                INSERT OR IGNORE INTO RevisionAssets (revision_id, sha256, sort_order, relative_path, extension, byte_length)
                                VALUES ($rid, $sha, $ord, $rel, $ext, $len);
                                """;
                            aIns.Parameters.AddWithValue("$rid", copyRev.RevisionId);
                            aIns.Parameters.AddWithValue("$sha", a.Sha256.ToLowerInvariant());
                            aIns.Parameters.AddWithValue("$ord", i);
                            aIns.Parameters.AddWithValue("$rel", a.RelativePath);
                            aIns.Parameters.AddWithValue("$ext", a.Extension);
                            aIns.Parameters.AddWithValue("$len", a.ByteLength);
                            aIns.ExecuteNonQuery();
                        }
                    }
                    using (var hIns = _connection.CreateCommand())
                    {
                        hIns.Transaction = tx;
                        hIns.CommandText = "INSERT OR REPLACE INTO Heads (entity_type, entity_id, revision_id) VALUES ('Card', $eid, $rid);";
                        hIns.Parameters.AddWithValue("$eid", copyId);
                        hIns.Parameters.AddWithValue("$rid", copyRev.RevisionId);
                        hIns.ExecuteNonQuery();
                    }
                    using (var oIns = _connection.CreateCommand())
                    {
                        oIns.Transaction = tx;
                        oIns.CommandText = "INSERT OR IGNORE INTO Outbox (revision_id, stage, enqueued_at) VALUES ($rid, 'queued', $at);";
                        oIns.Parameters.AddWithValue("$rid", copyRev.RevisionId);
                        oIns.Parameters.AddWithValue("$at", now.ToUniversalTime().ToString("O"));
                        oIns.ExecuteNonQuery();
                    }
                    ProjectRevisionNoLock(copyRev, tx);
                    createdIds.Add(copyId);
                }

                // 若 Remove 遇到多分支（编辑+删除、双端同时删除等），生成覆盖全部有效分支的确定性合并 Remove 修订并发布，确保新设备 C 仅凭云端即可收敛到单一 Remove 头。
                if (removes.Count > 0 && effectiveRevs.Count > 1 && string.Equals(entityType, SyncEntityType.Card.ToString(), StringComparison.Ordinal))
                {
                    var allParents = effectiveRevs.Select(r => r.RevisionId).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                    var mergeRevId = SyncCanonical.ComputeSha256Hex($"merge-rem|{_identity.VaultId}|{entityId}|{string.Join(",", allParents)}")[..32];
                    var mergeHash = SyncCanonical.ComputePayloadHash(SyncRevisionKind.Remove, SyncEntityType.Card, null, null);
                    var mergeRev = new SyncRevision(
                        SyncProtocolConstants.SchemaVersion,
                        _identity.VaultId,
                        SyncEntityType.Card,
                        entityId,
                        mergeRevId,
                        allParents,
                        $"auto-merge-rem-{mergeRevId[..12]}",
                        _identity.DeviceId,
                        now,
                        SyncRevisionKind.Remove,
                        null,
                        null,
                        mergeHash);

                    using (var rIns = _connection.CreateCommand())
                    {
                        rIns.Transaction = tx;
                        rIns.CommandText = """
                            INSERT OR IGNORE INTO Revisions (revision_id, vault_id, entity_type, entity_id, operation_id, device_id, kind, payload_json, payload_hash, created_at)
                            VALUES ($rid, $vid, $et, $eid, $op, $dev, $kind, $json, $hash, $cat);
                            """;
                        rIns.Parameters.AddWithValue("$rid", mergeRev.RevisionId);
                        rIns.Parameters.AddWithValue("$vid", mergeRev.VaultId);
                        rIns.Parameters.AddWithValue("$et", mergeRev.EntityType.ToString());
                        rIns.Parameters.AddWithValue("$eid", mergeRev.EntityId);
                        rIns.Parameters.AddWithValue("$op", mergeRev.OperationId);
                        rIns.Parameters.AddWithValue("$dev", mergeRev.DeviceId);
                        rIns.Parameters.AddWithValue("$kind", mergeRev.Kind.ToString());
                        rIns.Parameters.AddWithValue("$json", JsonSerializer.Serialize(mergeRev, SyncCanonical.JsonOptions));
                        rIns.Parameters.AddWithValue("$hash", mergeRev.PayloadHash);
                        rIns.Parameters.AddWithValue("$cat", mergeRev.CreatedAt.ToUniversalTime().ToString("O"));
                        rIns.ExecuteNonQuery();
                    }
                    foreach (var pid in allParents)
                    {
                        using var pIns = _connection.CreateCommand();
                        pIns.Transaction = tx;
                        pIns.CommandText = "INSERT OR IGNORE INTO Parents (revision_id, parent_id) VALUES ($rid, $pid);";
                        pIns.Parameters.AddWithValue("$rid", mergeRev.RevisionId);
                        pIns.Parameters.AddWithValue("$pid", pid);
                        pIns.ExecuteNonQuery();
                    }
                    using (var oIns = _connection.CreateCommand())
                    {
                        oIns.Transaction = tx;
                        oIns.CommandText = "INSERT OR IGNORE INTO Outbox (revision_id, stage, enqueued_at) VALUES ($rid, 'queued', $at);";
                        oIns.Parameters.AddWithValue("$rid", mergeRev.RevisionId);
                        oIns.Parameters.AddWithValue("$at", now.ToUniversalTime().ToString("O"));
                        oIns.ExecuteNonQuery();
                    }
                    primaryWinner = mergeRev;
                }

                // 若被选为副本或被 Remove/Trash 取代的本机未发修订仍在 Outbox，移出以免再次对原卡产生冲突。
                foreach (var rev in effectiveRevs)
                {
                    if (!string.Equals(rev.RevisionId, primaryWinner.RevisionId, StringComparison.Ordinal) && outboxSet.Contains(rev.RevisionId))
                    {
                        using var delOut = _connection.CreateCommand();
                        delOut.Transaction = tx;
                        delOut.CommandText = "DELETE FROM Outbox WHERE revision_id = $rid;";
                        delOut.Parameters.AddWithValue("$rid", rev.RevisionId);
                        delOut.ExecuteNonQuery();
                    }
                }

                // 更新原卡唯一头与投影，清除 ConflictSets 记录。
                ReplaceHeadsAndProjectNoLock(entityType, entityId, primaryWinner, tx);
                DeleteConflictRowsNoLock(entityType, entityId, tx);
                if (string.Equals(entityType, SyncEntityType.Card.ToString(), StringComparison.Ordinal) &&
                    primaryWinner.Kind == SyncRevisionKind.Remove)
                {
                    // 仅记录最终被 Remove 胜出的原卡 ID，不涉及任何派生的冲突副本。
                    (removedCardIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(entityId);
                }
                resolved++;
            }

            List<string>? confirmedRemovedCardIds = null;
            if (removedCardIds != null)
            {
                foreach (var cardId in removedCardIds)
                {
                    if (IsCardRemovedNoLock(cardId, tx))
                        (confirmedRemovedCardIds ??= []).Add(cardId);
                }
            }

            tx.Commit();
            DeleteLocalCardHistories(confirmedRemovedCardIds);
            return new(resolved, createdIds.Count, 0, [.. createdIds]);
        }
    }

    /// <summary>收集指定修订集合的全部可达祖先的可读内容签名（忽略置顶、归档、时间），用于删除冲突避免把未改/仅置顶/仅归档误存为副本。</summary>
    private HashSet<string> CollectAncestorContentSignaturesNoLock(IEnumerable<string> startRevIds, SqliteTransaction tx)
    {
        var sigs = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(startRevIds);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!visited.Add(cur)) continue;
            var rev = ReadRevisionInternal(cur, tx);
            if (rev?.Card != null)
                sigs.Add(ComputeContentSignature(rev.Card));
            using var pCmd = _connection.CreateCommand();
            pCmd.Transaction = tx;
            pCmd.CommandText = "SELECT parent_id FROM Parents WHERE revision_id = $rid;";
            pCmd.Parameters.AddWithValue("$rid", cur);
            using var pr = pCmd.ExecuteReader();
            while (pr.Read())
            {
                var pid = pr.GetString(0);
                if (!visited.Contains(pid)) queue.Enqueue(pid);
            }
        }
        return sigs;
    }

    private static string ComputeContentSignature(CardSyncPayload card)
    {
        var assetKey = string.Join(",", card.AssetRefs.Select(a => $"{a.Sha256.ToLowerInvariant()}:{a.ByteLength}"));
        var attKey = string.Join(",", card.Attachments);
        return SyncCanonical.ComputeSha256Hex($"sig:v1|{card.Content}|{card.SourceTitle}|{attKey}|{assetKey}");
    }

    private static List<SyncRevision> DeduplicateByContent(List<SyncRevision> revs)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<SyncRevision>();
        foreach (var r in revs)
        {
            if (r.Card == null) continue;
            var sig = ComputeContentSignature(r.Card);
            if (seen.Add(sig)) result.Add(r);
        }
        return result;
    }

    private List<string> FilterMaximalTipsNoLock(List<string> headIds, SqliteTransaction tx)
    {
        var distinct = headIds.Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count <= 1) return distinct;

        // 对每个 head 计算其全部祖先集合（BFS），剔除出现在其他 head 祖先集合中的节点。
        var ancestorsOf = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var id in distinct)
        {
            var anc = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            queue.Enqueue(id);
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT parent_id FROM Parents WHERE revision_id = $rid;";
                cmd.Parameters.AddWithValue("$rid", cur);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var pid = r.GetString(0);
                    if (anc.Add(pid)) queue.Enqueue(pid);
                }
            }
            ancestorsOf[id] = anc;
        }

        return distinct.Where(id => !distinct.Any(other => other != id && ancestorsOf[other].Contains(id))).ToList();
    }

    private bool RevisionEntityExistsNoLock(string entityId, SqliteTransaction tx)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM Revisions WHERE entity_type = 'Card' AND entity_id = $eid LIMIT 1;";
        cmd.Parameters.AddWithValue("$eid", entityId);
        return cmd.ExecuteScalar() != null;
    }

    private void ReplaceHeadsAndProjectNoLock(string entityType, string entityId, SyncRevision winner, SqliteTransaction tx)
    {
        using (var del = _connection.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM Heads WHERE entity_type = $et AND entity_id = $eid;";
            del.Parameters.AddWithValue("$et", entityType);
            del.Parameters.AddWithValue("$eid", entityId);
            del.ExecuteNonQuery();
        }
        using (var ins = _connection.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO Heads (entity_type, entity_id, revision_id) VALUES ($et, $eid, $rid);";
            ins.Parameters.AddWithValue("$et", entityType);
            ins.Parameters.AddWithValue("$eid", entityId);
            ins.Parameters.AddWithValue("$rid", winner.RevisionId);
            ins.ExecuteNonQuery();
        }
        ProjectRevisionNoLock(winner, tx);
    }

    private void DeleteConflictRowsNoLock(string entityType, string entityId, SqliteTransaction tx)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM ConflictSets WHERE entity_type = $et AND entity_id = $eid;";
        cmd.Parameters.AddWithValue("$et", entityType);
        cmd.Parameters.AddWithValue("$eid", entityId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>标记指定冲突已由用户核对解决。</summary>
    public void ResolveConflictSet(string conflictId)
    {
        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM ConflictSets WHERE conflict_id = $id;";
            cmd.Parameters.AddWithValue("$id", conflictId);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>标记指定完整性问题已修复并复核通过。</summary>
    public void ResolveIntegrityIssue(string issueId)
    {
        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE IntegrityIssues SET is_resolved = 1 WHERE issue_id = $id;";
            cmd.Parameters.AddWithValue("$id", issueId);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 读取本轮待发批次（短锁读取后立即释放）：保留原始 revisionId、parentIds、payloadHash 及引用图片 BLOB 字节。
    /// </summary>
    public PendingPublishBatch ReadPendingBatch(int maxItems = 100)
    {
        var revs = new List<SyncRevision>();
        string localStoreId;
        lock (_writeGate)
        {
            localStoreId = _identity.LocalStoreId;
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT revision_id FROM Outbox ORDER BY enqueued_at ASC, revision_id ASC LIMIT $lim;";
            cmd.Parameters.AddWithValue("$lim", Math.Max(1, maxItems));
            var ids = new List<string>();
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) ids.Add(reader.GetString(0));
            foreach (var id in ids)
            {
                var r = ReadRevisionInternal(id, null);
                if (r != null) revs.Add(r);
            }
        }

        var blobs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var rev in revs)
        {
            if (rev.Card?.AssetRefs == null) continue;
            foreach (var a in rev.Card.AssetRefs)
            {
                var sha = a.Sha256.ToLowerInvariant();
                if (blobs.ContainsKey(sha)) continue;
                var bytes = GetVerifiedBlob(sha);
                if (bytes == null || bytes.Length != a.ByteLength)
                    throw new InvalidDataException($"待发修订 {rev.RevisionId} 引用的图片缺失或损坏（{sha}），已中止上传");
                blobs[sha] = bytes;
            }
        }
        return new(localStoreId, Guid.NewGuid().ToString("N"), [.. revs], blobs);
    }

    /// <summary>在发布远端前持久化当次批号与阶段，供响应丢失时精确核查。</summary>
    public void MarkOutboxInFlight(string batchId, IReadOnlyList<string> revisionIds, string stage = "publishing")
    {
        if (revisionIds.Count == 0) return;
        lock (_writeGate)
        {
            using var tx = _connection.BeginTransaction();
            foreach (var id in revisionIds)
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE Outbox SET batch_id = $bid, stage = $st WHERE revision_id = $rid;";
                cmd.Parameters.AddWithValue("$bid", batchId);
                cmd.Parameters.AddWithValue("$st", stage);
                cmd.Parameters.AddWithValue("$rid", id);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>
    /// 原子应用已验证的远端批次：严格校验本库身份、载荷摘要、图片字节；保留原始 revisionId；
    /// 重复投递幂等且绝不重新入队；并发编辑及删除撞编辑均保留分支并写入 ConflictSets。
    /// </summary>
    public (int AppliedCount, int ConflictCount) ApplyRemoteBatch(
        string expectedVaultId,
        string expectedAccountFingerprint,
        SyncCommit commit,
        IReadOnlyList<SyncRevision> revisions,
        IReadOnlyDictionary<string, byte[]> verifiedBlobs)
    {
        var commitHash = SyncCanonical.ComputeSha256Hex(JsonSerializer.SerializeToUtf8Bytes(commit, SyncCanonical.JsonOptions));
        lock (_writeGate)
        {
            if (!string.Equals(_identity.VaultId, expectedVaultId, StringComparison.Ordinal) ||
                !string.Equals(_identity.AccountFingerprint, expectedAccountFingerprint, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("远端批次所属账号或云库与当前资料库不匹配，已拒绝应用");
            }

            // 预校验全部修订摘要与引用图片字节（允许已彻底删除卡片的 v2 最小指针跳过正文校验）。
            foreach (var rev in revisions)
            {
                if (!string.Equals(rev.VaultId, expectedVaultId, StringComparison.Ordinal))
                    throw new InvalidDataException($"远端修订 {rev.RevisionId} 的 vaultId 不匹配");
                var isDeletedPointer = rev.EntityType == SyncEntityType.Card && rev.Kind != SyncRevisionKind.Remove && rev.Card == null;
                if (isDeletedPointer) continue;
                var computed = SyncCanonical.ComputePayloadHash(rev.Kind, rev.EntityType, rev.Card, rev.PinTag);
                if (!string.Equals(computed, rev.PayloadHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"远端修订 {rev.RevisionId} 载荷摘要校验失败");
                if (rev.Card?.AssetRefs != null)
                {
                    foreach (var a in rev.Card.AssetRefs)
                    {
                        var sha = a.Sha256.ToLowerInvariant();
                        if (!verifiedBlobs.TryGetValue(sha, out var b) || b.Length != a.ByteLength || !SyncCanonical.VerifySha256(b, sha))
                        {
                            var local = ReadBlobNoLock(sha);
                            if (local == null || local.Length != a.ByteLength || !SyncCanonical.VerifySha256(local, sha))
                                throw new InvalidDataException($"远端修订 {rev.RevisionId} 引用图片缺失或摘要不符：{sha}");
                        }
                    }
                }
            }

            using var tx = _connection.BeginTransaction();
            int applied = 0, conflicts = 0;

            // 1. 幂等写入已校验图片 BLOB。
            foreach (var (sha, bytes) in verifiedBlobs)
            {
                using var bCmd = _connection.CreateCommand();
                bCmd.Transaction = tx;
                bCmd.CommandText = "INSERT OR IGNORE INTO Blobs (sha256, byte_length, extension, content, created_at) VALUES ($sha, $len, $ext, $bytes, $cat);";
                bCmd.Parameters.AddWithValue("$sha", sha.ToLowerInvariant());
                bCmd.Parameters.AddWithValue("$len", bytes.Length);
                bCmd.Parameters.AddWithValue("$ext", ".png");
                bCmd.Parameters.AddWithValue("$bytes", bytes);
                bCmd.Parameters.AddWithValue("$cat", DateTimeOffset.UtcNow.ToString("O"));
                bCmd.ExecuteNonQuery();
            }

            // 2. 应用每条远端修订（保留原始 revisionId，不写入 Outbox）。
            HashSet<string>? removedCardIds = null;
            foreach (var rev in revisions.OrderBy(r => r.CreatedAt))
            {
                using var existCmd = _connection.CreateCommand();
                existCmd.Transaction = tx;
                existCmd.CommandText = "SELECT payload_hash FROM Revisions WHERE revision_id = $rid;";
                existCmd.Parameters.AddWithValue("$rid", rev.RevisionId);
                var existingHash = existCmd.ExecuteScalar() as string;
                if (existingHash != null)
                {
                    if (!string.Equals(existingHash, rev.PayloadHash, StringComparison.OrdinalIgnoreCase))
                    {
                        // 已导入旧 SQLite 的删除记录可能仍有正文，仅接受同一条 Remove 去除正文后的摘要变化。
                        var old = ReadRevisionInternal(rev.RevisionId, tx);
                        if (old?.Kind != SyncRevisionKind.Remove || rev.Kind != SyncRevisionKind.Remove ||
                            old.EntityId != rev.EntityId || old.VaultId != rev.VaultId ||
                            CloudLayout.NormalizeRemoval(old).PayloadHash != rev.PayloadHash)
                            throw new InvalidOperationException($"远端修订 ID 冲突且摘要不同：{rev.RevisionId}");
                    }
                    // 重复投递幂等跳过，绝不重新入队。
                    continue;
                }

                // 读取当前实体头部修订集合，判断快进或并发分支。
                var currentHeads = new List<string>();
                using (var hCmd = _connection.CreateCommand())
                {
                    hCmd.Transaction = tx;
                    hCmd.CommandText = "SELECT revision_id FROM Heads WHERE entity_type = $et AND entity_id = $eid;";
                    hCmd.Parameters.AddWithValue("$et", rev.EntityType.ToString());
                    hCmd.Parameters.AddWithValue("$eid", rev.EntityId);
                    using var hr = hCmd.ExecuteReader();
                    while (hr.Read()) currentHeads.Add(hr.GetString(0));
                }

                var isFastForward = currentHeads.Count == 0 ||
                                    currentHeads.All(h => rev.ParentIds.Contains(h, StringComparer.Ordinal)) ||
                                    (rev.EntityType == SyncEntityType.Card && rev.Kind != SyncRevisionKind.Remove && rev.Card == null && currentHeads.Count > 0);
                // 写入原始修订与父关系（InsertRevisionAndProjectInternal 会写入 CurrentCards；若并发冲突我们手动控制投影）。
                using (var rIns = _connection.CreateCommand())
                {
                    rIns.Transaction = tx;
                    rIns.CommandText = """
                        INSERT INTO Revisions (revision_id, vault_id, entity_type, entity_id, operation_id, device_id, kind, payload_json, payload_hash, created_at)
                        VALUES ($rid, $vid, $et, $eid, $op, $dev, $kind, $json, $hash, $cat);
                        """;
                    rIns.Parameters.AddWithValue("$rid", rev.RevisionId);
                    rIns.Parameters.AddWithValue("$vid", rev.VaultId);
                    rIns.Parameters.AddWithValue("$et", rev.EntityType.ToString());
                    rIns.Parameters.AddWithValue("$eid", rev.EntityId);
                    rIns.Parameters.AddWithValue("$op", rev.OperationId);
                    rIns.Parameters.AddWithValue("$dev", rev.DeviceId);
                    rIns.Parameters.AddWithValue("$kind", rev.Kind.ToString());
                    rIns.Parameters.AddWithValue("$json", JsonSerializer.Serialize(rev, SyncCanonical.JsonOptions));
                    rIns.Parameters.AddWithValue("$hash", rev.PayloadHash);
                    rIns.Parameters.AddWithValue("$cat", rev.CreatedAt.ToString("O"));
                    rIns.ExecuteNonQuery();
                }

                foreach (var pid in rev.ParentIds.Distinct(StringComparer.Ordinal))
                {
                    using var pIns = _connection.CreateCommand();
                    pIns.Transaction = tx;
                    pIns.CommandText = "INSERT OR IGNORE INTO Parents (revision_id, parent_id) VALUES ($rid, $pid);";
                    pIns.Parameters.AddWithValue("$rid", rev.RevisionId);
                    pIns.Parameters.AddWithValue("$pid", pid);
                    pIns.ExecuteNonQuery();
                }

                if (rev.Card?.AssetRefs is { Length: > 0 } refs)
                {
                    for (var i = 0; i < refs.Length; i++)
                    {
                        var a = refs[i];
                        using var aIns = _connection.CreateCommand();
                        aIns.Transaction = tx;
                        aIns.CommandText = """
                            INSERT OR IGNORE INTO RevisionAssets (revision_id, sha256, sort_order, relative_path, extension, byte_length)
                            VALUES ($rid, $sha, $ord, $rel, $ext, $len);
                            """;
                        aIns.Parameters.AddWithValue("$rid", rev.RevisionId);
                        aIns.Parameters.AddWithValue("$sha", a.Sha256.ToLowerInvariant());
                        aIns.Parameters.AddWithValue("$ord", i);
                        aIns.Parameters.AddWithValue("$rel", a.RelativePath);
                        aIns.Parameters.AddWithValue("$ext", a.Extension);
                        aIns.Parameters.AddWithValue("$len", a.ByteLength);
                        aIns.ExecuteNonQuery();
                    }
                }

                if (isFastForward)
                {
                    using (var delH = _connection.CreateCommand())
                    {
                        delH.Transaction = tx;
                        delH.CommandText = "DELETE FROM Heads WHERE entity_type = $et AND entity_id = $eid;";
                        delH.Parameters.AddWithValue("$et", rev.EntityType.ToString());
                        delH.Parameters.AddWithValue("$eid", rev.EntityId);
                        delH.ExecuteNonQuery();
                    }
                    using (var insH = _connection.CreateCommand())
                    {
                        insH.Transaction = tx;
                        insH.CommandText = "INSERT INTO Heads (entity_type, entity_id, revision_id) VALUES ($et, $eid, $rid);";
                        insH.Parameters.AddWithValue("$et", rev.EntityType.ToString());
                        insH.Parameters.AddWithValue("$eid", rev.EntityId);
                        insH.Parameters.AddWithValue("$rid", rev.RevisionId);
                        insH.ExecuteNonQuery();
                    }
                    ProjectRevisionNoLock(rev, tx);
                    if (rev.EntityType == SyncEntityType.Card)
                    {
                        if (rev.Kind == SyncRevisionKind.Remove)
                            (removedCardIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(rev.EntityId);
                        else
                            removedCardIds?.Remove(rev.EntityId);
                    }
                }
                else
                {
                    // 并发冲突：保留全部头部分支（绝不覆盖当前本地编辑），写入 ConflictSets 提示人工核对。
                    if (rev.EntityType == SyncEntityType.Card)
                        removedCardIds?.Remove(rev.EntityId);
                    using (var insH = _connection.CreateCommand())
                    {
                        insH.Transaction = tx;
                        insH.CommandText = "INSERT OR IGNORE INTO Heads (entity_type, entity_id, revision_id) VALUES ($et, $eid, $rid);";
                        insH.Parameters.AddWithValue("$et", rev.EntityType.ToString());
                        insH.Parameters.AddWithValue("$eid", rev.EntityId);
                        insH.Parameters.AddWithValue("$rid", rev.RevisionId);
                        insH.ExecuteNonQuery();
                    }
                    var allTips = currentHeads.Append(rev.RevisionId).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                    var hasDelete = rev.Kind is SyncRevisionKind.Trash or SyncRevisionKind.Remove ||
                                    currentHeads.Any(h => ReadRevisionKindNoLock(h, tx) is SyncRevisionKind.Trash or SyncRevisionKind.Remove);
                    var cid = $"cf-{rev.EntityType}-{rev.EntityId}";
                    using (var cIns = _connection.CreateCommand())
                    {
                        cIns.Transaction = tx;
                        cIns.CommandText = """
                            INSERT OR REPLACE INTO ConflictSets (conflict_id, entity_type, entity_id, tip_ids_json, has_delete_intent, detected_at)
                            VALUES ($cid, $et, $eid, $tips, $del, $at);
                            """;
                        cIns.Parameters.AddWithValue("$cid", cid);
                        cIns.Parameters.AddWithValue("$et", rev.EntityType.ToString());
                        cIns.Parameters.AddWithValue("$eid", rev.EntityId);
                        cIns.Parameters.AddWithValue("$tips", JsonSerializer.Serialize(allTips, SyncCanonical.JsonOptions));
                        cIns.Parameters.AddWithValue("$del", hasDelete ? 1 : 0);
                        cIns.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
                        cIns.ExecuteNonQuery();
                    }
                    conflicts++;
                }
                applied++;
            }

            // 3. 记录 Inbound 与推进游标。
            using (var inCmd = _connection.CreateCommand())
            {
                inCmd.Transaction = tx;
                inCmd.CommandText = "INSERT OR REPLACE INTO Inbound (seq, commit_hash, prev_hash, applied_at) VALUES ($seq, $hash, $prev, $at);";
                inCmd.Parameters.AddWithValue("$seq", commit.Seq);
                inCmd.Parameters.AddWithValue("$hash", commitHash);
                inCmd.Parameters.AddWithValue("$prev", commit.PrevCommitHash);
                inCmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
                inCmd.ExecuteNonQuery();
            }

            using (var cpCmd = _connection.CreateCommand())
            {
                cpCmd.Transaction = tx;
                cpCmd.CommandText = """
                    INSERT INTO Checkpoints (id, verified_cursor_seq, verified_last_hash, highest_seen_seq, last_verified_at, deep_check_from_seq, deep_check_to_seq, deep_check_at)
                    VALUES (1, $seq, $hash, $seq, NULL, 0, 0, NULL)
                    ON CONFLICT(id) DO UPDATE SET
                        verified_cursor_seq = CASE WHEN excluded.verified_cursor_seq >= Checkpoints.verified_cursor_seq THEN excluded.verified_cursor_seq ELSE Checkpoints.verified_cursor_seq END,
                        verified_last_hash = CASE WHEN excluded.verified_cursor_seq >= Checkpoints.verified_cursor_seq THEN excluded.verified_last_hash ELSE Checkpoints.verified_last_hash END,
                        highest_seen_seq = CASE WHEN excluded.highest_seen_seq > Checkpoints.highest_seen_seq THEN excluded.highest_seen_seq ELSE Checkpoints.highest_seen_seq END;
                    """;
                cpCmd.Parameters.AddWithValue("$seq", commit.Seq);
                cpCmd.Parameters.AddWithValue("$hash", commitHash);
                cpCmd.ExecuteNonQuery();
            }

            List<string>? confirmedRemovedCardIds = null;
            if (removedCardIds != null)
            {
                foreach (var cardId in removedCardIds)
                {
                    if (IsCardRemovedNoLock(cardId, tx))
                        (confirmedRemovedCardIds ??= []).Add(cardId);
                }
            }

            tx.Commit();
            DeleteLocalCardHistories(confirmedRemovedCardIds);
            return (applied, conflicts);
        }
    }

    /// <summary>
    /// 远端提交完整回读确认后，仅删除当次已确认的原始 revisionId（期间新增编辑不受影响）并推进游标。
    /// </summary>
    public void AcknowledgePublished(
        string localStoreId,
        string batchId,
        long publishedSeq,
        string publishedCommitHash,
        string prevCommitHash,
        IReadOnlyList<string> publishedRevisionIds,
        bool markVerifiedTime)
    {
        lock (_writeGate)
        {
            if (!string.Equals(_identity.LocalStoreId, localStoreId, StringComparison.Ordinal))
                throw new InvalidOperationException("当前活动库已切换，拒绝消费旧会话的发布确认");

            using var tx = _connection.BeginTransaction();
            foreach (var rid in publishedRevisionIds)
            {
                using var del = _connection.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM Outbox WHERE revision_id = $rid;";
                del.Parameters.AddWithValue("$rid", rid);
                del.ExecuteNonQuery();
            }

            using (var inCmd = _connection.CreateCommand())
            {
                inCmd.Transaction = tx;
                inCmd.CommandText = "INSERT OR REPLACE INTO Inbound (seq, commit_hash, prev_hash, applied_at) VALUES ($seq, $hash, $prev, $at);";
                inCmd.Parameters.AddWithValue("$seq", publishedSeq);
                inCmd.Parameters.AddWithValue("$hash", publishedCommitHash);
                inCmd.Parameters.AddWithValue("$prev", prevCommitHash);
                inCmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
                inCmd.ExecuteNonQuery();
            }

            var verifiedAt = markVerifiedTime ? DateTimeOffset.UtcNow.ToString("O") : (object)DBNull.Value;
            using (var cpCmd = _connection.CreateCommand())
            {
                cpCmd.Transaction = tx;
                cpCmd.CommandText = """
                    INSERT INTO Checkpoints (id, verified_cursor_seq, verified_last_hash, highest_seen_seq, last_verified_at, deep_check_from_seq, deep_check_to_seq, deep_check_at)
                    VALUES (1, $seq, $hash, $seq, $vat, 0, 0, NULL)
                    ON CONFLICT(id) DO UPDATE SET
                        verified_cursor_seq = CASE WHEN excluded.verified_cursor_seq >= Checkpoints.verified_cursor_seq THEN excluded.verified_cursor_seq ELSE Checkpoints.verified_cursor_seq END,
                        verified_last_hash = CASE WHEN excluded.verified_cursor_seq >= Checkpoints.verified_cursor_seq THEN excluded.verified_last_hash ELSE Checkpoints.verified_last_hash END,
                        highest_seen_seq = CASE WHEN excluded.highest_seen_seq > Checkpoints.highest_seen_seq THEN excluded.highest_seen_seq ELSE Checkpoints.highest_seen_seq END,
                        last_verified_at = CASE WHEN excluded.last_verified_at IS NOT NULL THEN excluded.last_verified_at ELSE Checkpoints.last_verified_at END;
                    """;
                cpCmd.Parameters.AddWithValue("$seq", publishedSeq);
                cpCmd.Parameters.AddWithValue("$hash", publishedCommitHash);
                cpCmd.Parameters.AddWithValue("$vat", verifiedAt);
                cpCmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>在无待发、无冲突、无异常时更新上次完整核验时间。</summary>
    public void TouchVerifiedTimestamp()
    {
        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Checkpoints (id, verified_cursor_seq, verified_last_hash, highest_seen_seq, last_verified_at, deep_check_from_seq, deep_check_to_seq, deep_check_at)
                VALUES (1, 0, '', 0, $at, 0, 0, NULL)
                ON CONFLICT(id) DO UPDATE SET last_verified_at = excluded.last_verified_at;
                """;
            cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    private byte[]? ReadBlobNoLock(string sha256)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT content FROM Blobs WHERE sha256 = $sha;";
        cmd.Parameters.AddWithValue("$sha", sha256.ToLowerInvariant());
        return cmd.ExecuteScalar() as byte[];
    }

    private SyncRevisionKind? ReadRevisionKindNoLock(string revisionId, SqliteTransaction tx)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT kind FROM Revisions WHERE revision_id = $rid;";
        cmd.Parameters.AddWithValue("$rid", revisionId);
        var raw = cmd.ExecuteScalar() as string;
        return Enum.TryParse<SyncRevisionKind>(raw, out var k) ? k : null;
    }

    private void ProjectRevisionNoLock(SyncRevision rev, SqliteTransaction tx)
    {
        if (rev.EntityType == SyncEntityType.Card)
        {
            if (rev.Kind == SyncRevisionKind.Remove)
            {
                using var del = _connection.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM CurrentCards WHERE card_id = $id;";
                del.Parameters.AddWithValue("$id", rev.EntityId);
                del.ExecuteNonQuery();
            }
            else if (rev.Card != null)
            {
                var tags = NoteMarkdownParser.ExtractTags(rev.Card.Content);
                var (hasTodo, hasUnfinished, hasCode) = NoteMarkdownParser.AnalyzeFeatures(rev.Card.Content);
                using var up = _connection.CreateCommand();
                up.Transaction = tx;
                up.CommandText = """
                    INSERT OR REPLACE INTO CurrentCards
                    (card_id, revision_id, content, attachments_json, tags_json, source_title, is_pinned, is_archived, is_deleted, has_todo, has_unfinished_todo, has_code_block, created_at, updated_at, deleted_at)
                    VALUES ($id, $rid, $content, $att, $tags, $src, $pin, $arch, $del, $todo, $utodo, $code, $cat, $uat, $dat);
                    """;
                up.Parameters.AddWithValue("$id", rev.EntityId);
                up.Parameters.AddWithValue("$rid", rev.RevisionId);
                up.Parameters.AddWithValue("$content", rev.Card.Content);
                up.Parameters.AddWithValue("$att", JsonSerializer.Serialize(rev.Card.Attachments, SyncCanonical.JsonOptions));
                up.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(tags, SyncCanonical.JsonOptions));
                up.Parameters.AddWithValue("$src", rev.Card.SourceTitle);
                up.Parameters.AddWithValue("$pin", rev.Card.IsPinned ? 1 : 0);
                up.Parameters.AddWithValue("$arch", rev.Card.IsArchived ? 1 : 0);
                up.Parameters.AddWithValue("$del", rev.Card.IsDeleted ? 1 : 0);
                up.Parameters.AddWithValue("$todo", hasTodo ? 1 : 0);
                up.Parameters.AddWithValue("$utodo", hasUnfinished ? 1 : 0);
                up.Parameters.AddWithValue("$code", hasCode ? 1 : 0);
                up.Parameters.AddWithValue("$cat", rev.Card.CreatedAt.ToString("O"));
                up.Parameters.AddWithValue("$uat", rev.Card.UpdatedAt.ToString("O"));
                up.Parameters.AddWithValue("$dat", rev.Card.DeletedAt?.ToString("O") ?? (object)DBNull.Value);
                up.ExecuteNonQuery();
            }
        }
        else if (rev.EntityType == SyncEntityType.PinTag && rev.PinTag != null)
        {
            using var up = _connection.CreateCommand();
            up.Transaction = tx;
            up.CommandText = "INSERT OR REPLACE INTO TagPins (tag_key, display_tag, is_pinned, revision_id) VALUES ($k, $d, $p, $rid);";
            up.Parameters.AddWithValue("$k", rev.PinTag.Tag.ToLowerInvariant());
            up.Parameters.AddWithValue("$d", rev.PinTag.Tag);
            up.Parameters.AddWithValue("$p", rev.PinTag.IsPinned ? 1 : 0);
            up.Parameters.AddWithValue("$rid", rev.RevisionId);
            up.ExecuteNonQuery();
        }
    }

    public void RecordQuarantine(string quarantineId, string kind, string detail, string? rawJson = null)
    {
        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO Quarantine (quarantine_id, kind, detail, raw_json, created_at)
                VALUES ($id, $k, $d, $r, $at)
                """;
            cmd.Parameters.AddWithValue("$id", quarantineId);
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$d", detail);
            cmd.Parameters.AddWithValue("$r", (object?)rawJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    public QuarantineItem[] GetQuarantineItems()
    {
        lock (_writeGate)
        {
            var list = new List<QuarantineItem>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT quarantine_id, kind, detail, raw_json, created_at FROM Quarantine ORDER BY created_at DESC";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new QuarantineItem(
                    r.GetString(0), r.GetString(1), r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3),
                    DateTimeOffset.Parse(r.GetString(4))));
            }
            return [.. list];
        }
    }

    public sealed record SqliteBackupManifest(
        int Schema,
        string BackupId,
        string LocalStoreId,
        string Reason,
        bool IsProtected,
        DateTimeOffset CreatedAt,
        int CardCount,
        int BlobCount,
        long DbByteLength,
        string DbSha256);

    public sealed record SqliteBackupResult(
        bool Success,
        string? BackupDirectory,
        SqliteBackupManifest? Manifest,
        string? ErrorMessage = null);

    /// <summary>
    /// 使用 SQLite 在线备份 API 创建一致快照并校验；验证新备份成功后才按 7 份轮转日常快照。
    /// </summary>
    public SqliteBackupResult CreateOnlineBackupBundle(string backupRootDir, string reason, bool isProtected, int dailyKeepCount = 7)
    {
        try
        {
            var root = Path.GetFullPath(backupRootDir);
            Directory.CreateDirectory(root);
            var id = $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
            var folderName = isProtected ? $"protected-{reason}-{id}" : $"daily-{DateTimeOffset.UtcNow:yyyyMMdd}-{id}";
            var targetDir = Path.Combine(root, folderName);
            var tempDir = targetDir + ".tmp";
            Directory.CreateDirectory(tempDir);
            try
            {
                var dbOut = Path.Combine(tempDir, "notes.db");
                OnlineBackupTo(dbOut);
                File.WriteAllText(Path.Combine(tempDir, "library.marker"), _identity.LocalStoreId);

                var bytes = File.ReadAllBytes(dbOut);
                var sha = SyncCanonical.ComputeSha256Hex(bytes);
                var metrics = GetMetrics();
                int blobCount;
                lock (_writeGate)
                {
                    using var c = _connection.CreateCommand();
                    c.CommandText = "SELECT COUNT(*) FROM Blobs";
                    blobCount = Convert.ToInt32(c.ExecuteScalar());
                }

                var manifest = new SqliteBackupManifest(1, id, _identity.LocalStoreId, reason, isProtected, DateTimeOffset.UtcNow, metrics.ActiveCards + metrics.TrashCards, blobCount, bytes.Length, sha);
                File.WriteAllBytes(Path.Combine(tempDir, "sqlite-backup-manifest.json"), JsonSerializer.SerializeToUtf8Bytes(manifest, SyncCanonical.PrettyJsonOptions));

                // 隔离试开校验新备份后才替换正式备份目录与执行轮转。
                using (var check = new SqliteNoteLibrary(tempDir))
                {
                    if (!check.VerifyIntegrity(out var issues))
                        return new(false, null, null, $"新备份完整性校验失败：{string.Join("; ", issues)}");
                }

                Directory.Move(tempDir, targetDir);
                tempDir = "";
                if (!isProtected)
                {
                    var dailyDirs = Directory.EnumerateDirectories(root, "daily-*").OrderByDescending(Path.GetFileName, StringComparer.Ordinal).ToArray();
                    foreach (var old in dailyDirs.Skip(Math.Max(1, dailyKeepCount)))
                    {
                        try { Directory.Delete(old, recursive: true); } catch { }
                    }
                }
                return new(true, targetDir, manifest);
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempDir) && Directory.Exists(tempDir))
                    try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
        catch (Exception error)
        {
            return new(false, null, null, $"在线备份失败：{error.Message}");
        }
    }

    /// <summary>校验备份字节与完整性，并试还原到全新的独立空目录（零联网、不触碰在线库）。</summary>
    public static (bool Success, string Message, SqliteBackupManifest? Manifest, NoteCard[] Cards) VerifyAndTrialRestoreBackup(string backupDir, string isolatedTargetDir)
    {
        try
        {
            var manifestPath = Path.Combine(backupDir, "sqlite-backup-manifest.json");
            var dbPath = Path.Combine(backupDir, "notes.db");
            if (!File.Exists(manifestPath) || !File.Exists(dbPath))
                return (false, "备份清单或 notes.db 缺失", null, []);

            var manifest = JsonSerializer.Deserialize<SqliteBackupManifest>(File.ReadAllBytes(manifestPath), SyncCanonical.JsonOptions);
            if (manifest == null) return (false, "备份清单损坏", null, []);

            var bytes = File.ReadAllBytes(dbPath);
            if (bytes.Length != manifest.DbByteLength || !SyncCanonical.VerifySha256(bytes, manifest.DbSha256))
                return (false, "备份文件长度或 SHA-256 校验失败（疑似损坏或被篡改）", manifest, []);

            Directory.CreateDirectory(isolatedTargetDir);
            if (Directory.EnumerateFileSystemEntries(isolatedTargetDir).Any())
                return (false, "试还原目标目录必须为空", manifest, []);

            var dstDb = Path.Combine(isolatedTargetDir, "notes.db");
            File.Copy(dbPath, dstDb, overwrite: false);
            File.WriteAllText(Path.Combine(isolatedTargetDir, "library.marker"), manifest.LocalStoreId);

            using var probe = new SqliteNoteLibrary(isolatedTargetDir);
            if (!probe.VerifyIntegrity(out var issues))
                return (false, $"试还原库完整性失败：{string.Join("; ", issues)}", manifest, []);

            return (true, "备份校验并隔离试还原通过", manifest, probe.GetCurrentCards());
        }
        catch (Exception error)
        {
            return (false, $"试还原失败：{error.Message}", null, []);
        }
    }

    /// <summary>从已验证的备份中按指定卡片 ID 恢复为新卡片（逐字节校验引用图片 BLOB，单事务原子写入）。</summary>
    public (bool Success, string Message, int RestoredCount) RestoreSelectedCardsFromBackup(string backupDir, IReadOnlyList<string> cardIds)
    {
        if (cardIds.Count == 0) return (true, "已取消，未选择任何卡片", 0);
        try
        {
            var manifestPath = Path.Combine(backupDir, "sqlite-backup-manifest.json");
            var dbPath = Path.Combine(backupDir, "notes.db");
            if (!File.Exists(manifestPath) || !File.Exists(dbPath))
                return (false, "备份清单或 notes.db 缺失", 0);
            var manifest = JsonSerializer.Deserialize<SqliteBackupManifest>(File.ReadAllBytes(manifestPath), SyncCanonical.JsonOptions);
            if (manifest == null) return (false, "备份清单无效", 0);
            var dbBytes = File.ReadAllBytes(dbPath);
            if (dbBytes.Length != manifest.DbByteLength || !SyncCanonical.VerifySha256(dbBytes, manifest.DbSha256))
                return (false, "备份 SHA-256 校验失败，已中止恢复", 0);

            using var bakLib = new SqliteNoteLibrary(backupDir);
            var targetIdentity = Identity;
            var backupIdentity = bakLib.Identity;
            // 严格核对备份归属：禁止把其他账号或云库的备份恢复到当前资料库。
            if (!string.Equals(backupIdentity.AccountFingerprint, targetIdentity.AccountFingerprint, StringComparison.Ordinal) ||
                !string.Equals(backupIdentity.VaultId, targetIdentity.VaultId, StringComparison.Ordinal))
            {
                return (false, "备份所属账号或云库与当前资料库不匹配，已拒绝恢复", 0);
            }
            var idSet = cardIds.ToHashSet(StringComparer.Ordinal);
            var selected = bakLib.GetCurrentCards().Where(c => idSet.Contains(c.Id)).ToArray();
            if (selected.Length == 0) return (false, "备份中未找到所选卡片", 0);

            var batchId = Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;
            var commands = new List<NoteWriteCommand>();
            foreach (var card in selected)
            {
                var hist = bakLib.GetCardHistory(card.Id).FirstOrDefault();
                var assetRefs = hist?.Card?.AssetRefs ?? [];
                foreach (var a in assetRefs)
                {
                    var blob = bakLib.GetVerifiedBlob(a.Sha256);
                    if (blob == null || blob.Length != a.ByteLength)
                        return (false, $"备份中图片损坏或缺失（{a.RelativePath}），已中止恢复以避免破图", 0);
                    SaveBlob(blob, a.Extension);
                }
                var newId = Guid.NewGuid().ToString("N")[..12];
                var payload = new CardSyncPayload(card.Content, card.Attachments, assetRefs, $"{card.SourceTitle}（备份恢复）", now, now, false, false, false, null);
                commands.Add(new NoteWriteCommand($"{batchId}:{newId}", NoteCommandKind.PutCard, newId, [], payload, null, SyncRevisionKind.Put, now));
            }

            ExecuteBatch(commands);
            return (true, $"已校验图片并恢复 {commands.Count} 张卡片为新卡", commands.Count);
        }
        catch (Exception error)
        {
            return (false, $"恢复失败：{error.Message}", 0);
        }
    }

    /// <summary>沿用 NoteMarkdownParser 与 FuzzyMatcher 语义查询当前 SQLite 投影卡片。</summary>
    public NoteCard[] Query(NoteQuery? query = null)
    {
        query ??= new NoteQuery();
        var all = GetCurrentCards();
        IEnumerable<NoteCard> filtered = all.Where(card =>
        {
            if (query.Filter == NoteFilterKind.Trash) return card.IsDeleted;
            if (card.IsDeleted) return false;
            if (!string.IsNullOrWhiteSpace(query.Tag))
                return !card.IsArchived && card.Tags.Any(t => string.Equals(t, query.Tag, StringComparison.OrdinalIgnoreCase));
            return query.Filter switch
            {
                NoteFilterKind.Archived => card.IsArchived,
                NoteFilterKind.Untagged => !card.IsArchived && card.Tags.Length == 0,
                NoteFilterKind.Pinned => !card.IsArchived && card.IsPinned,
                NoteFilterKind.Todo => !card.IsArchived && card.HasUnfinishedTodo,
                NoteFilterKind.Image => !card.IsArchived && card.HasImage,
                NoteFilterKind.Code => !card.IsArchived && card.HasCodeBlock,
                _ => !card.IsArchived
            };
        });

        var text = query.Text?.Trim();
        if (!string.IsNullOrEmpty(text))
        {
            filtered = filtered.Where(c =>
                text.StartsWith('#') && text.Length > 1
                    ? c.Tags.Any(t => t.Contains(text[1..], StringComparison.OrdinalIgnoreCase))
                    : c.Content.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                      c.SourceTitle.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                      c.Tags.Any(t => t.Contains(text, StringComparison.OrdinalIgnoreCase)));
        }

        if (query.Filter == NoteFilterKind.Trash)
            return [.. filtered.OrderByDescending(c => c.DeletedAt ?? c.UpdatedAt)];

        var byPin = filtered.OrderByDescending(c => c.IsPinned);
        return query.Sort switch
        {
            NoteSortKind.CreatedDesc => [.. byPin.ThenByDescending(c => c.CreatedAt)],
            NoteSortKind.CreatedAsc => [.. byPin.ThenBy(c => c.CreatedAt)],
            NoteSortKind.WordCountDesc => [.. byPin.ThenByDescending(c => c.WordCount).ThenByDescending(c => c.UpdatedAt)],
            _ => [.. byPin.ThenByDescending(c => c.UpdatedAt).ThenByDescending(c => c.CreatedAt)]
        };
    }

    public NoteStats GetStats()
    {
        var cards = GetCurrentCards();
        int all = 0, untagged = 0, pinned = 0, todo = 0, image = 0, code = 0, archived = 0, trash = 0;
        foreach (var card in cards)
        {
            if (card.IsDeleted) { trash++; continue; }
            if (card.IsArchived) { archived++; continue; }
            all++;
            if (card.Tags.Length == 0) untagged++;
            if (card.IsPinned) pinned++;
            if (card.HasUnfinishedTodo) todo++;
            if (card.HasImage) image++;
            if (card.HasCodeBlock) code++;
        }
        return new NoteStats(all, untagged, pinned, todo, image, code, archived, trash);
    }

    public NoteTagCount[] GetTagCounts()
    {
        var cards = GetCurrentCards();
        var pinned = GetPinnedTags().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var display = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in cards)
        {
            if (card.IsDeleted || card.IsArchived) continue;
            foreach (var tag in card.Tags)
            {
                counts[tag] = counts.TryGetValue(tag, out var n) ? n + 1 : 1;
                display.TryAdd(tag, tag);
            }
        }
        return [.. counts
            .Select(p => new NoteTagCount(display[p.Key], p.Value, pinned.Contains(p.Key)))
            .OrderByDescending(i => i.IsPinned)
            .ThenByDescending(i => i.Count)
            .ThenBy(i => i.Tag, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>按附件相对路径（兼容旧 24 位哈希前缀命名）从 RevisionAssets 表定位完整 SHA-256 并返回已校验的 BLOB。</summary>
    public (byte[] Bytes, string Sha256, string Extension)? TryGetVerifiedBlobByPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        var normalized = relativePath.Replace('\\', '/');
        var candidates = new List<(string Sha256, string Extension, int ByteLength)>();
        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT ra.sha256, ra.extension, ra.byte_length
                FROM RevisionAssets ra
                INNER JOIN Revisions r ON r.revision_id = ra.revision_id
                WHERE REPLACE(ra.relative_path, '\', '/') = $rel COLLATE NOCASE
                ORDER BY r.created_at DESC;
                """;
            cmd.Parameters.AddWithValue("$rel", normalized);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                candidates.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
        }
        foreach (var c in candidates)
        {
            var blob = GetVerifiedBlob(c.Sha256);
            if (blob != null && blob.Length == c.ByteLength)
                return (blob, c.Sha256, c.Extension);
        }
        return null;
    }

    public string SaveBlob(byte[] bytes, string extension)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0) throw new ArgumentException("图片字节不能为空", nameof(bytes));
        var sha = SyncCanonical.ComputeSha256Hex(bytes);
        var ext = string.IsNullOrWhiteSpace(extension) ? ".png" : (extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant());

        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO Blobs (sha256, byte_length, extension, content, created_at)
                VALUES ($sha, $len, $ext, $bytes, $at)
                """;
            cmd.Parameters.AddWithValue("$sha", sha);
            cmd.Parameters.AddWithValue("$len", bytes.Length);
            cmd.Parameters.AddWithValue("$ext", ext);
            cmd.Parameters.AddWithValue("$bytes", bytes);
            cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        return sha;
    }

    public byte[]? GetVerifiedBlob(string sha256)
    {
        if (!SyncCanonical.IsValidSha256Hex(sha256)) return null;
        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT content, byte_length FROM Blobs WHERE sha256 = $sha";
            cmd.Parameters.AddWithValue("$sha", sha256.ToLowerInvariant());
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            var data = (byte[])reader[0];
            var expectedLen = reader.GetInt64(1);
            if (data.Length != expectedLen || !SyncCanonical.VerifySha256(data, sha256))
                return null;
            return data;
        }
    }

    public NoteCard[] GetCurrentCards()
    {
        lock (_writeGate)
        {
            var list = new List<NoteCard>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT card_id, content, attachments_json, tags_json, source_title, is_pinned, is_archived, is_deleted,
                       has_todo, has_unfinished_todo, has_code_block, created_at, updated_at, deleted_at
                FROM CurrentCards
                ORDER BY is_pinned DESC, updated_at DESC
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new NoteCard(
                    r.GetString(0),
                    r.GetString(1),
                    JsonSerializer.Deserialize<string[]>(r.GetString(3), SyncCanonical.JsonOptions) ?? [],
                    JsonSerializer.Deserialize<string[]>(r.GetString(2), SyncCanonical.JsonOptions) ?? [],
                    r.GetString(4),
                    r.GetInt32(5) == 1,
                    r.GetInt32(6) == 1,
                    DateTimeOffset.Parse(r.GetString(11)),
                    DateTimeOffset.Parse(r.GetString(12)),
                    r.GetInt32(8) == 1,
                    r.GetInt32(9) == 1,
                    r.GetInt32(10) == 1,
                    r.GetInt32(7) == 1,
                    r.IsDBNull(13) ? null : DateTimeOffset.Parse(r.GetString(13))));
            }
            return [.. list];
        }
    }

    public string[] GetPinnedTags()
    {
        lock (_writeGate)
        {
            var list = new List<string>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT display_tag FROM TagPins WHERE is_pinned = 1 ORDER BY display_tag";
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
            return [.. list];
        }
    }

    public LibraryMetrics GetMetrics()
    {
        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM CurrentCards WHERE is_deleted = 0),
                    (SELECT COUNT(DISTINCT sha256) FROM RevisionAssets WHERE revision_id IN (SELECT revision_id FROM CurrentCards)),
                    (SELECT COUNT(*) FROM CurrentCards WHERE is_deleted = 1),
                    (SELECT COUNT(*) FROM Outbox);
                """;
            using var r = cmd.ExecuteReader();
            r.Read();
            return new LibraryMetrics(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3));
        }
    }

    public SyncRevision[] GetPendingOutbox()
    {
        lock (_writeGate)
        {
            var list = new List<SyncRevision>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT r.payload_json FROM Outbox o
                JOIN Revisions r ON r.revision_id = o.revision_id
                ORDER BY o.enqueued_at ASC
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var rev = JsonSerializer.Deserialize<SyncRevision>(r.GetString(0), SyncCanonical.JsonOptions);
                if (rev != null) list.Add(rev);
            }
            return [.. list];
        }
    }

    public (bool Success, string Message, NoteCard? Card) RestoreRevisionAsNewCard(string revisionId)
    {
        lock (_writeGate)
        {
            var rev = ReadRevisionInternal(revisionId, null);
            if (rev?.Card == null)
                return (false, "未找到可恢复的历史修订正文", null);

            // 严格验证所有引用图片 BLOB 存在且字节完整；任一缺失即中止，绝不创建破图卡片！
            foreach (var asset in rev.Card.AssetRefs)
            {
                var bytes = GetVerifiedBlob(asset.Sha256);
                if (bytes == null || bytes.Length != asset.ByteLength)
                    return (false, $"无法完整校验历史图片（{asset.RelativePath}），已取消恢复以避免创建破图卡片", null);
            }

            var newId = Guid.NewGuid().ToString("N")[..12];
            var now = DateTimeOffset.UtcNow;
            var payload = rev.Card with
            {
                SourceTitle = $"{rev.Card.SourceTitle}（历史恢复）",
                IsPinned = false,
                IsArchived = false,
                IsDeleted = false,
                DeletedAt = null,
                CreatedAt = now,
                UpdatedAt = now
            };
            ExecuteCommand(new NoteWriteCommand(
                Guid.NewGuid().ToString("N"),
                NoteCommandKind.PutCard,
                newId,
                [],
                payload,
                null,
                SyncRevisionKind.Put,
                now));
            var card = GetCurrentCards().FirstOrDefault(c => c.Id == newId);
            return (true, "已完整校验图片并从历史版本恢复为新卡片", card);
        }
    }

    public void RecordSyncEvent(SyncEventRecord evt)
    {
        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO SyncEvents (occurred_at, direction, stage, result, item_count, duration_ms, error_code, verified_range, retry_at)
                VALUES ($at, $dir, $stage, $res, $cnt, $ms, $err, $rng, $ra)
                """;
            cmd.Parameters.AddWithValue("$at", evt.OccurredAt.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$dir", evt.Direction);
            cmd.Parameters.AddWithValue("$stage", evt.Stage);
            cmd.Parameters.AddWithValue("$res", evt.Result.ToString());
            cmd.Parameters.AddWithValue("$cnt", evt.ItemCount);
            cmd.Parameters.AddWithValue("$ms", evt.DurationMs);
            cmd.Parameters.AddWithValue("$err", (object?)evt.ErrorCode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rng", (object?)evt.VerifiedRange ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ra", evt.RetryAt.HasValue ? evt.RetryAt.Value.ToUniversalTime().ToString("O") : DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public SyncEventRecord[] GetRecentSyncEvents(int limit = 30)
    {
        lock (_writeGate)
        {
            var list = new List<SyncEventRecord>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT id, occurred_at, direction, stage, result, item_count, duration_ms, error_code, verified_range, retry_at
                FROM SyncEvents ORDER BY id DESC LIMIT $lim
                """;
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 200));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new SyncEventRecord(
                    r.GetInt64(0),
                    DateTimeOffset.Parse(r.GetString(1)),
                    r.GetString(2),
                    r.GetString(3),
                    Enum.TryParse<SyncResultKind>(r.GetString(4), out var k) ? k : SyncResultKind.Failed,
                    r.GetInt32(5),
                    r.GetInt64(6),
                    r.IsDBNull(7) ? null : r.GetString(7),
                    r.IsDBNull(8) ? null : r.GetString(8),
                    r.IsDBNull(9) ? null : DateTimeOffset.Parse(r.GetString(9))));
            }
            return [.. list];
        }
    }

    public void RecordIntegrityIssue(IntegrityIssueRecord issue)
    {
        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO IntegrityIssues (issue_id, detected_at, kind, detail, affected_seq, is_resolved)
                VALUES ($id, $at, $kind, $detail, $seq, $res)
                """;
            cmd.Parameters.AddWithValue("$id", issue.IssueId);
            cmd.Parameters.AddWithValue("$at", issue.DetectedAt.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$kind", issue.Kind);
            cmd.Parameters.AddWithValue("$detail", issue.Detail);
            cmd.Parameters.AddWithValue("$seq", issue.AffectedSeq.HasValue ? issue.AffectedSeq.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$res", issue.IsResolved ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public IntegrityIssueRecord[] GetOpenIntegrityIssues()
    {
        lock (_writeGate)
        {
            var list = new List<IntegrityIssueRecord>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT issue_id, detected_at, kind, detail, affected_seq, is_resolved FROM IntegrityIssues WHERE is_resolved = 0 ORDER BY detected_at DESC";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new IntegrityIssueRecord(
                    r.GetString(0),
                    DateTimeOffset.Parse(r.GetString(1)),
                    r.GetString(2),
                    r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetInt64(4),
                    r.GetInt32(5) == 1));
            }
            return [.. list];
        }
    }

    public void UpdateDeviceAlias(string alias)
    {
        var cleaned = new string((alias ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length is < 1 or > 24)
            throw new ArgumentException("设备别名需为 1–24 个可见字符", nameof(alias));

        lock (_writeGate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE Library SET device_alias = $a WHERE local_store_id = $id";
            cmd.Parameters.AddWithValue("$a", cleaned);
            cmd.Parameters.AddWithValue("$id", _identity.LocalStoreId);
            cmd.ExecuteNonQuery();
            _identity = _identity with { DeviceAlias = cleaned };
        }
    }

    /// <summary>
    /// 使用 SQLite 在线备份 API 生成一致快照（绝不裸复制正在使用的 WAL 主文件）。
    /// </summary>
    public string OnlineBackupTo(string destinationDatabasePath)
    {
        lock (_writeGate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationDatabasePath))!);
            var dstBuilder = new SqliteConnectionStringBuilder { DataSource = destinationDatabasePath, Mode = SqliteOpenMode.ReadWriteCreate };
            using var dst = new SqliteConnection(dstBuilder.ToString());
            dst.Open();
            _connection.BackupDatabase(dst);
            dst.Close();
            SqliteConnection.ClearPool(dst);
            return Path.GetFullPath(destinationDatabasePath);
        }
    }

    private SyncRevision? ReadRevisionInternal(string revisionId, SqliteTransaction? tx)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT revision_id, vault_id, entity_type, entity_id, operation_id, device_id, kind, payload_json, payload_hash, created_at
            FROM Revisions
            WHERE revision_id = $rid;
            """;
        cmd.Parameters.AddWithValue("$rid", revisionId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var json = r.GetString(7);
        if (string.IsNullOrEmpty(json)) return null;
        var parsed = JsonSerializer.Deserialize<SyncRevision>(json, SyncCanonical.JsonOptions);
        if (parsed == null) return null;
        // 兼容旧版 2.1.7 ApplyRemoteBatch 仅存 {card,pinTag} 导致的元字段缺失。
        if (!string.IsNullOrEmpty(parsed.RevisionId)) return parsed;
        return parsed with
        {
            Schema = SyncProtocolConstants.SchemaVersion,
            RevisionId = r.GetString(0),
            VaultId = r.GetString(1),
            EntityType = Enum.TryParse<SyncEntityType>(r.GetString(2), out var et) ? et : SyncEntityType.Card,
            EntityId = r.GetString(3),
            OperationId = r.GetString(4),
            DeviceId = r.GetString(5),
            Kind = Enum.TryParse<SyncRevisionKind>(r.GetString(6), out var kd) ? kd : SyncRevisionKind.Put,
            ParentIds = parsed.ParentIds ?? [],
            PayloadHash = r.GetString(8),
            CreatedAt = DateTimeOffset.Parse(r.GetString(9))
        };
    }

    private NoteLibraryIdentity? TryReadIdentity()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT local_store_id, account_fingerprint, masked_account, vault_id, device_id, device_alias, generation, schema_version, is_paused, created_at FROM Library LIMIT 1";
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new NoteLibraryIdentity(
            r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
            r.GetInt64(6), r.GetInt32(7), r.GetInt32(8) == 1, DateTimeOffset.Parse(r.GetString(9)));
    }

    private void InsertIdentity(NoteLibraryIdentity id)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Library (local_store_id, account_fingerprint, masked_account, vault_id, device_id, device_alias, generation, schema_version, is_paused, created_at)
            VALUES ($lid, $afp, $m, $vid, $did, $da, $gen, $sv, $p, $at)
            """;
        cmd.Parameters.AddWithValue("$lid", id.LocalStoreId);
        cmd.Parameters.AddWithValue("$afp", id.AccountFingerprint);
        cmd.Parameters.AddWithValue("$m", id.MaskedAccount);
        cmd.Parameters.AddWithValue("$vid", id.VaultId);
        cmd.Parameters.AddWithValue("$did", id.DeviceId);
        cmd.Parameters.AddWithValue("$da", id.DeviceAlias);
        cmd.Parameters.AddWithValue("$gen", id.Generation);
        cmd.Parameters.AddWithValue("$sv", id.SchemaVersion);
        cmd.Parameters.AddWithValue("$p", id.IsPaused ? 1 : 0);
        cmd.Parameters.AddWithValue("$at", id.CreatedAt.ToUniversalTime().ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_writeGate)
        {
            _connection.Close();
            SqliteConnection.ClearPool(_connection);
            _connection.Dispose();
        }
    }
}
