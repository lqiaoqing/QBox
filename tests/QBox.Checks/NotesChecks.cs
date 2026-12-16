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

        checks.Run("速记 Markdown 解析：支持嵌套组合样式（加粗+高亮+下划线）、有序列表与精确字数统计", () =>
        {
            var inlines = NoteMarkdownParser.ParseInlines("多个**地方==东方<u>大饭店</u>==**");
            True(inlines.Any(i => i.Text == "东方" && (i.Style & (NoteInlineStyle.Bold | NoteInlineStyle.Highlight)) == (NoteInlineStyle.Bold | NoteInlineStyle.Highlight)));
            True(inlines.Any(i => i.Text == "大饭店" && (i.Style & (NoteInlineStyle.Bold | NoteInlineStyle.Highlight | NoteInlineStyle.Underline)) == (NoteInlineStyle.Bold | NoteInlineStyle.Highlight | NoteInlineStyle.Underline)));
            True(!inlines.Any(i => i.Text.Contains("==")));

            var blocks = NoteMarkdownParser.ParseBlocks("1. 第一条\n2. 第二条");
            Equal(2, blocks.Count);
            Equal(NoteBlockKind.OrderedList, blocks[0].Kind);
            Equal(1, blocks[0].OrderNumber);
            Equal(2, blocks[1].OrderNumber);

            Equal(9, NoteMarkdownParser.CountWords("多个**地方==东方大饭店==**"));
        });

        checks.Run("速记待办行原地翻转勾选状态", () =>
        {
            var markdown = "标题\n- [ ] 第一项\n- [x] 第二项";
            var toggled1 = NoteMarkdownParser.ToggleTodoAtLine(markdown, 1);
            Equal("标题\n- [x] 第一项\n- [x] 第二项", toggled1);
            var toggled2 = NoteMarkdownParser.ToggleTodoAtLine(toggled1, 2);
            Equal("标题\n- [x] 第一项\n- [ ] 第二项", toggled2);
        });

        checks.Run("速记存储：增删改、置顶排序、无标签筛选、字数排序与本地 .md 落盘", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new NotesStore(root);
                var c1 = store.Create("发布前检查清单 #发布\n- [ ] 验证安装包", "手动速记");
                var c2 = store.Create("这是一段非常长而且没有打任何标签的速记内容用来测试无标签视图和按字数排序", "来自剪贴板");
                store.TogglePin(c1.Id);

                var mdPath = store.ResolveMarkdownPath(c1);
                True(File.Exists(mdPath));
                True(File.ReadAllText(mdPath).Contains("发布前检查清单"));

                var stats = store.GetStats();
                Equal(2, stats.All);
                Equal(1, stats.Untagged);
                Equal(1, stats.Pinned);
                Equal(1, stats.Todo);
                Equal(0, stats.Trash);

                var byPinyin = store.Query(new NoteQuery("fbqjc"));
                Equal(1, byPinyin.Length);
                Equal(c1.Id, byPinyin[0].Id);
                Equal("发布前检查", store.SearchTerms(c1, "fbqjc").Single());
                Equal("发布", store.SearchTerms(c1, " #发布 ").Single());
                Equal("检查", store.SearchTerms(c1, "检查").Single());
                Equal("手动", store.SearchTerms(c1, "手动").Single());
                Equal(0, store.SearchTerms(c1, " ").Length);

                var byUntagged = store.Query(new NoteQuery(Filter: NoteFilterKind.Untagged));
                Equal(1, byUntagged.Length);
                Equal(c2.Id, byUntagged[0].Id);

                // 取消置顶后验证按字数排序
                store.TogglePin(c1.Id);
                var byWords = store.Query(new NoteQuery(Sort: NoteSortKind.WordCountDesc));
                Equal(c2.Id, byWords[0].Id);

                var reloaded = new NotesStore(root);
                reloaded.Load();
                Equal(2, reloaded.Count);
            }
            finally { DeleteDir(root); }
        });

        checks.Run("速记存储：回收站软删除、恢复、清空与图片附件去重回收", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new NotesStore(root);
                var imgBytes = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3, 4 };
                var a1 = store.SaveAttachment(imgBytes, ".png");
                var a2 = store.SaveAttachment(imgBytes, ".png");
                Equal(a1, a2);

                var c1 = store.Create("碎片一 #整理", "手动速记", [a1]);
                var c2 = store.Create("碎片二 #复盘", "手动速记");

                // 移入回收站后常规视图与标签统计不再包含
                store.MoveToTrash(c2.Id);
                var stats = store.GetStats();
                Equal(1, stats.All);
                Equal(1, stats.Trash);
                Equal(1, store.GetTagCounts().Length);

                // 从回收站恢复
                store.RestoreFromTrash(c2.Id);
                Equal(2, store.GetStats().All);
                Equal(0, store.GetStats().Trash);

                // 多卡合并并移入回收站清空
                var merged = store.MergeCards([c1.Id, c2.Id], archiveOriginals: true);
                True(merged.Content.Contains("碎片一"));
                True(merged.Content.Contains("碎片二"));
                Equal(2, merged.Tags.Length);
                Equal(1, merged.Attachments.Length);

                var fullAsset = store.ResolveAttachmentPath(a1);
                True(File.Exists(fullAsset));
                store.MoveManyToTrash([c1.Id, merged.Id]);
                True(File.Exists(fullAsset)); // 回收站期间保留附件
                Equal(2, store.EmptyTrash());
                True(!File.Exists(fullAsset)); // 清空回收站后孤立附件自动清理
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

        checks.Run("速记标签管理：置顶排序、同名拦截、重命名（含紧邻中文/加粗并跳过代码块和URL）与删标", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new NotesStore(root);
                var c1 = store.Create("放大收到#旧标签 参考 https://example.com#旧标签\n```\n#旧标签 代码内不变\n```", "手动速记");
                var c2 = store.Create("另一条 **#旧标签** #热门", "手动速记");
                var c3 = store.Create("高频 #热门", "手动速记");

                // 置顶低频标签后应排在首位
                True(store.TogglePinTag("旧标签"));
                var tags = store.GetTagCounts();
                Equal("旧标签", tags[0].Tag);
                True(tags[0].IsPinned);

                // 重命名为已存在的同名标签应被拦截且不修改任何卡片
                var dup = store.RenameTag("旧标签", "热门");
                Equal(TagRenameStatus.Duplicate, dup.Status);
                Equal(0, dup.UpdatedCards);
                True(store.GetById(c1.Id)!.Tags.Contains("旧标签"));

                // 合法重命名：同步更新正文与卡片 Tags，保留置顶状态，且代码块与 URL 锚点不变
                var renamed = store.RenameTag("旧标签", "新标签");
                Equal(TagRenameStatus.Success, renamed.Status);
                Equal(2, renamed.UpdatedCards);
                var updated1 = store.GetById(c1.Id)!;
                var updated2 = store.GetById(c2.Id)!;
                True(updated1.Content.Contains("放大收到#新标签"));
                True(updated1.Content.Contains("https://example.com#旧标签"));
                True(updated1.Content.Contains("#旧标签 代码内不变"));
                True(updated1.Tags.Contains("新标签"));
                True(updated2.Content.Contains("**#新标签**"));
                True(updated2.Tags.Contains("新标签"));
                Equal("新标签", store.GetTagCounts()[0].Tag);
                True(store.GetTagCounts()[0].IsPinned);

                // 仅删除标签：卡片正文保留，标签移除
                Equal(2, store.DeleteTag("新标签", moveCardsToTrash: false));
                var stripped1 = store.GetById(c1.Id)!;
                True(!stripped1.IsDeleted);
                Equal(0, stripped1.Tags.Length);
                True(stripped1.Content.Contains("放大收到"));

                // 删除标签和卡片：批量移入回收站
                Equal(2, store.DeleteTag("热门", moveCardsToTrash: true));
                Equal(1, store.GetStats().All);
                Equal(2, store.GetStats().Trash);
                True(store.GetById(c2.Id)!.IsDeleted);
                True(store.GetById(c3.Id)!.IsDeleted);
            }
            finally { DeleteDir(root); }
        });

        checks.Run("速记纯文本导出：去除格式符号并保留结构、待办与 #标签", () =>
        {
            var md = "1. **加粗**与<u>下划线</u>和==高亮== #想法\n- [ ] 待办事项\n```\necho hi\n```";
            var plain = NoteMarkdownParser.ToPlainText(md);
            Equal("1. 加粗与下划线和高亮 #想法\n[ ] 待办事项\necho hi", plain);
        });

        checks.Run("速记草稿持久化：独立保存 draft.json 且孤立清理保护草稿贴图", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new NotesStore(root);
                var img = store.SaveAttachment([137, 80, 78, 71, 9, 8, 7, 6], ".png");
                var card = store.Create("临时卡片", "手动速记");
                store.SaveDraft(new NoteDraft("未发送草稿 #待定", [img]));

                // 即使删除所有正式卡片，草稿引用的图片附件也不应被误删
                store.DeletePermanently(card.Id);
                True(File.Exists(store.ResolveAttachmentPath(img)));

                // 重新加载后草稿正文与待发送图片完好恢复
                var reloaded = new NotesStore(root);
                reloaded.Load();
                var loadedDraft = reloaded.LoadDraft();
                Equal("未发送草稿 #待定", loadedDraft.Text);
                Equal(1, loadedDraft.Attachments.Length);
                Equal(img, loadedDraft.Attachments[0]);
            }
            finally { DeleteDir(root); }
        });
        checks.Run("速记五级混排保留起始编号、层级与待办原始行号", () =>
        {
            var md = "4. 一级\n   - 二级\n     - [ ] 三级\n       1. 四级\n          - 五级\n5. 下一个\n\n---\n- [x] 独立";
            var blocks = NoteMarkdownParser.ParseBlocks(md);
            True(blocks.Select(b => b.ListDepth).SequenceEqual(new[] { 0, 1, 2, 3, 4, 0, 0, 0 }));
            Equal(4, blocks[0].OrderNumber);
            Equal(5, blocks[5].OrderNumber);
            Equal(NoteBlockKind.Divider, blocks[6].Kind);
            Equal(2, blocks[2].LineIndex);
            Equal(md.Replace("[ ] 三级", "[x] 三级"), NoteMarkdownParser.ToggleTodoAtLine(md, blocks[2].LineIndex));
            True(NoteMarkdownParser.ToPlainText(md).Contains("        • 五级"));
        });

        checks.Run("速记管道表格保留转义、空格、列对齐及单列表头", () =>
        {
            var table = NoteMarkdownParser.ParseBlocks("| 项目 | 状态 | 备注 |\n| :--- | :---: | ---: |\n| A\\|B | | C:\\data |\n| X | Y |").Single();
            True(table.ColumnAlignments!.SequenceEqual(new[] { "left", "center", "right" }));
            var rows = table.TableRows!;
            Equal(3, rows.Length);
            Equal("A|B", rows[1][0]);
            Equal("", rows[1][1]);
            Equal(@"C:\data", rows[1][2]);
            Equal("", rows[2][2]);
            Equal(1, NoteMarkdownParser.ParseBlocks("| 列 |\n| --- |\n| 值 |").Single().TableRows![1].Length);
            True(NoteMarkdownParser.ParseBlocks("A | B\n---\n文字").All(b => b.Kind != NoteBlockKind.Table));
        });

        checks.Run("速记扩展 Markdown 解析：斜体、命名链接与 GFM 表格（含纯文本导出与字数统计）", () =>
        {
            var md = """
                     # 主标题
                     这是 *斜体*、**粗体** 与 [QBox 主页](https://example.com/qbox) 以及 2 * 3 = 6。
                     | 编号 | 模块 | 状态 |
                     | :--- | :---: | ---: |
                     | 1 | **速记** | 已完成 |
                     | 2 | 跳转 | 进行中 |
                     """;
            var blocks = NoteMarkdownParser.ParseBlocks(md);
            Equal(3, blocks.Count);
            Equal(NoteBlockKind.Heading, blocks[0].Kind);
            Equal(1, blocks[0].Level);
            Equal(NoteBlockKind.Paragraph, blocks[1].Kind);
            Equal(NoteBlockKind.Table, blocks[2].Kind);
            var rows = blocks[2].TableRows;
            True(rows != null);
            Equal(3, rows!.Length);
            Equal("模块", rows[0][1]);
            Equal("**速记**", rows[1][1]);

            var inlines = NoteMarkdownParser.ParseInlines(blocks[1].Text);
            True(inlines.Any(x => x.Text == "斜体" && (x.Style & NoteInlineStyle.Italic) != 0));
            True(inlines.Any(x => x.Text == "粗体" && (x.Style & NoteInlineStyle.Bold) != 0));
            True(inlines.Any(x => x.Kind == NoteInlineKind.Link && x.Text == "QBox 主页" && x.Url == "https://example.com/qbox"));
            // 乘号前后有空格，不应被误判为斜体
            True(!inlines.Any(x => (x.Style & NoteInlineStyle.Italic) != 0 && x.Text.Contains('3')));

            var plain = NoteMarkdownParser.ToPlainText(md);
            True(plain.Contains("QBox 主页"));
            True(plain.Contains("1 | 速记 | 已完成"));
            True(NoteMarkdownParser.CountWords(md) > 20);

            // 颜色边界不能往正文添加空格，组合样式在卡片中仍要保留全部标记。
            var combined = NoteMarkdownParser.ParseInlines("***<u>组合</u>***").Single();
            Equal("组合", combined.Text);
            Equal(NoteInlineStyle.Bold | NoteInlineStyle.Italic | NoteInlineStyle.Underline, combined.Style);
            var adjacent = NoteMarkdownParser.ParseInlines("==[green]123====[blue]45==6");
            Equal("123456", string.Concat(adjacent.Select(x => x.Text)));
            Equal("green", adjacent[0].HighlightColor!);
            Equal("blue", adjacent[1].HighlightColor!);

            // 验证多色高亮解析与纯文本剥离
            var hlMd = "==默认黄== 与 ==[green]柔绿高亮== 和 ==[blue]浅蓝==";
            var hlInlines = NoteMarkdownParser.ParseInlines(hlMd);
            True(hlInlines.Any(x => x.Text == "默认黄" && x.HighlightColor == "yellow"));
            True(hlInlines.Any(x => x.Text == "柔绿高亮" && x.HighlightColor == "green"));
            True(hlInlines.Any(x => x.Text == "浅蓝" && x.HighlightColor == "blue"));
            Equal("默认黄 与 柔绿高亮 和 浅蓝", NoteMarkdownParser.ToPlainText(hlMd));
        });

        checks.Run("速记清理资源时保留其他卡片编辑中的图片，取消后可回收", () =>
        {
            var dir = CreateTempDir();
            try
            {
                var store = new NotesStore(dir);
                store.Load();
                var card = store.Create("另一张卡片");
                var image = store.SaveAttachment([1, 2, 3]);
                var file = store.ResolveAttachmentPath(image);
                store.PendingDrafts = () => [new NoteDraft($"![]({image})", [])];
                store.Update(card.Id, "触发清理", []);
                True(File.Exists(file));
                store.PendingDrafts = null;
                store.Update(card.Id, "取消编辑后再次清理", []);
                True(!File.Exists(file));
            }
            finally { DeleteDir(dir); }
        });

        checks.Run("速记正文任意位置行内插图：解析、字数排除、含图片筛选与孤儿资源保护", () =>
        {
            var dir = CreateTempDir();
            try
            {
                var store = new NotesStore(dir);
                store.Load();
                var imgRel = store.SaveAttachment([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], ".png");
                var imgFull = store.ResolveAttachmentPath(imgRel);
                True(File.Exists(imgFull));

                var md = $"第一段\n\n![]({imgRel})\n\n第二段";
                var blocks = NoteMarkdownParser.ParseBlocks(md);
                Equal(3, blocks.Count);
                Equal(NoteBlockKind.Paragraph, blocks[0].Kind);
                Equal(NoteBlockKind.Image, blocks[1].Kind);
                Equal(imgRel.Replace('\\', '/'), blocks[1].ImagePath!);
                Equal(NoteBlockKind.Paragraph, blocks[2].Kind);
                Equal(6, NoteMarkdownParser.CountWords(md));

                var card = store.Create(md, "测试", []);
                True(card.HasImage);
                Equal(1, store.GetStats().Image);
                Equal(1, store.Query(new NoteQuery(Filter: NoteFilterKind.Image)).Length);

                // 重载并触发孤儿资源清理：正文中引用的行内图片必须保留，不可误删。
                var reloaded = new NotesStore(dir);
                reloaded.Load();
                True(File.Exists(imgFull));
                Equal(1, reloaded.GetStats().Image);

                // 彻底删除卡片后，未被引用的行内图片应被自动清理。
                reloaded.MoveToTrash(card.Id);
                reloaded.DeletePermanently(card.Id);
                True(!File.Exists(imgFull));
            }
            finally { DeleteDir(dir); }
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
