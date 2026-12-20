using System.Text;
using System.Text.Json;
using QBox.Core.Notes;
using QBox.Core.Notes.Sync;
using QBox.Notes.Storage;

namespace QBox.Checks;

/// <summary>
/// QBox 2.1.4 第二阶段验收测试：覆盖 2-01～2-07（旧库迁移、中断重试、隔离待确认、A→B→重启×2→A、锁与完整性校验、带图历史恢复、在线备份试还原）。
/// </summary>
internal static class Stage2MigrationIsolationBackupChecks
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");

    public static void Run(CheckSuite checks)
    {
        checks.Run("stage2-201-202-203-legacy-migration-retry-and-quarantine", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-s2-mig-" + Guid.NewGuid().ToString("N"));
            try
            {
                var legacyDir = Path.Combine(root, "legacy");
                var bakDir = Path.Combine(root, "backups");
                var stateDir = Path.Combine(root, "state");
                var account = "alice@example.invalid";
                var vaultId = "vault-a-213";
                var fp = SyncCanonical.ComputeAccountFingerprint(account);

                var legacyStore = new NotesStore(legacyDir);
                legacyStore.Load();
                var att = legacyStore.SaveAttachment(OnePixelPng, ".png");
                var c1 = legacyStore.Create("trusted-latest", attachments: [att]);
                var c2 = legacyStore.Create("only-in-index-new");
                legacyStore.SaveDraft(new NoteDraft("local-draft-secret", []));

                // 构造 2.1.3 旧侧表 state.json：含原历史 r1(old) -> r2(trusted-latest) 和 1 条待发 r3。
                var syncDir = Path.Combine(legacyDir, SyncProtocolConstants.LocalSyncFolderName);
                Directory.CreateDirectory(syncDir);
                var now = DateTimeOffset.UtcNow;
                var assetSha = SyncCanonical.ComputeSha256Hex(OnePixelPng);
                var p1 = new CardSyncPayload("old-v1", [att], [new SyncAssetRef(assetSha, OnePixelPng.Length, ".png", att)], "来源", now.AddMinutes(-5), now.AddMinutes(-5), false, false, false, null);
                var r1 = new SyncRevision(1, vaultId, SyncEntityType.Card, c1.Id, "rev-old-1", [], "op1", "devA", now.AddMinutes(-5), SyncRevisionKind.Put, p1, null, SyncCanonical.ComputePayloadHash(SyncRevisionKind.Put, SyncEntityType.Card, p1, null));
                var p2 = p1 with { Content = "trusted-latest", UpdatedAt = now };
                var r2 = new SyncRevision(1, vaultId, SyncEntityType.Card, c1.Id, "rev-new-2", [r1.RevisionId], "op2", "devA", now, SyncRevisionKind.Put, p2, null, SyncCanonical.ComputePayloadHash(SyncRevisionKind.Put, SyncEntityType.Card, p2, null));
                var p3 = new CardSyncPayload("pending-a", [], [], "来源", now, now, false, false, false, null);
                var r3 = new SyncRevision(1, vaultId, SyncEntityType.Card, "card-pend", "rev-pend-3", [], "op3", "devA", now, SyncRevisionKind.Put, p3, null, SyncCanonical.ComputePayloadHash(SyncRevisionKind.Put, SyncEntityType.Card, p3, null));

                var binding = new SyncLocalBinding(1, "ls-old", fp, SyncCanonical.MaskAccount(account), vaultId, SyncCreateMode.IfNoneMatchStar, "devA", "办公室", now, 1, "hash1", now, false, 1);
                var stateJson = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = 1,
                    binding,
                    pendingRevisions = new[] { r3 },
                    appliedRevisions = new[] { r1, r2 },
                    processedRevisionIds = new[] { r1.RevisionId, r2.RevisionId }
                }, SyncCanonical.JsonOptions);
                File.WriteAllBytes(Path.Combine(syncDir, "state.json"), stateJson);

                // 2-03: 把旧 index.json 中的 c1 故意改回旧值，模拟“回退旧索引”。
                var indexPath = Path.Combine(legacyDir, "index.json");
                var indexText = File.ReadAllText(indexPath, Encoding.UTF8).Replace("trusted-latest", "stale-index-old");
                File.WriteAllText(indexPath, indexText, new UTF8Encoding(false));

                var reg = new LibraryRegistry(stateDir);

                // 2-02: 迁移中断（before-activate）后不得激活新库！
                var failed = LegacyMigrator.MigrateLegacyStoreToSqlite(legacyDir, bakDir, reg, account, vaultId, "办公室",
                    stage => { if (stage == "before-activate") throw new IOException("simulated crash"); });
                if (failed.Success || reg.ActiveEntry != null)
                    throw new InvalidOperationException("迁移中断时绝不能激活新库");

                // 2-01 + 2-02: 重试迁移不重复导入、保留原 ID/历史/待发/草稿/图片，且源目录保留不变。
                var ok = LegacyMigrator.MigrateLegacyStoreToSqlite(legacyDir, bakDir, reg, account, vaultId, "办公室");
                if (!ok.Success || ok.Entry == null || reg.ActiveEntry?.LocalStoreId != ok.Entry.LocalStoreId)
                    throw new InvalidOperationException($"重试迁移失败：{ok.Message}");
                if (!ok.DraftMigrated) throw new InvalidOperationException("草稿未迁移");
                CheckSuite.Equal(0, ok.MissingAttachments.Length, "不应有缺失图片");
                if (!File.Exists(indexPath)) throw new InvalidOperationException("迁移绝不能删除原 index.json");

                using var lib = new SqliteNoteLibrary(ok.Entry.LibraryDirectory);
                CheckSuite.Equal("trusted-latest", lib.GetById(c1.Id)?.Content, "2-03 失败：旧 index.json 不得覆盖可信修订 trusted-latest");
                if (lib.GetById(c2.Id)?.Content != "only-in-index-new")
                    throw new InvalidOperationException("无历史的纯新增卡片应被保留导入");
                var outbox = lib.GetPendingOutbox();
                CheckSuite.Equal(2, outbox.Length, "待发队列应保留原 pending 修订 rev-pend-3 及无历史纯新增卡片 c2");
                if (!outbox.Any(o => o.RevisionId == "rev-pend-3") || !outbox.Any(o => o.EntityId == c2.Id))
                    throw new InvalidOperationException("待发队列缺少预期的原 pending 修订或纯新增卡片");
                CheckSuite.Equal("local-draft-secret", lib.LoadDraft().Text, "草稿应保留在 Drafts 表");
                if (!lib.GetQuarantineItems().Any(q => q.Kind == "stale-index-or-unregistered-diff"))
                    throw new InvalidOperationException("2-03 失败：回退的旧索引差异应写入 Quarantine 待核对");

                // 2-03: 混合/不同账号迁移必须直接拒绝，不创建或激活目标账号库，不写入 B 的草稿/隔离表/待发队列。
                var mixedReg = new LibraryRegistry(Path.Combine(root, "mixed-state"));
                var mixedRes = LegacyMigrator.MigrateLegacyStoreToSqlite(legacyDir, bakDir, mixedReg, "bob@example.invalid", "vault-b", "新电脑");
                if (mixedRes.Success || mixedReg.ActiveEntry != null)
                    throw new InvalidOperationException("混合/不同账号迁移必须被拒绝且不得激活目标库");

                // 2-03: 损坏的 state.json 必须停止迁移与激活，绝不当作无绑定本地库继续入队。
                var corruptDir = Path.Combine(root, "legacy-corrupt");
                Directory.CreateDirectory(Path.Combine(corruptDir, SyncProtocolConstants.LocalSyncFolderName));
                var cs = new NotesStore(corruptDir);
                cs.Load();
                cs.Create("ALICE_ONLY");
                File.WriteAllText(Path.Combine(corruptDir, SyncProtocolConstants.LocalSyncFolderName, "state.json"), "{bad", new UTF8Encoding(false));
                var badReg = new LibraryRegistry(Path.Combine(root, "bad-state"));
                var badRes = LegacyMigrator.MigrateLegacyStoreToSqlite(corruptDir, bakDir, badReg, "bob@example.invalid", "vault-b", "新电脑");
                if (badRes.Success || badReg.ActiveEntry != null)
                    throw new InvalidOperationException("state.json 损坏时必须拒绝迁移与激活");

                // 2-06: 缺图旧库不得自动激活。
                var missingPicDir = Path.Combine(root, "legacy-missing-pic");
                var mp = new NotesStore(missingPicDir);
                mp.Load();
                mp.Create("nopic", attachments: ["assets/aaaaaaaaaaaaaaaaaaaaaaaa.png"]);
                var mpReg = new LibraryRegistry(Path.Combine(root, "missing-pic-state"));
                var mpRes = LegacyMigrator.MigrateLegacyStoreToSqlite(missingPicDir, bakDir, mpReg, account, "vault-mp", "X");
                if (mpRes.Success || mpReg.ActiveEntry != null || mpRes.MissingAttachments.Length != 1)
                    throw new InvalidOperationException("存在缺失附件时绝不能自动激活新库");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        checks.Run("stage2-204-account-switch-a-b-restart-x2-edit-b-back-to-a", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-s2-204-" + Guid.NewGuid().ToString("N"));
            try
            {
                var reg = new LibraryRegistry(root);
                var now = DateTimeOffset.UtcNow;
                var aEntry = reg.CreateOrGetForAccount("alice@example.invalid", "vault-a", "A-PC", setActive: true);
                using (var libA = new SqliteNoteLibrary(aEntry.LibraryDirectory))
                {
                    libA.SaveBlob(OnePixelPng, ".png");
                    libA.ExecuteCommand(new NoteWriteCommand("op-a1", NoteCommandKind.PutCard, "card-a", [],
                        new CardSyncPayload("SECRET-ACCOUNT-A-MARKER", [], [], "A", now, now, false, false, false, null), null, SyncRevisionKind.Put, now));
                    libA.SaveDraft(new NoteDraft("DRAFT-A", []));
                }

                // 断开 A，切换至 B（独立目录与独立 notes.db）。
                reg.ClearActive();
                var bEntry = reg.CreateOrGetForAccount("bob@example.invalid", "vault-b", "B-PC", setActive: true);
                if (string.Equals(aEntry.LibraryDirectory, bEntry.LibraryDirectory, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("A/B 必须使用物理隔离的不同目录");

                // 模拟重开两次并在 B 中新增编辑。
                for (var i = 0; i < 2; i++)
                {
                    var reopenReg = new LibraryRegistry(root);
                    CheckSuite.Equal(bEntry.LocalStoreId, reopenReg.ActiveEntry?.LocalStoreId, "重开后活动库应仍为 B");
                    using var libB = new SqliteNoteLibrary(reopenReg.ActiveEntry!.LibraryDirectory);
                    if (libB.GetCurrentCards().Any(c => c.Content.Contains("SECRET-ACCOUNT-A-MARKER", StringComparison.Ordinal)))
                        throw new InvalidOperationException("B 绝不能看到 A 的卡片");
                    if (libB.GetPendingOutbox().Any(o => o.Card?.Content?.Contains("SECRET-ACCOUNT-A-MARKER", StringComparison.Ordinal) == true))
                        throw new InvalidOperationException("B 待发队列绝不能包含 A 的正文");
                    CheckSuite.Equal("", libB.LoadDraft().Text, "B 绝不能看到 A 的草稿");
                    if (i == 1)
                    {
                        libB.ExecuteCommand(new NoteWriteCommand("op-b1", NoteCommandKind.PutCard, "card-b", [],
                            new CardSyncPayload("MARKER-B-ONLY", [], [], "B", now, now, false, false, false, null), null, SyncRevisionKind.Put, now));
                    }
                }

                // 切回 A：原内容与待发完整保留，且不包含 B 的任何内容。
                reg.SetActive(aEntry.LocalStoreId);
                using (var libA2 = new SqliteNoteLibrary(reg.ActiveEntry!.LibraryDirectory))
                {
                    CheckSuite.Equal(1, libA2.GetCurrentCards().Length, "切回 A 应只看到 A 的 1 张卡片");
                    CheckSuite.Equal("SECRET-ACCOUNT-A-MARKER", libA2.GetCurrentCards()[0].Content, "A 原正文必须保留");
                    CheckSuite.Equal("DRAFT-A", libA2.LoadDraft().Text, "A 原草稿必须保留");
                    CheckSuite.Equal(1, libA2.GetPendingOutbox().Length, "A 原待发必须保留");
                    if (libA2.GetCurrentCards().Any(c => c.Content.Contains("MARKER-B-ONLY", StringComparison.Ordinal)))
                        throw new InvalidOperationException("A 绝不能看到 B 的卡片");
                }
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        checks.Run("stage2-206-207-image-history-and-online-backup-trial-restore", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-s2-207-" + Guid.NewGuid().ToString("N"));
            try
            {
                var libDir = Path.Combine(root, "lib");
                var bakRoot = Path.Combine(root, "backups");
                var trialDir = Path.Combine(root, "trial");
                var identity = new NoteLibraryIdentity("s2-207", "fp", "m", "v", "d", "a", 0, 1, true, DateTimeOffset.UtcNow);
                var now = DateTimeOffset.UtcNow;

                using var lib = new SqliteNoteLibrary(libDir, identity);
                var sha = lib.SaveBlob(OnePixelPng, ".png");
                var p1 = new CardSyncPayload("pic-card", [$"assets/{sha}.png"], [new SyncAssetRef(sha, OnePixelPng.Length, ".png", $"assets/{sha}.png")], "图", now, now, false, false, false, null);
                var r1 = lib.ExecuteCommand(new NoteWriteCommand("op-img-1", NoteCommandKind.PutCard, "c1", [], p1, null, SyncRevisionKind.Put, now));
                lib.ExecuteCommand(new NoteWriteCommand("op-img-2", NoteCommandKind.PutCard, "c1", [r1.RevisionId], p1 with { Content = "edited-no-img", Attachments = [], AssetRefs = [] }, null, SyncRevisionKind.Put, now.AddMinutes(1)));
                lib.ExecuteCommand(new NoteWriteCommand("op-txt-2", NoteCommandKind.PutCard, "c2", [], new CardSyncPayload("second-card", [], [], "文", now, now, false, false, false, null), null, SyncRevisionKind.Put, now));

                // 2-06: 恢复带图历史版本，图片逐字节一致。
                var histRestore = lib.RestoreRevisionAsNewCard(r1.RevisionId);
                if (!histRestore.Success || histRestore.Card == null)
                    throw new InvalidOperationException($"2-06 历史带图恢复失败：{histRestore.Message}");
                var restoredBlob = lib.GetVerifiedBlob(sha);
                if (restoredBlob == null || !restoredBlob.AsSpan().SequenceEqual(OnePixelPng))
                    throw new InvalidOperationException("2-06 恢复后图片字节不一致");

                // 2-07: 创建在线一致性备份并试还原至独立空目录。
                var bak = lib.CreateOnlineBackupBundle(bakRoot, "manual", isProtected: true);
                if (!bak.Success || bak.BackupDirectory == null)
                    throw new InvalidOperationException($"在线备份失败：{bak.ErrorMessage}");

                var trial = SqliteNoteLibrary.VerifyAndTrialRestoreBackup(bak.BackupDirectory, trialDir);
                if (!trial.Success || trial.Cards.Length != 3)
                    throw new InvalidOperationException($"试还原失败：{trial.Message}, cards={trial.Cards.Length}");

                // 取消（空选择）：零写入。
                var beforeCount = lib.GetCurrentCards().Length;
                var cancelRes = lib.RestoreSelectedCardsFromBackup(bak.BackupDirectory, []);
                CheckSuite.Equal(0, cancelRes.RestoredCount, "取消选卡恢复应零写入");
                CheckSuite.Equal(beforeCount, lib.GetCurrentCards().Length, "取消后在线库卡片数不变");

                // 选卡恢复：仅新增所选 1 张卡。
                var selRes = lib.RestoreSelectedCardsFromBackup(bak.BackupDirectory, ["c2"]);
                if (!selRes.Success || selRes.RestoredCount != 1)
                    throw new InvalidOperationException($"选卡恢复失败：{selRes.Message}");
                CheckSuite.Equal(beforeCount + 1, lib.GetCurrentCards().Length, "选卡恢复应只新增 1 张卡片");

                // 篡改备份一字节：必须拒绝试还原！
                var bakDbPath = Path.Combine(bak.BackupDirectory, "notes.db");
                var raw = File.ReadAllBytes(bakDbPath);
                raw[0] ^= 0xFF;
                File.WriteAllBytes(bakDbPath, raw);
                var badTrial = SqliteNoteLibrary.VerifyAndTrialRestoreBackup(bak.BackupDirectory, Path.Combine(root, "trial-bad"));
                if (badTrial.Success) throw new InvalidOperationException("篡改后的备份必须被 SHA-256 校验拒绝");

                // 2-07: 跨账号选卡恢复必须被拒绝，B 库记录与待发不变。
                var otherIdentity = new NoteLibraryIdentity("s2-207-b", "fp-other", "m-b", "v-other", "d-b", "b", 0, 1, true, DateTimeOffset.UtcNow);
                var bakOk = lib.CreateOnlineBackupBundle(Path.Combine(root, "backups-ok"), "manual", isProtected: true);
                using var otherLib = new SqliteNoteLibrary(Path.Combine(root, "lib-b"), otherIdentity);
                var crossRestore = otherLib.RestoreSelectedCardsFromBackup(bakOk.BackupDirectory!, ["c2"]);
                if (crossRestore.Success || crossRestore.RestoredCount != 0 || otherLib.GetPendingOutbox().Length != 0)
                    throw new InvalidOperationException("跨账号选卡恢复必须被拒绝且零写入");

                // 2-06: 兼容旧 24 位哈希前缀附件路径映射读取 BLOB。
                var shortRel = $"assets/{sha[..24]}.png";
                var pShort = new CardSyncPayload("short-pic", [shortRel], [new SyncAssetRef(sha, OnePixelPng.Length, ".png", shortRel)], "短名图", now, now, false, false, false, null);
                lib.ExecuteCommand(new NoteWriteCommand("op-img-short", NoteCommandKind.PutCard, "c-short", [], pShort, null, SyncRevisionKind.Put, now));
                var mapped = lib.TryGetVerifiedBlobByPath(shortRel);
                if (mapped == null || !mapped.Value.Bytes.AsSpan().SequenceEqual(OnePixelPng))
                    throw new InvalidOperationException("旧 24 位哈希前缀路径必须能从修订映射取回逐字节一致的 BLOB");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });
    }
}
