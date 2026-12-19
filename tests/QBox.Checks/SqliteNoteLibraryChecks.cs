using QBox.Core.Notes;
using QBox.Core.Notes.Sync;
using QBox.Notes.Storage;

namespace QBox.Checks;

/// <summary>
/// SQLite 事务存储、独立库注册表与旧库非破坏性迁移回归检查（覆盖 R01–R12 / S01–S06 / T01–T06）。
/// </summary>
internal static class SqliteNoteLibraryChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("sqlite-library-atomic-tx-blob-fk-and-metrics", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-sqlite-" + Guid.NewGuid().ToString("N"));
            try
            {
                var reg = new LibraryRegistry(root);
                var entryA = reg.CreateOrGetForAccount("alice@example.com", "vaultA", "办公室电脑");
                var entryB = reg.CreateOrGetForAccount("bob@example.com", "vaultB", "家里电脑");
                if (string.Equals(entryA.LibraryDirectory, entryB.LibraryDirectory, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("不同账号必须分配物理隔离的独立库目录");

                using (var libA = new SqliteNoteLibrary(entryA.LibraryDirectory))
                {
                    var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
                    var sha = libA.SaveBlob(png, ".png");
                    var now = DateTimeOffset.UtcNow;
                    var payload = new CardSyncPayload("带图测试卡片", [$"assets/{sha[..24]}.png"], [new SyncAssetRef(sha, png.Length, ".png", $"assets/{sha[..24]}.png")], "测试", now, now, false, false, false, null);

                    // 幂等命令提交两次应返回同一修订且只入队一次。
                    var r1 = libA.ExecuteCommand(new NoteWriteCommand("op-1", NoteCommandKind.PutCard, "c1", [], payload, null, SyncRevisionKind.Put, now));
                    var r2 = libA.ExecuteCommand(new NoteWriteCommand("op-1", NoteCommandKind.PutCard, "c1", [], payload, null, SyncRevisionKind.Put, now));
                    CheckSuite.Equal(r1.RevisionId, r2.RevisionId, "重复 operationId 必须幂等返回原修订");

                    var metrics = libA.GetMetrics();
                    CheckSuite.Equal(1, metrics.ActiveCards, "有效卡片数应为 1");
                    CheckSuite.Equal(1, metrics.UniqueImages, "唯一图片数应为 1");
                    CheckSuite.Equal(1, metrics.PendingRevisions, "待发修订数应为 1");

                    // 更新为无图后，历史图片 BLOB 仍受外键保护可完整恢复！
                    var editedPayload = payload with { Content = "已移除图片", Attachments = [], AssetRefs = [], UpdatedAt = now.AddMinutes(1) };
                    libA.ExecuteCommand(new NoteWriteCommand("op-2", NoteCommandKind.PutCard, "c1", [r1.RevisionId], editedPayload, null, SyncRevisionKind.Put, now.AddMinutes(1)));
                    var restored = libA.RestoreRevisionAsNewCard(r1.RevisionId);
                    if (!restored.Success || restored.Card == null)
                        throw new InvalidOperationException($"从 SQLite 历史 BLOB 恢复带图卡片失败：{restored.Message}");

                    // 设备别名校验。
                    libA.UpdateDeviceAlias("主力笔记本");
                    CheckSuite.Equal("主力笔记本", libA.Identity.DeviceAlias, "设备别名更新失败");

                    // 在线一致性备份校验。
                    var bakOpenDir = Path.Combine(root, "bak-open");
                    Directory.CreateDirectory(bakOpenDir);
                    libA.OnlineBackupTo(Path.Combine(bakOpenDir, "notes.db"));
                    using var bakLib = new SqliteNoteLibrary(bakOpenDir);
                    CheckSuite.Equal(2, bakLib.GetCurrentCards().Length, "在线备份库应可读回 2 张卡片");
                }

                // 确认 B 库完全隔离为空，没有任何 A 库卡片或图片。
                using (var libB = new SqliteNoteLibrary(entryB.LibraryDirectory))
                {
                    CheckSuite.Equal(0, libB.GetCurrentCards().Length, "账号 B 独立库必须为空，禁止泄漏账号 A 数据");
                    CheckSuite.Equal(0, libB.GetPendingOutbox().Length, "账号 B 待发队列必须为空");
                }
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        checks.Run("sqlite-legacy-migrator-preserves-source", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-mig-" + Guid.NewGuid().ToString("N"));
            try
            {
                var legacyDir = Path.Combine(root, "legacy");
                var bakDir = Path.Combine(root, "backups");
                var stateDir = Path.Combine(root, "state");

                var legacy = new NotesStore(legacyDir);
                legacy.Load();
                var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
                var att = legacy.SaveAttachment(png, ".png");
                legacy.Create("旧版带图速记", attachments: [att]);

                var reg = new LibraryRegistry(stateDir);
                var result = LegacyMigrator.MigrateLegacyStoreToSqlite(legacyDir, bakDir, reg, "mig@example.com", "v-mig", "迁移电脑");
                if (!result.Success || result.Entry == null)
                    throw new InvalidOperationException($"旧库迁移失败：{result.Message}");
                CheckSuite.Equal(1, result.MigratedCards, "应迁移 1 张卡片");
                CheckSuite.Equal(1, result.MigratedBlobs, "应迁移 1 张图片 BLOB");
                if (!File.Exists(Path.Combine(legacyDir, "index.json")))
                    throw new InvalidOperationException("迁移绝不能删除或破坏源目录");

                using var migrated = new SqliteNoteLibrary(result.Entry.LibraryDirectory);
                CheckSuite.Equal(1, migrated.GetCurrentCards().Length, "迁移后 SQLite 应可读回 1 张卡片");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });
    }
}
