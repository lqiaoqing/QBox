using System.Text;
using QBox.Core.Notes;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class NoteExportChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("速记导出：默认文件名清除格式与非法字符并处理保留名和长度", () =>
        {
            var now = new DateTimeOffset(2026, 12, 18, 22, 15, 30, TimeSpan.FromHours(8));
            Equal("项目 计划 重点.md", NoteMarkdownExporter.BuildDefaultFileName(Card("# 项目 **计划** ==重点==\n正文"), now));
            Equal("a b c d.md", NoteMarkdownExporter.BuildDefaultFileName(Card("a/b:c*?d"), now));
            Equal("_CON.md", NoteMarkdownExporter.BuildDefaultFileName(Card("CON"), now));
            Equal("_con.notes.md", NoteMarkdownExporter.BuildDefaultFileName(Card("con.notes"), now));
            Equal("标题.md", NoteMarkdownExporter.BuildDefaultFileName(Card("  标题...   \n第二行"), now));
            Equal(new string('长', 60) + ".md", NoteMarkdownExporter.BuildDefaultFileName(Card(new string('长', 80)), now));
            Equal("速记_20261218_221530.md", NoteMarkdownExporter.BuildDefaultFileName(Card("```\ncode\n```\n\n![](assets/a.png)\n---"), now));
        });

        checks.Run("速记导出：仅提取和改写代码块与行内代码之外的本地图片链接", () =>
        {
            var markdown = string.Join('\n',
                "![|240](assets/a.png)",
                "行内 ![b](assets/b.png) 和 `![fake](assets/inline.png)`",
                "```md",
                "![fake](assets/fence.png)",
                "```",
                "![网络](https://example.com/a.png)",
                "![重复](assets/a.png)");
            var refs = NoteMarkdownExporter.FindReferencedAssets(markdown);
            Equal(2, refs.Length);
            Equal("assets/a.png", refs[0]);
            Equal("assets/b.png", refs[1]);

            var rewritten = NoteMarkdownExporter.RewriteImageLinks(markdown, "文档.assets");
            True(rewritten.Contains("![|240](文档.assets/a.png)"));
            True(rewritten.Contains("![b](文档.assets/b.png)"));
            True(rewritten.Contains("![fake](assets/inline.png)"));
            True(rewritten.Contains("![fake](assets/fence.png)"));
            True(rewritten.Contains("![网络](https://example.com/a.png)"));
        });

        checks.Run("速记导出：复制行内图片、追加旧附件并输出无 BOM 相对链接文档", () =>
        {
            var root = CreateTempDir();
            try
            {
                var notes = Path.Combine(root, "notes");
                var output = Path.Combine(root, "export");
                Directory.CreateDirectory(output);
                var store = new NotesStore(notes);
                var inline = store.SaveAttachment([137, 80, 78, 71, 1, 2, 3], ".png");
                var legacy = store.SaveAttachment([137, 80, 78, 71, 4, 5, 6], ".png");
                // 正文只引用 inline；legacy 仅存在于旧 Attachments，导出时追加到末尾。
                var card = store.Create($"# 导出测试\n\n![|240]({inline})", "手动速记", [inline, legacy]);

                var target = Path.Combine(output, "导出测试.md");
                var result = NoteMarkdownExporter.Export(store, card, target);
                True(result.Success, result.Error ?? "导出失败");
                Equal(target, result.DocumentPath);
                Equal(2, result.CopiedAssets);
                var assetsDir = Path.Combine(output, "导出测试.assets");
                Equal(assetsDir, result.AssetsDirectory);
                True(Directory.Exists(assetsDir));
                Equal(2, Directory.GetFiles(assetsDir).Length);

                var bytes = File.ReadAllBytes(target);
                True(bytes.Length > 3 && !(bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF), "导出文件不应包含 UTF-8 BOM");
                var text = Encoding.UTF8.GetString(bytes);
                True(text.StartsWith("# 导出测试", StringComparison.Ordinal), "不应包含内部存储元数据");
                True(text.Contains($"![|240](导出测试.assets/{Path.GetFileName(inline)})"), "行内图片未改写为相对链接");
                True(text.Contains($"![](导出测试.assets/{Path.GetFileName(legacy)})"), "旧附件未追加到末尾");
                True(!text.Contains("../assets/"), "仍残留内部附件路径");
                True(!text.Contains("id: ", StringComparison.Ordinal));
            }
            finally { DeleteDir(root); }
        });

        checks.Run("速记导出：重复引用只复制一次，无附件不创建目录", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new NotesStore(Path.Combine(root, "notes"));
                var output = Path.Combine(root, "export");
                Directory.CreateDirectory(output);
                var asset = store.SaveAttachment([1, 2, 3, 4], ".png");
                var card = store.Create($"![a]({asset})\n\n![b]({asset})");
                var result = NoteMarkdownExporter.Export(store, card, Path.Combine(output, "重复.md"));
                True(result.Success, result.Error ?? "导出失败");
                Equal(1, result.CopiedAssets);

                var plain = store.Create("没有图片的纯文本");
                var plainResult = NoteMarkdownExporter.Export(store, plain, Path.Combine(output, "纯文本.md"));
                True(plainResult.Success, plainResult.Error ?? "导出失败");
                Equal(null, plainResult.AssetsDirectory);
                Equal(0, plainResult.CopiedAssets);
                True(!Directory.Exists(Path.Combine(output, "纯文本.assets")));
                Equal("没有图片的纯文本", File.ReadAllText(Path.Combine(output, "纯文本.md")));
            }
            finally { DeleteDir(root); }
        });

        checks.Run("速记导出：缺失附件或非法附件路径中止且不产生产物", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new NotesStore(Path.Combine(root, "notes"));
                var output = Path.Combine(root, "export");
                Directory.CreateDirectory(output);
                var existing = Path.Combine(output, "保留.md");
                File.WriteAllText(existing, "old");

                var missing = store.Create("正文 ![缺失](assets/missing.png)");
                var missingResult = NoteMarkdownExporter.Export(store, missing, existing);
                True(!missingResult.Success);
                True((missingResult.Error ?? "").Contains("缺少附件"));
                Equal("old", File.ReadAllText(existing));
                Equal(1, Directory.GetFileSystemEntries(output).Length);

                var illegal = store.Create("正文", null, ["other/outside.png"]);
                var illegalResult = NoteMarkdownExporter.Export(store, illegal, Path.Combine(output, "非法.md"));
                True(!illegalResult.Success);
                True((illegalResult.Error ?? "").Contains("附件路径无效"));
                Equal(1, Directory.GetFileSystemEntries(output).Length);

                var cardPath = store.ResolveMarkdownPath(missing);
                var cardResult = NoteMarkdownExporter.Export(store, missing, cardPath);
                True(!cardResult.Success);
                True((cardResult.Error ?? "").Contains("原始卡片"));
            }
            finally { DeleteDir(root); }
        });

        checks.Run("速记导出：附件目录冲突自动追加序号并同步链接，旧目录保留", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new NotesStore(Path.Combine(root, "notes"));
                var output = Path.Combine(root, "export");
                Directory.CreateDirectory(output);
                var asset = store.SaveAttachment([9, 8, 7, 6], ".png");
                var card = store.Create($"![图]({asset})");
                var oldDir = Path.Combine(output, "同名.assets");
                Directory.CreateDirectory(oldDir);
                var marker = Path.Combine(oldDir, "keep.txt");
                File.WriteAllText(marker, "keep");

                var target = Path.Combine(output, "同名.md");
                var first = NoteMarkdownExporter.Export(store, card, target);
                True(first.Success, first.Error ?? "导出失败");
                var secondDir = Path.Combine(output, "同名.assets-2");
                Equal(secondDir, first.AssetsDirectory);
                True(File.Exists(marker), "旧附件目录不应被改动");
                True(File.ReadAllText(target).Contains($"同名.assets-2/{Path.GetFileName(asset)}"));

                var second = NoteMarkdownExporter.Export(store, card, target);
                True(second.Success, second.Error ?? "导出失败");
                Equal(Path.Combine(output, "同名.assets-3"), second.AssetsDirectory);
                True(File.ReadAllText(target).Contains($"同名.assets-3/{Path.GetFileName(asset)}"));
            }
            finally { DeleteDir(root); }
        });
    }

    private static NoteCard Card(string content) => new("id", content, [], [], "手动速记", false, false,
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, false, false, false);

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "qbox-export-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
