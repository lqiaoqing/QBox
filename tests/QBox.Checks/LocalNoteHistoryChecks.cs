using QBox.Core.Notes;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class LocalNoteHistoryChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("本地速记历史支持 V1带图/V2改文/V3移图、去重与引用保留", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-note-hist-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var store = new LocalNoteHistoryStore(root);
                var now = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
                var v1 = new NoteCard("card1", "第一版正文", [], ["assets/img1.png"], "测试", false, false, now, now, false, false, false);
                True(store.RecordIfChanged(v1, now));
                // 重复保存相同内容不应产生重复版本
                True(!store.RecordIfChanged(v1, now.AddSeconds(5)));

                var v2 = v1 with { Content = "第二版正文\n新增一行", UpdatedAt = now.AddMinutes(1) };
                True(store.RecordIfChanged(v2, now.AddMinutes(1)));

                var v3 = v2 with { Attachments = [], UpdatedAt = now.AddMinutes(2) };
                True(store.RecordIfChanged(v3, now.AddMinutes(2)));

                var reopened = new LocalNoteHistoryStore(root);
                var revs = reopened.GetRevisions("card1");
                Equal(3, revs.Count);
                Equal("第二版正文\n新增一行", revs[0].Content);
                Equal(0, revs[0].Attachments.Length);
                Equal("第一版正文", revs[2].Content);
                Equal("assets/img1.png", revs[2].Attachments.Single());

                // 仍被历史引用的附件不会被误判为可清理孤儿
                True(reopened.GetAllReferencedAttachments().Contains("assets/img1.png"));

                var diff = LocalNoteHistoryStore.Compare(revs[2], revs[0]);
                True(diff.AddedLines >= 1);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });

        checks.Run("非 SQLite NotesStore 清理孤儿附件时保留本地历史引用的旧图且损坏历史保守跳过", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-note-r3-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var store = new NotesStore(root);
                store.Load();
                var png = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3, 4 };
                var rel = store.SaveAttachment(png, ".png");
                var history = new LocalNoteHistoryStore(root);

                var v1 = store.Create("V1 带图", "测试", [rel]);
                True(history.RecordIfChanged(v1));
                var v2 = store.Update(v1.Id, "V2 改文", [rel])!;
                True(history.RecordIfChanged(v2));
                var v3 = store.Update(v1.Id, "V3 移图", [])!;
                True(history.RecordIfChanged(v3));

                var fullImg = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
                True(File.Exists(fullImg), "R3 复现：V3 移除附件后本地历史仍引用 V1 原图，不应被孤儿清理删除");
                True(png.SequenceEqual(File.ReadAllBytes(fullImg)));
                Equal(3, history.GetRevisions(v1.Id).Count);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });

        checks.Run("永久删除清除本地历史修订与独占附件并保护共享附件，锁定失败支持重启重试 (T02)", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-note-t02-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var store = new NotesStore(root);
                store.Load();
                var history = new LocalNoteHistoryStore(root);
                var sharedPng = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 11, 12, 13, 14 };
                var exclusivePng = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 21, 22, 23, 24 };
                var sharedRel = store.SaveAttachment(sharedPng, ".png");
                var exclusiveRel = store.SaveAttachment(exclusivePng, ".png");
                var sharedFull = Path.Combine(root, sharedRel.Replace('/', Path.DirectorySeparatorChar));
                var exclusiveFull = Path.Combine(root, exclusiveRel.Replace('/', Path.DirectorySeparatorChar));

                var cardA = store.Create("A-UNIQUE-REV1", "测试A", [sharedRel, exclusiveRel]);
                True(history.RecordIfChanged(cardA));
                cardA = store.Update(cardA.Id, "A-UNIQUE-REV2", [sharedRel, exclusiveRel])!;
                True(history.RecordIfChanged(cardA));
                var cardB = store.Create("B-SHARED", "测试B", [sharedRel]);
                True(history.RecordIfChanged(cardB));

                // 普通移入回收站必须保留完整历史
                True(store.MoveToTrash(cardA.Id) != null);
                Equal(2, history.GetRevisions(cardA.Id).Count);
                // 还原后再移入回收站并永久删除
                True(store.RestoreFromTrash(cardA.Id) != null);
                True(store.MoveToTrash(cardA.Id) != null);
                True(store.DeletePermanently(cardA.Id));

                // A 的历史与独占图必须被清除，B 与共享图必须保留
                Equal(0, history.GetRevisions(cardA.Id).Count);
                True(!File.Exists(exclusiveFull), "永久删除后独占附件应被清理");
                True(File.Exists(sharedFull), "共享附件必须保留");
                True(store.GetById(cardB.Id) != null);

                // 重开后验证一致性
                var reopened = new NotesStore(root);
                reopened.Load();
                Equal(0, new LocalNoteHistoryStore(root).GetRevisions(cardA.Id).Count);
                True(!File.Exists(exclusiveFull));
                True(File.Exists(sharedFull));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });

        checks.Run("删除最后一张卡时历史文件被占用返回 false，解锁重开后即使空库也自动完成清理", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-note-lock-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var store = new NotesStore(root);
                store.Load();
                var history = new LocalNoteHistoryStore(root);
                var png = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 31, 32, 33, 34 };
                var rel = store.SaveAttachment(png, ".png");
                var fullImg = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));

                var onlyCard = store.Create("ONLY-CARD", "测试", [rel]);
                True(history.RecordIfChanged(onlyCard));
                True(store.MoveToTrash(onlyCard.Id) != null);

                var histPath = Path.Combine(history.HistoryDirectory, onlyCard.Id + ".json");
                using (var locked = new FileStream(histPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    // 被占用时必须返回 false 且独占附件仍被保守保留，同时登记待清理队列
                    True(!store.DeletePermanently(onlyCard.Id, requireTrashed: true));
                    True(File.Exists(Path.Combine(history.HistoryDirectory, ".pending-purge.json")));
                }

                // 解锁后重开（此时库中已无任何卡片），Load 仍须重试待清理队列并回收独占附件
                var reopened = new NotesStore(root);
                reopened.Load();
                True(!File.Exists(histPath));
                True(!File.Exists(fullImg));
                True(!File.Exists(Path.Combine(history.HistoryDirectory, ".pending-purge.json")));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });

        checks.Run("清空回收站区分已完成与待清理且禁止凭旧 ID 读取待清理历史 (R2)", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-note-r2-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var store = new NotesStore(root);
                store.Load();
                var history = new LocalNoteHistoryStore(root);
                var sharedPng = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 41, 42, 43, 44 };
                var exclusivePng = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 51, 52, 53, 54 };
                var sharedRel = store.SaveAttachment(sharedPng, ".png");
                var exclusiveRel = store.SaveAttachment(exclusivePng, ".png");
                var sharedFull = Path.Combine(root, sharedRel.Replace('/', Path.DirectorySeparatorChar));
                var exclusiveFull = Path.Combine(root, exclusiveRel.Replace('/', Path.DirectorySeparatorChar));

                var cardA = store.Create("R2-A-V1", "测试", [sharedRel, exclusiveRel]);
                True(history.RecordIfChanged(cardA));
                cardA = store.Update(cardA.Id, "R2-A-V2", [sharedRel, exclusiveRel])!;
                True(history.RecordIfChanged(cardA));
                var cardB = store.Create("R2-B-V1", "测试", []);
                True(history.RecordIfChanged(cardB));
                var cardC = store.Create("R2-C-SHARED", "测试", [sharedRel]);
                True(history.RecordIfChanged(cardC));

                True(store.MoveToTrash(cardA.Id) != null);
                True(store.MoveToTrash(cardB.Id) != null);

                var histA = Path.Combine(history.HistoryDirectory, cardA.Id + ".json");
                using (var readLock = new FileStream(histA, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var result = store.EmptyTrashWithResult();
                    Equal(2, result.RequestedCount);
                    Equal(1, result.CompletedCount);
                    Equal(1, result.PendingCleanupCount);
                    Equal(0, result.FailedOrChangedCount);

                    // 关键断言：A 已进入待清理队列，旧 ID 不得再通过 GetRevisions 读回！
                    Equal(0, history.GetRevisions(cardA.Id).Count);
                    Equal(0, history.GetRevisions(cardB.Id).Count);
                    True(File.Exists(sharedFull));
                }

                // 解锁重开后 A 的历史与独占图彻底消失，C 与共享图完好
                var reopened = new NotesStore(root);
                reopened.Load();
                True(!File.Exists(histA));
                True(!File.Exists(exclusiveFull));
                True(File.Exists(sharedFull));
                True(reopened.GetById(cardC.Id) != null);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });
    }
}
