using System.Text;
using QBox.Core.Notes;
using QBox.Core.Notes.Sync;

namespace QBox.Checks;

/// <summary>
/// 本地可靠性与恢复检查：缺索引保护、备份校验与篡改拒绝、日志崩溃恢复、附件防覆盖保护（覆盖 D01–D10）。
/// </summary>
internal static class NotesSyncRecoveryChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("sync-recovery-d01-missing-index-with-data-blocked", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "qbox-d01-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(dir, "assets"));
                var assetPath = Path.Combine(dir, "assets", "keepme.png");
                File.WriteAllBytes(assetPath, [1, 2, 3, 4]);

                var store = new NotesStore(dir);
                var health = store.InspectHealth();
                if (health.IsHealthy || !health.HasMissingIndexWithData)
                    throw new InvalidOperationException("缺 index.json 但存在 assets 时必须报告不健康");

                var threw = false;
                try { store.Load(); }
                catch (InvalidDataException) { threw = true; }
                if (!threw) throw new InvalidOperationException("缺 index.json 但有数据时 Load 必须阻止当作空库");
                if (!File.Exists(assetPath)) throw new InvalidOperationException("阻止加载后绝不能删除已有附件");
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        });

        checks.Run("sync-recovery-d03-d05-journal-crash-and-corrupt-tail", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "qbox-journal-" + Guid.NewGuid().ToString("N"));
            try
            {
                var journal = new SyncJournal(dir);
                var tx1 = journal.Append(new SyncJournalEntry(1, "tx-1", "put", JournalEntryState.Prepared, DateTimeOffset.UtcNow, null, null, null, null, null, null, null, null, null));
                var tx2 = journal.Append(new SyncJournalEntry(1, "tx-2", "put", JournalEntryState.Committed, DateTimeOffset.UtcNow, null, null, null, null, null, null, 5, "abc", null));
                var tx3 = journal.Append(new SyncJournalEntry(1, "tx-3", "put", JournalEntryState.Committed, DateTimeOffset.UtcNow, null, null, null, null, null, null, 6, "def", null));
                journal.MarkMaterialized(tx3);

                // 追加损坏尾段模拟断电半写。
                File.AppendAllText(journal.JournalPath, "{\"broken_json\": true\n", Encoding.UTF8);

                var report = journal.Recover();
                CheckSuite.Equal(1, report.DiscardedPreparedCount, "未提交 Prepared 条目应被丢弃");
                CheckSuite.Equal(1, report.PendingMaterializeEntries.Length, "已提交未物化条目应等待重放");
                CheckSuite.Equal("tx-2", report.PendingMaterializeEntries[0].TxId, "待重放条目 ID 应为 tx-2");
                CheckSuite.Equal(1, report.MaterializedEntries.Length, "已完成物化条目应为 1");
                if (!report.HasCorruptTail || string.IsNullOrEmpty(report.QuarantineEvidencePath) || !File.Exists(report.QuarantineEvidencePath))
                    throw new InvalidOperationException("损坏尾段必须被检测并留存证据文件");
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        });

        checks.Run("sync-recovery-d06-sync-protection-disables-orphan-cleanup", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "qbox-d06-" + Guid.NewGuid().ToString("N"));
            try
            {
                var store = new NotesStore(dir) { SyncProtectionEnabled = true };
                store.Load();
                var card = store.Create("测试卡片");
                var orphanRel = store.SaveAttachment([9, 8, 7, 6, 5], ".png");
                var orphanFull = store.ResolveAttachmentPath(orphanRel);
                store.Update(card.Id, "更新卡片并传空附件列表", []);
                if (!File.Exists(orphanFull))
                    throw new InvalidOperationException("开启同步保护时严禁执行孤儿附件清理");
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        });

        checks.Run("sync-recovery-d10-backup-verify-and-tamper-rejection", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-d10-" + Guid.NewGuid().ToString("N"));
            try
            {
                var src = Path.Combine(root, "notes");
                var bakRoot = Path.Combine(root, "backups");
                var restoreDir = Path.Combine(root, "restored");

                var store = new NotesStore(src);
                store.Load();
                var att = store.SaveAttachment([11, 22, 33, 44], ".png");
                store.Create("备份验证卡片", attachments: [att]);

                var created = BackupVerifier.CreateAndVerifyBackup(src, bakRoot, "pre-sync", isProtected: true);
                if (!created.Success || created.BackupDirectory == null)
                    throw new InvalidOperationException($"创建备份失败：{created.ErrorMessage}");

                var restored = BackupVerifier.RestoreToIsolatedDirectory(created.BackupDirectory, restoreDir);
                if (!restored.Success) throw new InvalidOperationException($"有效备份隔离恢复失败：{restored.ErrorMessage}");

                var restoredStore = new NotesStore(restoreDir);
                restoredStore.Load();
                CheckSuite.Equal(1, restoredStore.Count, "恢复目录应读回 1 张卡片");

                // 故意篡改备份中的一个字节，必须被校验拒绝。
                var idxPath = Path.Combine(created.BackupDirectory, "index.json");
                var bytes = File.ReadAllBytes(idxPath);
                bytes[0] = (byte)(bytes[0] ^ 0xFF);
                File.WriteAllBytes(idxPath, bytes);
                var tampered = BackupVerifier.VerifyBackup(created.BackupDirectory);
                if (tampered.Success)
                    throw new InvalidOperationException("被篡改的备份必须被 SHA-256 校验拒绝");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });
    }
}
