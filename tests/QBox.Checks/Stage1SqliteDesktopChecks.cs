using System.Text;
using QBox.Core.Notes;
using QBox.Core.Notes.Sync;
using QBox.Notes.Storage;

namespace QBox.Checks;

/// <summary>
/// QBox 2.1.4 第一阶段验收检查：SQLite 单一事实源、旧 index.json 回滚无关性、命令幂等/篡改拒绝、批量独立子项 ID 与纯本地兼容。
/// </summary>
internal static class Stage1SqliteDesktopChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("stage1-101-102-alpha-beta-and-stale-index-ignored", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-s1-101-" + Guid.NewGuid().ToString("N"));
            try
            {
                var identity = new NoteLibraryIdentity(
                    "s1-local",
                    SyncCanonical.ComputeAccountFingerprint("s1@local.invalid"),
                    "s1***@local.invalid",
                    "vault-s1",
                    "dev-s1",
                    "验收机",
                    0,
                    SqliteNoteLibrary.CurrentSchemaVersion,
                    true,
                    DateTimeOffset.UtcNow);

                string cardId = "card-s1-1";
                var t0 = DateTimeOffset.UtcNow;
                using (var lib = new SqliteNoteLibrary(root, identity))
                {
                    var pAlpha = new CardSyncPayload("alpha", [], [], "工作台", t0, t0, false, false, false, null);
                    var rAlpha = lib.ExecuteCommand(new NoteWriteCommand("op-alpha", NoteCommandKind.PutCard, cardId, [], pAlpha, null, SyncRevisionKind.Put, t0));
                    var pBeta = new CardSyncPayload("beta", [], [], "工作台", t0, t0.AddSeconds(1), false, false, false, null);
                    lib.ExecuteCommand(new NoteWriteCommand("op-beta", NoteCommandKind.PutCard, cardId, [rAlpha.RevisionId], pBeta, null, SyncRevisionKind.Put, t0.AddSeconds(1)));
                }

                // 模拟外部把旧 index.json 回退至 alpha。
                File.WriteAllText(Path.Combine(root, "index.json"), """{"version":1,"cards":[{"id":"card-s1-1","content":"alpha","tags":[],"attachments":[],"sourceTitle":"旧索引","isPinned":false,"isArchived":false,"createdAt":"2026-12-20T00:00:00Z","updatedAt":"2026-12-20T00:00:00Z","hasTodo":false,"hasUnfinishedTodo":false,"hasCodeBlock":false,"isDeleted":false}]}""", Encoding.UTF8);

                using (var reopened = new SqliteNoteLibrary(root))
                {
                    var card = reopened.GetById(cardId);
                    CheckSuite.Equal("beta", card?.Content, "回退 index.json 后 SQLite 必须仍为 beta");
                    var hist = reopened.GetCardHistory(cardId);
                    CheckSuite.Equal(2, hist.Length, "历史修订必须保留 alpha 与 beta 两个版本");
                    if (!hist.Any(h => h.Card?.Content == "alpha"))
                        throw new InvalidOperationException("历史修订中找不到 alpha");
                    CheckSuite.Equal(2, reopened.GetPendingOutbox().Length, "Outbox 必须保留 2 条待发记录");
                }
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        checks.Run("stage1-103-idempotency-and-tamper-rejection", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-s1-103-" + Guid.NewGuid().ToString("N"));
            try
            {
                var identity = new NoteLibraryIdentity("s1-103", "fp", "m", "v", "d", "a", 0, 1, true, DateTimeOffset.UtcNow);
                using var lib = new SqliteNoteLibrary(root, identity);
                var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
                var sha = lib.SaveBlob(png, ".png");
                var now = DateTimeOffset.UtcNow;
                var payload = new CardSyncPayload("with-img", [$"assets/{sha[..24]}.png"], [new SyncAssetRef(sha, png.Length, ".png", $"assets/{sha[..24]}.png")], "测试", now, now, false, false, false, null);

                var r1 = lib.ExecuteCommand(new NoteWriteCommand("op-same", NoteCommandKind.PutCard, "c1", [], payload, null, SyncRevisionKind.Put, now));
                var r2 = lib.ExecuteCommand(new NoteWriteCommand("op-same", NoteCommandKind.PutCard, "c1", [], payload, null, SyncRevisionKind.Put, now));
                CheckSuite.Equal(r1.RevisionId, r2.RevisionId, "重复相同命令应返回原修订");
                CheckSuite.Equal(1, lib.GetPendingOutbox().Length, "重复相同命令不得重复入队");

                // 相同 operationId 但载荷不同必须拒绝！
                var tampered = payload with { Content = "tampered-body" };
                var threw = false;
                try { lib.ExecuteCommand(new NoteWriteCommand("op-same", NoteCommandKind.PutCard, "c1", [], tampered, null, SyncRevisionKind.Put, now)); }
                catch (InvalidOperationException) { threw = true; }
                if (!threw) throw new InvalidOperationException("相同 operationId 不同载荷必须被拒绝");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });

        checks.Run("stage1-106-batch-sub-ids-and-draft-excluded-from-outbox", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-s1-106-" + Guid.NewGuid().ToString("N"));
            try
            {
                var identity = new NoteLibraryIdentity("s1-106", "fp", "m", "v", "d", "a", 0, 1, true, DateTimeOffset.UtcNow);
                using var lib = new SqliteNoteLibrary(root, identity);
                var now = DateTimeOffset.UtcNow;
                // 草稿只落本机 Drafts 表，绝不进入 Outbox。
                lib.SaveDraft(new NoteDraft("local-only-draft", []));
                CheckSuite.Equal("local-only-draft", lib.LoadDraft().Text, "草稿应可从 SQLite Drafts 表读回");
                CheckSuite.Equal(0, lib.GetPendingOutbox().Length, "草稿绝不可进入 Outbox");

                // 批量操作使用独立子项 operationId，不得吞掉第二张卡。
                var batchId = "batch-001";
                lib.ExecuteCommand(new NoteWriteCommand($"{batchId}:c1", NoteCommandKind.PutCard, "c1", [], new CardSyncPayload("one", [], [], "t", now, now, false, false, false, null), null, SyncRevisionKind.Put, now));
                lib.ExecuteCommand(new NoteWriteCommand($"{batchId}:c2", NoteCommandKind.PutCard, "c2", [], new CardSyncPayload("two", [], [], "t", now, now, false, false, false, null), null, SyncRevisionKind.Put, now));
                CheckSuite.Equal(2, lib.GetCurrentCards().Length, "批量写入两张卡必须全部成功");
                CheckSuite.Equal(2, lib.GetPendingOutbox().Length, "批量写入两张卡必须产生两条 Outbox 记录");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        });
    }
}
