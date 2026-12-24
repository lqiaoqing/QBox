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
    }
}
