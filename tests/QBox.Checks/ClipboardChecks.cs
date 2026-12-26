using System.Text;
using QBox.Core.Clipboard;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class ClipboardChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("剪贴板索引被占用时保留旧正文，解除占用后合并会话记录", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new ClipboardStore(root);
                var text = new string('a', 6000);
                var item = store.Add(new(ClipboardEntryKind.Text, Text: text))!;
                store.TogglePin(item.Id);
                store.Save();
                var retry = new ClipboardStore(root);
                using (File.Open(Path.Combine(root, "index.json"), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Throws<IOException>(retry.Load);
                    retry.Add(new(ClipboardEntryKind.Text, Text: "新记录"));
                    Throws<IOException>(retry.Save);
                }
                retry.Save();
                store.Load();
                Equal(2, store.Count);
                Equal(text, store.ReadText(store.FindById(item.Id)!));
            }
            finally { DeleteDir(root); }
        });
        checks.Run("编辑长文本在提交前中断或失败仍可读取原文", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new ClipboardStore(root);
                var text = new string('x', 6000);
                var item = store.Add(new(ClipboardEntryKind.Text, Text: text))!;
                store.Save();
                store.UpdateText(item.Id, new string('y', 6500));
                using (File.Open(Path.Combine(root, "index.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    // Windows 文件系统对被占用目标的替换可返回拒绝访问或共享冲突。
                    try { store.Save(); throw new InvalidOperationException("锁定索引不应可替换"); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
                var reopened = new ClipboardStore(root);
                reopened.Load();
                Equal(text, reopened.ReadText(reopened.FindById(item.Id)!));
                reopened.UpdateText(item.Id, "已提交");
                reopened.Save();
                Equal(0, Directory.GetFiles(Path.Combine(root, "blobs")).Length);
            }
            finally { DeleteDir(root); }
        });
        checks.Run("剪贴板备份合并升级同正文的纯文本并保留 HTML", () =>
        {
            var root = CreateTempDir();
            try
            {
                var archive = Path.Combine(root, "backup.qboxclip");
                var source = new ClipboardStore(Path.Combine(root, "source"));
                var destination = new ClipboardStore(Path.Combine(root, "destination"));
                var html = Encoding.UTF8.GetBytes("<b>同一正文</b>");
                var rich = source.Add(new(ClipboardEntryKind.Html, Text: "同一正文", HtmlBytes: html))!;
                var plain = destination.Add(new(ClipboardEntryKind.Text, Text: "同一正文"))!;
                source.ExportArchive(archive, pinnedOnly: false);
                destination.ImportArchive(archive);
                var merged = destination.Query(null).Single();
                Equal(plain.Id, merged.Id);
                Equal(ClipboardEntryKind.Html, merged.Kind);
                Equal(rich.ByteSize, merged.ByteSize);
                True(html.SequenceEqual(destination.ReadHtmlBytes(merged)!));
            }
            finally { Directory.Delete(root, recursive: true); }
        });
        checks.Run("剪贴板重复项目和主动清理均淘汰过期的非置顶项", () =>
        {
            var root = CreateTempDir();
            try
            {
                var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
                var store = new ClipboardStore(root, retentionDays: 1, timeProvider: clock);
                var pinned = store.Add(new(ClipboardEntryKind.Text, Text: "置顶"))!;
                store.TogglePin(pinned.Id);
                store.Add(new(ClipboardEntryKind.Text, Text: "旧项目"));
                clock.Advance(TimeSpan.FromHours(20));
                var recent = store.Add(new(ClipboardEntryKind.Text, Text: "近期"))!;
                clock.Advance(TimeSpan.FromHours(6));
                Equal(recent.Id, store.Add(new(ClipboardEntryKind.Text, Text: "近期"))!.Id);
                Equal(2, store.Count);
                clock.Advance(TimeSpan.FromDays(2));
                True(store.PruneExpired());
                Equal(pinned.Id, store.Query(null).Single().Id);
                True(!store.PruneExpired());
            }
            finally { Directory.Delete(root, recursive: true); }
        });
        checks.Run("剪贴板采集文本、HTML、图片、文件并按哈希去重顶前", () =>
        {
            var root = CreateTempDir();
            try
            {
                var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero));
                var store = new ClipboardStore(root, timeProvider: clock);

                var text = store.Add(new(ClipboardEntryKind.Text, Text: "项目会议纪要"));
                True(text != null);
                clock.Advance(TimeSpan.FromSeconds(1));
                var html = store.Add(new(ClipboardEntryKind.Html, Text: "富文本标题", HtmlBytes: Encoding.UTF8.GetBytes("<b>富文本标题</b>")));
                clock.Advance(TimeSpan.FromSeconds(1));
                var image = store.Add(new(ClipboardEntryKind.Image, ImageBytes: [137, 80, 78, 71, 1, 2, 3], ImageWidth: 320, ImageHeight: 180));
                clock.Advance(TimeSpan.FromSeconds(1));
                var files = store.Add(new(ClipboardEntryKind.Files, Files: [@"C:\docs\计划.docx", @"C:\docs\草图.png"]));
                Equal(4, store.Count);
                True(html != null && image != null && files != null);

                // 重复复制第一条文本，应去重并回到首位
                clock.Advance(TimeSpan.FromSeconds(1));
                var dedup = store.Add(new(ClipboardEntryKind.Text, Text: "项目会议纪要"));
                Equal(4, store.Count);
                Equal(text!.Id, dedup!.Id);
                Equal(text.Id, store.Query(null)[0].Id);

                // 同文本不同格式（如 Electron/浏览器反复生成的不同 HTML 包装）应按纯文本统一去重
                clock.Advance(TimeSpan.FromSeconds(1));
                var htmlDup1 = store.Add(new(ClipboardEntryKind.Html, Text: "富文本标题", HtmlBytes: Encoding.UTF8.GetBytes("<div>富文本标题-v1</div>")));
                var htmlDup2 = store.Add(new(ClipboardEntryKind.Html, Text: "富文本标题", HtmlBytes: Encoding.UTF8.GetBytes("<span>富文本标题-v2</span>")));
                Equal(4, store.Count);
                Equal(html!.Id, htmlDup1!.Id);
                Equal(html.Id, htmlDup2!.Id);

                // 测试同分组内上移/下移并持久化
                var beforeMove = store.Query(null);
                True(store.Move(beforeMove[1].Id, -1));
                Equal(beforeMove[1].Id, store.Query(null)[0].Id);

                store.Save();
                var reloaded = new ClipboardStore(root, timeProvider: clock);
                reloaded.Load();
                Equal(4, reloaded.Count);
                Equal("项目会议纪要", reloaded.ReadText(reloaded.FindById(text.Id)!));
                True(reloaded.GetImageBlobPath(reloaded.FindById(image!.Id)!) != null);
                True(reloaded.ReadHtmlBytes(reloaded.FindById(html!.Id)!) != null);
            }
            finally { DeleteDir(root); }
        });

        checks.Run("剪贴板置顶条目不参与容量与过期淘汰且清理孤儿 blob", () =>
        {
            var root = CreateTempDir();
            try
            {
                var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
                var store = new ClipboardStore(root, maxEntries: 10, retentionDays: 7, timeProvider: clock);

                var longPinned = new string('A', ClipboardLimits.InlineTextThresholdBytes + 256);
                var pinned = store.Add(new(ClipboardEntryKind.Text, Text: longPinned))!;
                store.TogglePin(pinned.Id);
                True(pinned.TextBlobName != null);

                clock.Advance(TimeSpan.FromDays(10));
                var expiredCandidate = store.Add(new(ClipboardEntryKind.Image, ImageBytes: [1, 2, 3, 4], ImageWidth: 10, ImageHeight: 10))!;
                True(expiredCandidate.PayloadBlobName != null);
                var expiredBlobPath = store.GetImageBlobPath(expiredCandidate)!;
                True(File.Exists(expiredBlobPath));

                // 推进 8 天后加入新条目，过期的未置顶图片应被淘汰且 blob 被删除，置顶长文本保留
                clock.Advance(TimeSpan.FromDays(8));
                for (var i = 0; i < 12; i++)
                {
                    clock.Advance(TimeSpan.FromMinutes(1));
                    store.Add(new(ClipboardEntryKind.Text, Text: "entry-" + i));
                }

                True(store.FindById(pinned.Id) != null);
                True(store.FindById(expiredCandidate.Id) == null);
                store.Save();
                True(!File.Exists(expiredBlobPath));
                Equal(11, store.Count); // 1 置顶 + 10 未置顶上限
            }
            finally { DeleteDir(root); }
        });

        checks.Run("剪贴板连续命中优先并搜索长文本正文", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new ClipboardStore(root);
                var exact = store.Add(new(ClipboardEntryKind.Text, Text: "001"))!;
                var suffix = store.Add(new(ClipboardEntryKind.Text, Text: "866784062116001"))!;
                var loose = store.Add(new(ClipboardEntryKind.Text, Text: "0901 item"))!;
                var pinned = store.Add(new(ClipboardEntryKind.Text, Text: "01001 saved"))!;
                store.TogglePin(pinned.Id);
                var longEntry = store.Add(new(ClipboardEntryKind.Text,
                    Text: new string('z', ClipboardLimits.InlineTextThresholdBytes + 1) + " 866784062116001"))!;
                store.Save();
                var reopened = new ClipboardStore(root);
                reopened.Load();

                var hits = reopened.Query("001");
                Equal(pinned.Id, hits[0].Id);
                Equal(exact.Id, hits[1].Id);
                Equal(suffix.Id, hits[2].Id);
                Equal(longEntry.Id, hits[3].Id);
                Equal(loose.Id, hits[4].Id);
            }
            finally { DeleteDir(root); }
        });

        checks.Run("剪贴板支持类型筛选与中文拼音模糊搜索", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new ClipboardStore(root);
                store.Add(new(ClipboardEntryKind.Text, Text: "产品设计评审纪要"));
                store.Add(new(ClipboardEntryKind.Html, Text: "Alpha Release Notes", HtmlBytes: Encoding.UTF8.GetBytes("<p>Alpha</p>")));
                store.Add(new(ClipboardEntryKind.Image, ImageBytes: [9, 8, 7], ImageWidth: 100, ImageHeight: 100));
                store.Add(new(ClipboardEntryKind.Files, Files: [@"C:\Sample\汇报材料.pptx"]));

                Equal(2, store.Query(null, ClipboardFilterKind.Text).Count);
                Equal(1, store.Query(null, ClipboardFilterKind.Image).Count);
                Equal(1, store.Query(null, ClipboardFilterKind.Files).Count);

                var pinyin = store.Query("cpsj", ClipboardFilterKind.Text);
                Equal(1, pinyin.Count);
                True(pinyin[0].Summary.Contains("产品设计", StringComparison.Ordinal));

                var fileQuery = store.Query("hbcl", ClipboardFilterKind.Files);
                Equal(1, fileQuery.Count);
            }
            finally { DeleteDir(root); }
        });

        checks.Run("剪贴板编辑、删除、清空未置顶与体积护栏", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new ClipboardStore(root);
                var first = store.Add(new(ClipboardEntryKind.Text, Text: "原始文本"))!;
                store.TogglePin(first.Id);
                var second = store.Add(new(ClipboardEntryKind.Text, Text: "待删除文本"))!;
                var tooBig = store.Add(new(ClipboardEntryKind.Text, Text: new string('x', ClipboardLimits.MaxTextBytes + 1)));
                True(tooBig == null);

                var edited = store.UpdateText(first.Id, "已编辑文本")!;
                Equal("已编辑文本", store.ReadText(edited));
                True(edited.IsPinned);

                Equal(1, store.ClearUnpinned());
                True(store.FindById(second.Id) == null);
                True(store.FindById(first.Id) != null);
                True(store.Delete(first.Id));
                Equal(0, store.Count);
            }
            finally { DeleteDir(root); }
        });

        checks.Run("剪贴板隐私标记过滤", () =>
        {
            True(ClipboardPrivacy.ShouldIgnore([ClipboardPrivacy.ExcludeFromMonitorFormat]));
            True(ClipboardPrivacy.ShouldIgnore([ClipboardPrivacy.ViewerIgnoreFormat]));
            True(ClipboardPrivacy.ShouldIgnore(["CF_UNICODETEXT"], canIncludeInHistory: false));
            True(!ClipboardPrivacy.ShouldIgnore(["CF_UNICODETEXT", "HTML Format"], canIncludeInHistory: true));
        });

        checks.Run("500 条混合剪贴板历史采集与检索性能在预期阈值内", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new ClipboardStore(root, maxEntries: 500, retentionDays: 30);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                for (var i = 0; i < 450; i++)
                    store.Add(new(ClipboardEntryKind.Text, Text: $"剪贴板历史条目 {i} 项目文档 Alpha-{i}"));
                var textElapsedMs = sw.Elapsed.TotalMilliseconds;

                var fakePng = new byte[4096];
                fakePng[0] = 0x89; fakePng[1] = 0x50; fakePng[2] = 0x4E; fakePng[3] = 0x47;
                for (var i = 0; i < 50; i++)
                {
                    fakePng[16] = (byte)(i + 1);
                    store.Add(new(ClipboardEntryKind.Image, ImageBytes: (byte[])fakePng.Clone(), ImageWidth: 800, ImageHeight: 600));
                }
                Equal(500, store.Count);

                // 预热一次拼音表后测量 500 条检索耗时
                _ = store.Query("wda");
                sw.Restart();
                var hits = store.Query("xmwda", ClipboardFilterKind.Text);
                var queryElapsedMs = sw.Elapsed.TotalMilliseconds;

                True(hits.Count > 0);
                True(textElapsedMs < 1500);
                True(queryElapsedMs < 50);
            }
            finally { DeleteDir(root); }
        });

        checks.Run("剪贴板正文跨块匹配、编辑后缓存失效和取消", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new ClipboardStore(root);
                // 把代理对切在第一个 16K 字符块的末尾，正文后半段应仍可匹配。
                var body = new string('a', 16383) + "🌊测AbC试" + new string('b', 4096);
                var entry = store.Add(new(ClipboardEntryKind.Text, Text: body))!;
                Equal(entry.Id, store.Query("a🌊测aBc试").Single().Id);
                Equal(entry.Id, store.Query("bbb").Single().Id);
                Throws<OperationCanceledException>(() => store.Query("abc", cancellationToken: new(true)));
                store.UpdateText(entry.Id, "修改后");
                Equal(0, store.Query("aaa").Count);
                Equal(entry.Id, store.Query("xgh").Single().Id);
            }
            finally { DeleteDir(root); }
        });

        checks.Run("剪贴板归档包支持全部与仅置顶导出，以及跨库无损合并导入", () =>
        {
            var srcDir = CreateTempDir();
            var dstDir = CreateTempDir();
            var archiveAll = Path.Combine(srcDir, "all.qboxclip");
            var archivePinned = Path.Combine(srcDir, "pinned.qboxclip");
            try
            {
                var src = new ClipboardStore(srcDir);
                var longText = new string('B', ClipboardLimits.InlineTextThresholdBytes + 128);
                var pinned = src.Add(new(ClipboardEntryKind.Text, Text: longText))!;
                src.TogglePin(pinned.Id);
                var img = src.Add(new(ClipboardEntryKind.Image, ImageBytes: [137, 80, 78, 71, 5, 6, 7, 8], ImageWidth: 64, ImageHeight: 64))!;
                var shared = src.Add(new(ClipboardEntryKind.Text, Text: "共同片段"))!;

                var expAll = src.ExportArchive(archiveAll, pinnedOnly: false);
                Equal(3, expAll.TotalCount);
                Equal(1, expAll.PinnedCount);

                var expPinned = src.ExportArchive(archivePinned, pinnedOnly: true);
                Equal(1, expPinned.TotalCount);
                Equal(1, expPinned.PinnedCount);

                var dst = new ClipboardStore(dstDir);
                var dstShared = dst.Add(new(ClipboardEntryKind.Text, Text: "共同片段"))!;
                dst.TogglePin(dstShared.Id);
                dst.Add(new(ClipboardEntryKind.Text, Text: "目标库原有条目"));

                var imp = dst.ImportArchive(archiveAll);
                Equal(2, imp.AddedCount);
                Equal(1, imp.MergedCount);
                Equal(4, imp.TotalCount);

                var importedPinned = dst.Query(null).First(e => e.Summary.StartsWith("BBB", StringComparison.Ordinal));
                True(importedPinned.IsPinned);
                Equal(longText, dst.ReadText(importedPinned));

                var importedImg = dst.Query(null, ClipboardFilterKind.Image)[0];
                True(dst.GetImageBlobPath(importedImg) != null);

                // 本地原本置顶的共同条目在合并后仍保持置顶
                True(dst.FindById(dstShared.Id)!.IsPinned);
            }
            finally
            {
                DeleteDir(srcDir);
                DeleteDir(dstDir);
            }
        });

        checks.Run("剪贴板长文本72000字与PNG往返一致，缺正文导出中止并保留旧好包", () =>
        {
            var srcDir = CreateTempDir();
            var restoreDir = CreateTempDir();
            var archive = Path.Combine(srcDir, "good.qboxclip");
            try
            {
                var src = new ClipboardStore(srcDir);
                var longText = string.Concat(Enumerable.Repeat("ABC123", 12000));
                Equal(72000, longText.Length);
                var pngBytes = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3, 4, 5, 6, 7, 8 };
                var textEntry = src.Add(new(ClipboardEntryKind.Text, Text: longText))!;
                var imgEntry = src.Add(new(ClipboardEntryKind.Image, ImageBytes: pngBytes, ImageWidth: 32, ImageHeight: 32))!;
                src.Save();

                src.ExportArchive(archive);

                // 空库恢复逐字、逐字节一致
                var restored = new ClipboardStore(restoreDir);
                var imp = restored.ImportArchive(archive);
                Equal(2, imp.AddedCount);
                Equal(0, imp.CorruptedCount);
                var rText = restored.Query(null, ClipboardFilterKind.Text).Single();
                Equal(longText, restored.ReadText(rText));
                var rImg = restored.Query(null, ClipboardFilterKind.Image).Single();
                True(pngBytes.SequenceEqual(File.ReadAllBytes(restored.GetImageBlobPath(rImg)!)));

                // 移开 blobs 后覆盖导出应失败，旧好包仍完整可读
                var blobsDir = Path.Combine(srcDir, "blobs");
                var movedBlobsDir = Path.Combine(srcDir, "blobs.moved");
                Directory.Move(blobsDir, movedBlobsDir);
                var oldArchiveBytes = File.ReadAllBytes(archive);
                InvalidDataException? error = null;
                try { src.ExportArchive(archive); }
                catch (InvalidDataException ex) { error = ex; }
                True(error != null && error.Message.Contains("2 条", StringComparison.Ordinal));
                True(oldArchiveBytes.SequenceEqual(File.ReadAllBytes(archive)));

                // 重复采集同一长文本与 PNG 后应自修复缺失正文文件
                True(src.ReadText(textEntry).Length == 0);
                True(src.GetImageBlobPath(imgEntry) == null);
                src.Add(new(ClipboardEntryKind.Text, Text: longText));
                src.Add(new(ClipboardEntryKind.Image, ImageBytes: pngBytes, ImageWidth: 32, ImageHeight: 32));
                src.Save();
                Equal(longText, src.ReadText(src.FindById(textEntry.Id)!));
                True(pngBytes.SequenceEqual(File.ReadAllBytes(src.GetImageBlobPath(src.FindById(imgEntry.Id)!)!)));
            }
            finally
            {
                DeleteDir(srcDir);
                DeleteDir(restoreDir);
            }
        });

        checks.Run("剪贴板导入损坏包隔离缺失项并保留置顶手动顺序B、C、A", () =>
        {
            var srcDir = CreateTempDir();
            var emptyDstDir = CreateTempDir();
            var mergeDstDir = CreateTempDir();
            var brokenArchive = Path.Combine(srcDir, "broken.qboxclip");
            var orderArchive = Path.Combine(srcDir, "order.qboxclip");
            try
            {
                var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
                var src = new ClipboardStore(srcDir, timeProvider: clock);
                var a = src.Add(new(ClipboardEntryKind.Text, Text: "A"))!;
                clock.Advance(TimeSpan.FromMinutes(1));
                var b = src.Add(new(ClipboardEntryKind.Text, Text: "B"))!;
                clock.Advance(TimeSpan.FromMinutes(1));
                var c = src.Add(new(ClipboardEntryKind.Text, Text: "C"))!;
                src.TogglePin(a.Id);
                src.TogglePin(b.Id);
                src.TogglePin(c.Id);
                // 调整为 B, C, A 手动顺序
                True(src.Move(b.Id, -1));
                Equal("B,C,A", string.Join(",", src.Query(null).Select(e => e.Summary)));
                src.ExportArchive(orderArchive);

                // 空库恢复应保留 B, C, A 顺序
                var emptyDst = new ClipboardStore(emptyDstDir);
                var emptyImp = emptyDst.ImportArchive(orderArchive);
                Equal(3, emptyImp.AddedCount);
                Equal("B,C,A", string.Join(",", emptyDst.Query(null).Select(e => e.Summary)));

                // 合并到已有本地置顶库时，本地置顶顺序保持在前，新增置顶按备份顺序追加
                var mergeDst = new ClipboardStore(mergeDstDir);
                var x = mergeDst.Add(new(ClipboardEntryKind.Text, Text: "X"))!;
                var y = mergeDst.Add(new(ClipboardEntryKind.Text, Text: "Y"))!;
                mergeDst.TogglePin(x.Id);
                mergeDst.TogglePin(y.Id);
                Equal("Y,X", string.Join(",", mergeDst.Query(null).Select(e => e.Summary)));
                mergeDst.ImportArchive(orderArchive);
                Equal("Y,X,B,C,A", string.Join(",", mergeDst.Query(null).Select(e => e.Summary)));

                // 构造缺正文的损坏旧包：损坏项不入库，有效项正常导入
                var good = src.Add(new(ClipboardEntryKind.Text, Text: "有效短文本"))!;
                var missingLong = src.Add(new(ClipboardEntryKind.Text, Text: new string('M', 6000)))!;
                src.ExportArchive(brokenArchive);
                using (var fs = new FileStream(brokenArchive, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                using (var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Update))
                {
                    zip.GetEntry("blobs/" + missingLong.TextBlobName)?.Delete();
                }

                var target = new ClipboardStore(CreateTempDir());
                try
                {
                    var brokenImp = target.ImportArchive(brokenArchive);
                    Equal(1, brokenImp.CorruptedCount);
                    True(target.Query(null).Any(e => e.Summary == good.Summary));
                    True(!target.Query(null).Any(e => e.Summary.StartsWith("MMM", StringComparison.Ordinal)));
                }
                finally { DeleteDir(target.DirectoryPath); }
            }
            finally
            {
                DeleteDir(srcDir);
                DeleteDir(emptyDstDir);
                DeleteDir(mergeDstDir);
            }
        });

        checks.Run("剪贴板编辑def为abc时合并重复项并保留置顶与HTML载荷", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new ClipboardStore(root);
                var html = Encoding.UTF8.GetBytes("<b>abc</b>");
                var abc = store.Add(new(ClipboardEntryKind.Html, Text: "abc", HtmlBytes: html))!;
                var def = store.Add(new(ClipboardEntryKind.Text, Text: "def"))!;
                store.TogglePin(def.Id);

                var merged = store.UpdateText(def.Id, "abc")!;
                Equal(1, store.Count);
                True(merged.IsPinned);
                Equal(ClipboardEntryKind.Html, merged.Kind);
                True(html.SequenceEqual(store.ReadHtmlBytes(merged)!));
                Equal(abc.Id, merged.Id);
            }
            finally { DeleteDir(root); }
        });

        checks.Run("快捷粘贴拒绝图片纯文本、缺图不误清空并支持取消保护", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new ClipboardStore(root);
                var text = store.Add(new(ClipboardEntryKind.Text, Text: "hello"))!;
                var img = store.Add(new(ClipboardEntryKind.Image, ImageBytes: [137, 80, 78, 71, 1, 2, 3, 4], ImageWidth: 1, ImageHeight: 1))!;
                var files = store.Add(new(ClipboardEntryKind.Files, Files: [@"C:\demo\a.txt"]));
                True(QBox.Windows.Clipboard.NativeClipboard.CanWriteAsPlainText(text));
                True(QBox.Windows.Clipboard.NativeClipboard.CanWriteAsPlainText(files!));
                True(!QBox.Windows.Clipboard.NativeClipboard.CanWriteAsPlainText(img));
                // 图片纯文本粘贴必须在打开剪贴板前直接拒绝。
                True(!QBox.Windows.Clipboard.NativeClipboard.WriteEntry(img, store, plainTextOnly: true, out _));
                // 删除图片 blob 后，即使无 ownerHwnd 也应在读取阶段失败。
                File.Delete(store.GetImageBlobPath(img)!);
                True(!QBox.Windows.Clipboard.NativeClipboard.WriteEntry(img, store, plainTextOnly: false, out _));
                // 取消标记生效时直接返回 Cancelled。
                Equal(QBox.Windows.Clipboard.ClipboardPasteStatus.Cancelled,
                    QBox.Windows.Clipboard.ClipboardTargetPaster.PasteToWindow(1, 0, () => false));
                // 目标窗口无效时返回 TargetUnavailable。
                Equal(QBox.Windows.Clipboard.ClipboardPasteStatus.TargetUnavailable,
                    QBox.Windows.Clipboard.ClipboardTargetPaster.PasteToWindow(0, 0));
            }
            finally { DeleteDir(root); }
        });

        checks.Run("连续粘贴队列支持选择顺序、复制时间顺序、合并与清空", () =>
        {
            var baseTime = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
            var timestamps = new Dictionary<string, DateTimeOffset>
            {
                ["sn"] = baseTime.AddSeconds(3),
                ["imei"] = baseTime.AddSeconds(1),
                ["iccid"] = baseTime.AddSeconds(2)
            };
            var texts = new Dictionary<string, string?>
            {
                ["sn"] = "SN-001",
                ["imei"] = "IMEI-002",
                ["iccid"] = "ICCID-003"
            };
            var queue = new ClipboardPasteQueue();
            True(queue.ToggleEnqueue("sn"));
            True(queue.ToggleEnqueue("imei"));
            True(queue.ToggleEnqueue("iccid"));
            Equal("sn,imei,iccid", string.Join(",", queue.EntryIds));
            Equal("sn", queue.CurrentEntryId);

            // 失败时不调用 AdvanceOnSuccess，当前位置保持不变
            Equal("sn", queue.CurrentEntryId);
            var (initialMerged, initialSkipped) = queue.InspectMerge(id => texts[id], "|");
            Equal("SN-001|IMEI-002|ICCID-003", initialMerged);
            Equal(0, initialSkipped.Length);

            // 切换为按复制时间顺序
            queue.SetOrderMode(ClipboardQueueOrderMode.CopyTimeOrder, id => timestamps[id]);
            Equal("imei,iccid,sn", string.Join(",", queue.EntryIds));
            queue.SkipCurrent();
            Equal("iccid", queue.CurrentEntryId);
            queue.AdvanceOnSuccess();
            Equal("sn", queue.CurrentEntryId);
            queue.AdvanceOnSuccess();
            True(!queue.IsActive);
            queue.ToggleEnqueue("sn");
            queue.Clear();
            True(!queue.IsActive);

            // T04：仅重排未完成项，已发出的 A 不得在切换排序后重现
            var t = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
            var orderTimes = new Dictionary<string, DateTimeOffset> { ["A"] = t.AddSeconds(3), ["B"] = t.AddSeconds(2), ["C"] = t.AddSeconds(1) };
            queue.ToggleEnqueue("A");
            queue.ToggleEnqueue("B");
            queue.ToggleEnqueue("C");
            Equal("A", queue.CurrentEntryId);
            queue.AdvanceOnSuccess();
            queue.SetOrderMode(ClipboardQueueOrderMode.CopyTimeOrder, id => orderTimes[id]);
            Equal("C,B", string.Join(",", queue.EntryIds));
            Equal("C", queue.CurrentEntryId);

            // T04：合并预检必须报告无法合并的项，禁止静默跳过
            queue.Clear();
            queue.ToggleEnqueue("A");
            queue.ToggleEnqueue("img");
            queue.ToggleEnqueue("B");
            var (mergedText, skipped) = queue.InspectMerge(id => id == "img" ? null : id, "|");
            Equal("A|B", mergedText);
            Equal("img", string.Join(",", skipped));
        });

        checks.Run("剪贴板30轮混合长文本与图片按采集顺序入库并重启一致", () =>
        {
            var root = CreateTempDir();
            try
            {
                var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero));
                var store = new ClipboardStore(root, maxEntries: 200, retentionDays: 30, timeProvider: clock);
                var expectedLast = "";
                for (var i = 0; i < 30; i++)
                {
                    clock.Advance(TimeSpan.FromSeconds(1));
                    var text = i % 3 == 0 ? $"LONG-{i}-" + new string('X', 8000) : $"ITEM-{i}";
                    store.Add(new(ClipboardEntryKind.Text, Text: text));
                    expectedLast = text;
                    if (i % 5 == 0)
                    {
                        clock.Advance(TimeSpan.FromMilliseconds(100));
                        var img = new byte[1024];
                        img[0] = 0x89; img[1] = 0x50; img[2] = 0x4E; img[3] = 0x47;
                        img[16] = (byte)(i + 1);
                        store.Add(new(ClipboardEntryKind.Image, ImageBytes: img, ImageWidth: 64, ImageHeight: 64));
                        expectedLast = "";
                    }
                }
                store.Save();

                var reopened = new ClipboardStore(root, maxEntries: 200, retentionDays: 30, timeProvider: clock);
                reopened.Load();
                Equal(36, reopened.Count);
                var top = reopened.Query(null)[0];
                if (expectedLast.Length == 0) Equal(ClipboardEntryKind.Image, top.Kind);
                else Equal(expectedLast, reopened.ReadText(top));
            }
            finally { DeleteDir(root); }
        });

        checks.Run("剪贴板隐私策略支持应用排除、限时暂停、图片独立保留期与时间范围清理", () =>
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero));
            var policy = new ClipboardPrivacyPolicy();
            policy.SetExcludedApps(["KeePass.exe", "1Password"]);
            True(policy.ShouldSkipHistory("keepass", clock.GetUtcNow()));
            True(policy.ShouldSkipHistory("1password.exe", clock.GetUtcNow()));
            True(!policy.ShouldSkipHistory("notepad", clock.GetUtcNow()));

            policy.Pause(TimeSpan.FromMinutes(15), clock.GetUtcNow());
            True(policy.IsPaused(clock.GetUtcNow()));
            True(policy.ShouldSkipHistory("notepad", clock.GetUtcNow()));
            clock.Advance(TimeSpan.FromMinutes(16));
            True(!policy.IsPaused(clock.GetUtcNow()));
            policy.Pause(TimeSpan.FromMinutes(10), clock.GetUtcNow());
            policy.Resume();
            True(!policy.IsPaused(clock.GetUtcNow()));

            True(ClipboardPrivacyPolicy.IsLikelySensitive("Bearer eyJhbGciOiJIUzI1NiJ9"));
            True(!ClipboardPrivacyPolicy.IsLikelySensitive("普通备忘文字"));

            var root = CreateTempDir();
            try
            {
                var store = new ClipboardStore(root, maxEntries: 100, retentionDays: 30, timeProvider: clock);
                store.UpdatePolicy(100, retentionDays: 30, imageRetentionDays: 2);
                var pinned = store.Add(new(ClipboardEntryKind.Text, Text: "置顶保留"))!;
                store.TogglePin(pinned.Id);
                store.Add(new(ClipboardEntryKind.Text, Text: "普通文本"));
                store.Add(new(ClipboardEntryKind.Image, ImageBytes: [137, 80, 78, 71, 1, 2, 3, 4], ImageWidth: 2, ImageHeight: 2));

                // 预览时间范围清理不实际删除且保留置顶
                var dry = store.PruneByTimeRange(clock.GetUtcNow().AddMinutes(-1), clock.GetUtcNow().AddMinutes(1), keepPinned: true, dryRun: true);
                Equal(2, dry.Count);
                Equal(3, store.Count);

                // 3 天后图片按独立保留期淘汰，普通文本仍在
                clock.Advance(TimeSpan.FromDays(3));
                True(store.PruneExpired());
                Equal(2, store.Count);
                Equal(0, store.Query(null, ClipboardFilterKind.Image).Count);
            }
            finally { DeleteDir(root); }
        });
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "qbox-clip-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDir(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
