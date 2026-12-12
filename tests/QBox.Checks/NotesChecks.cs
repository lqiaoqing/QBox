using QBox.Core.Notes;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class NotesChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("速记 Markdown 解析：提取中英文标签并忽略代码块和 URL 锚点", () =>
        {
            var markdown = """
                排查日志 #开发 #WPF/性能优化
                参考 https://example.com/docs#section1
                ```bash
                # 这里是注释，不应被识别为标签
                echo ok
                ```
                - [ ] 补齐测试 #开发
                - [x] 已完成
                """;
            var tags = NoteMarkdownParser.ExtractTags(markdown);
            Equal(2, tags.Length);
            Equal("开发", tags[0]);
            Equal("WPF/性能优化", tags[1]);

            var (hasTodo, hasUnfinished, hasCode) = NoteMarkdownParser.AnalyzeFeatures(markdown);
            True(hasTodo);
            True(hasUnfinished);
            True(hasCode);
        });

        checks.Run("速记待办行原地翻转勾选状态", () =>
        {
            var markdown = "标题\n- [ ] 第一项\n- [x] 第二项";
            var toggled1 = NoteMarkdownParser.ToggleTodoAtLine(markdown, 1);
            Equal("标题\n- [x] 第一项\n- [x] 第二项", toggled1);
            var toggled2 = NoteMarkdownParser.ToggleTodoAtLine(toggled1, 2);
            Equal("标题\n- [x] 第一项\n- [ ] 第二项", toggled2);
        });

        checks.Run("速记存储：增删改、置顶排序、中文/拼音搜索与本地 .md 落盘", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new NotesStore(root);
                var c1 = store.Create("发布前检查清单 #发布\n- [ ] 验证安装包", "手动速记");
                var c2 = store.Create("纯文字收进收集箱，暂时不打标签", "来自剪贴板");
                store.TogglePin(c1.Id);

                // 本地 .md 文件真实可读
                var mdPath = store.ResolveMarkdownPath(c1);
                True(File.Exists(mdPath));
                var mdText = File.ReadAllText(mdPath);
                True(mdText.Contains("发布前检查清单"));

                // 统计与筛选
                var stats = store.GetStats();
                Equal(2, stats.All);
                Equal(1, stats.Inbox);
                Equal(1, stats.Pinned);
                Equal(1, stats.Todo);

                // 拼音首字母与标签搜索
                var byPinyin = store.Query(new NoteQuery("fbqjc"));
                Equal(1, byPinyin.Length);
                Equal(c1.Id, byPinyin[0].Id);

                var byTag = store.Query(new NoteQuery("#发布"));
                Equal(1, byTag.Length);
                Equal(c1.Id, byTag[0].Id);

                // 重新加载校验持久性
                var reloaded = new NotesStore(root);
                reloaded.Load();
                Equal(2, reloaded.Count);
                Equal(c1.Id, reloaded.Query()[0].Id);
                True(reloaded.Query()[0].IsPinned);
            }
            finally { DeleteDir(root); }
        });

        checks.Run("速记存储：图片附件去重、删除回收与多卡一键合并", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new NotesStore(root);
                var imgBytes = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3, 4 };
                var a1 = store.SaveAttachment(imgBytes, ".png");
                var a2 = store.SaveAttachment(imgBytes, ".png");
                Equal(a1, a2); // 内容哈希去重

                var c1 = store.Create("碎片一 #整理", "手动速记", [a1]);
                var c2 = store.Create("碎片二 #复盘", "手动速记");

                var merged = store.MergeCards([c1.Id, c2.Id], archiveOriginals: true);
                True(merged.Content.Contains("碎片一"));
                True(merged.Content.Contains("碎片二"));
                Equal(2, merged.Tags.Length);
                Equal(1, merged.Attachments.Length);

                var stats = store.GetStats();
                Equal(1, stats.All);
                Equal(2, stats.Archived);

                // 删除所有引用该附件的卡片后，孤立附件被清理
                var fullAsset = store.ResolveAttachmentPath(a1);
                True(File.Exists(fullAsset));
                store.Delete(c1.Id);
                True(File.Exists(fullAsset)); // merged 仍引用
                store.Delete(merged.Id);
                True(!File.Exists(fullAsset));
            }
            finally { DeleteDir(root); }
        });

        checks.Run("速记存储：索引损坏时保留原文件不覆盖", () =>
        {
            var root = CreateTempDir();
            try
            {
                Directory.CreateDirectory(root);
                var indexPath = Path.Combine(root, "index.json");
                File.WriteAllText(indexPath, "{ broken json");

                var store = new NotesStore(root);
                Throws<System.Text.Json.JsonException>(store.Load);
                Equal("{ broken json", File.ReadAllText(indexPath));
            }
            finally { DeleteDir(root); }
        });
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "qbox-notes-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDir(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }
}
