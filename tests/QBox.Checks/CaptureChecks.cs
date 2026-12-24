using QBox.Core.Capture;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class CaptureChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("截图索引暂时不可读时不覆盖历史，解除占用后先重读再新增", () =>
        {
            var root = Directory.CreateTempSubdirectory("qbox-capture-lock-");
            try
            {
                var selection = new CaptureRect(0, 0, 1, 1);
                var original = new CaptureHistoryStore(root.FullName).Record([1], [2], 0, 0, 1, 1, selection);
                CaptureHistoryStore retry;
                using (File.Open(Path.Combine(root.FullName, "history.json"), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    retry = new CaptureHistoryStore(root.FullName);
                    Throws<IOException>(() => retry.Record([3], [4], 0, 0, 1, 1, selection));
                    Throws<IOException>(retry.Clear);
                }
                retry.Record([3], [4], 0, 0, 1, 1, selection);
                Equal(2, retry.Count);
                Equal(original, retry.GetAt(1)!);
                Equal(4, root.GetFiles("*.png").Length);
            }
            finally { root.Delete(recursive: true); }
        });
        checks.Run("OCR 保留合法数字和标识符，RapidOCR 跳过 WinRT 纠偏", () =>
        {
            foreach (var text in new[] { "9 警告", "19/10", "0CR123", "Fa1seFlag", "（一）标题" })
                Equal(text, CaptureFormatting.RepairOcrLineText(text));
            Equal("OCR False", CaptureFormatting.RepairOcrLineText("0CR Fa1se"));
            var words = new[] { new CaptureOcrWord("0CR", new CaptureRect(0, 0, 30, 10)) };
            var lines = CaptureFormatting.ClusterWordsIntoLines(words, repairWinRtText: false);
            Equal("0CR", lines.Single().Text);
            var rapid = new CaptureOcrResult("0CR", lines, "RapidOCR v4", 42);
            var windows = new CaptureOcrResult("OCR", lines, "Windows 离线超分", 81);
            Equal("0CR", CaptureFormatting.FormatOcrResult(rapid));
            Equal("RapidOCR v4", rapid.EngineName);
            Equal(42L, rapid.ElapsedMs);
            Equal("Windows 离线超分", windows.EngineName);
            Equal(81L, windows.ElapsedMs);
        });
        checks.Run("OCR 保留俄语和韩语的分词空格", () =>
        {
            foreach (var (first, second) in new[] { ("привет", "мир"), ("한국어", "텍스트") })
            {
                var words = new CaptureOcrWord[]
                {
                    new(first, new CaptureRect(0, 0, 70, 20)),
                    new(second, new CaptureRect(76, 0, 60, 20)),
                    new("12345", new CaptureRect(142, 0, 65, 20))
                };
                var lines = CaptureFormatting.ClusterWordsIntoLines(words, repairWinRtText: false);
                var result = new CaptureOcrResult(string.Empty, lines);
                Equal($"{first} {second} 12345", CaptureFormatting.FormatOcrResult(result));
                Equal($"{first}{second}12345", CaptureFormatting.FormatOcrResult(result, new(RemoveSpaces: true)));
            }
        });
        checks.Run("截图历史索引写入失败回滚且加载和清空回收孤儿图", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-capture-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var history = new CaptureHistoryStore(root, maxEntries: 1);
                var selection = new CaptureRect(0, 0, 1, 1);
                var original = history.Record([1], [2], 0, 0, 1, 1, selection);
                var index = Path.Combine(root, "history.json");
                using (File.Open(index, FileMode.Open, FileAccess.Read, FileShare.Read))
                    Throws<IOException>(() => history.Record([3], [4], 0, 0, 1, 1, selection));
                Equal(original.Id, history.Entries.Single().Id);
                Equal(2, Directory.GetFiles(root, "*.png").Length);
                File.WriteAllBytes(Path.Combine(root, "screen-orphan.png"), [3]);
                var reloaded = new CaptureHistoryStore(root);
                Equal(2, Directory.GetFiles(root, "*.png").Length);
                File.WriteAllBytes(Path.Combine(root, "crop-orphan.png"), [4]);
                reloaded.Clear();
                Equal(0, Directory.GetFiles(root, "*.png").Length);
            }
            finally { Directory.Delete(root, recursive: true); }
        });
        checks.Run("OCR 速记组合支持英文断行整理、代码换行保留、双语与防重指纹", () =>
        {
            var raw = "This is a long\nwrapped sentence.\n    int x = 1;\nreturn x;";
            var folded = OcrNoteComposer.Compose(raw, refoldEnglishLines: true, preserveCodeLines: true);
            True(folded.Contains("This is a long wrapped sentence.", StringComparison.Ordinal));
            True(folded.Contains("    int x = 1;\nreturn x;", StringComparison.Ordinal));

            var bilingual = OcrNoteComposer.Compose("Hello world", "你好世界");
            Equal("Hello world\n\n### 译文\n你好世界", bilingual);

            // 断网无译文时仅保存原文
            Equal("Only OCR", OcrNoteComposer.Compose("Only OCR", null));

            // 相同内容与图片生成相同指纹用于防重
            var img = new byte[] { 1, 2, 3 };
            Equal(OcrNoteComposer.ComputeFingerprint(bilingual, img), OcrNoteComposer.ComputeFingerprint(bilingual, img));
            True(OcrNoteComposer.ComputeFingerprint(bilingual, img) != OcrNoteComposer.ComputeFingerprint(bilingual, [1, 2, 4]));
        });

        checks.Run("截图选区归一化、边界钳制、平移与并集", () =>
        {
            var rect = CaptureRect.FromPoints(200, 150, 50, 30);
            Equal(new CaptureRect(50, 30, 150, 120), rect);

            var clamped = new CaptureRect(-10, -5, 100, 80).ClampTo(0, 0, 1920, 1080);
            Equal(new CaptureRect(0, 0, 90, 75), clamped);

            var moved = new CaptureRect(100, 100, 200, 100).MoveBy(2000, -200, 0, 0, 1920, 1080);
            Equal(new CaptureRect(1720, 0, 200, 100), moved);

            var union = CaptureRect.Union(new CaptureRect(10, 20, 30, 15), new CaptureRect(45, 18, 25, 20));
            Equal(new CaptureRect(10, 18, 60, 20), union);
        });

        checks.Run("截图历史区域去重记录与 R 键复用索引", () =>
        {
            var history = new CaptureRegionHistory(3);
            var r1 = new CaptureRect(10, 10, 100, 100);
            var r2 = new CaptureRect(20, 20, 200, 150);
            var r3 = new CaptureRect(30, 30, 300, 200);
            var r4 = new CaptureRect(40, 40, 400, 250);

            history.Record(r1);
            history.Record(r2);
            history.Record(r1); // 重复应顶到首位
            Equal(2, history.Count);
            Equal(r1, history.GetAt(0));
            Equal(r2, history.GetAt(1));

            history.Record(r3);
            history.Record(r4);
            Equal(3, history.Count);
            Equal(r4, history.GetAt(0));
            True(history.GetAt(3) == null);
        });

        checks.Run("取色格式化输出 HEX 与 RGB", () =>
        {
            Equal("#2466d1", CaptureFormatting.FormatColor(0x24, 0x66, 0xd1, CaptureColorFormat.Hex));
            Equal("36, 102, 209", CaptureFormatting.FormatColor(0x24, 0x66, 0xd1, CaptureColorFormat.Rgb));
        });

        checks.Run("OCR 中英文混排词块去多余空格与宽分栏保留", () =>
        {
            var mixedWords = new[]
            {
                new CaptureOcrWord("截", new CaptureRect(10, 10, 16, 18)),
                new CaptureOcrWord("图", new CaptureRect(27, 10, 16, 18)),
                new CaptureOcrWord("QBox", new CaptureRect(46, 10, 36, 18)),
                new CaptureOcrWord("Phase", new CaptureRect(86, 10, 42, 18)),
                new CaptureOcrWord("2", new CaptureRect(132, 10, 10, 18)),
                new CaptureOcrWord("完", new CaptureRect(144, 10, 16, 18)),
                new CaptureOcrWord("成", new CaptureRect(161, 10, 16, 18))
            };
            Equal("截图QBox Phase 2完成", CaptureFormatting.ComposeOcrLineText(mixedWords));

            var columnWords = new[]
            {
                new CaptureOcrWord("名", new CaptureRect(10, 10, 16, 16)),
                new CaptureOcrWord("称", new CaptureRect(27, 10, 16, 16)),
                new CaptureOcrWord("大", new CaptureRect(120, 10, 16, 16)),
                new CaptureOcrWord("小", new CaptureRect(137, 10, 16, 16))
            };
            Equal("名称 大小", CaptureFormatting.ComposeOcrLineText(columnWords));
        });

        checks.Run("OCR 复杂排版视觉行聚类、偏旁拆字修复与双通道融合", () =>
        {
            // 模拟内联代码胶囊与右侧中文因 Y 偏移 2px 导致的乱序词块
            var scrambledWords = new[]
            {
                new CaptureOcrWord("0警告、", new CaptureRect(420, 84, 70, 20)),
                new CaptureOcrWord("钅昔讠吴；", new CaptureRect(500, 84, 60, 20)),
                new CaptureOcrWord("·", new CaptureRect(52, 86, 10, 18)),
                new CaptureOcrWord("pwsh", new CaptureRect(75, 86, 52, 18)),
                new CaptureOcrWord("-File", new CaptureRect(135, 86, 48, 18)),
                new CaptureOcrWord("scripts/verify.ps1：", new CaptureRect(190, 86, 210, 18)),
                new CaptureOcrWord("2979 / 2970通过。", new CaptureRect(570, 84, 150, 20))
            };
            var lines = CaptureFormatting.ClusterWordsIntoLines(scrambledWords);
            Equal(1, lines.Count);
            Equal("• pwsh -File scripts/verify.ps1：0警告、错误；2979/2970通过。", lines[0].Text);

            // 双通道融合测试：通道 A 有「验证与打包」「渲染」，通道 B 有「0警告、0错误」
            var passA = new[]
            {
                new CaptureOcrLine("验证与打包", new CaptureRect(50, 28, 120, 22), []),
                new CaptureOcrLine("• pwsh -File scripts/verify.ps1：9警告、0错误；", new CaptureRect(50, 84, 420, 20), []),
                new CaptureOcrLine("• QBox.DesktopProbe：含实机渲染位图验证通", new CaptureRect(50, 114, 720, 20), []),
                new CaptureOcrLine("过）。", new CaptureRect(70, 140, 48, 20), [])
            };
            var passB = new[]
            {
                new CaptureOcrLine("窥正与打包", new CaptureRect(50, 28, 120, 22), []),
                new CaptureOcrLine("• pwsh -File scripts/verify.ps1：9警告、0错误；", new CaptureRect(50, 85, 420, 20), []),
                new CaptureOcrLine("• QBox.DesktopProbe：含实机染位图验证通", new CaptureRect(50, 115, 720, 20), [])
            };
            var reconciled = CaptureFormatting.ReconcileMultiPassLines(passA, passB);
            Equal(4, reconciled.Count);
            Equal("验证与打包", reconciled[0].Text);
            Equal("• pwsh -File scripts/verify.ps1：9警告、0错误；", reconciled[1].Text);
            Equal("• QBox.DesktopProbe：含实机渲染位图验证通", reconciled[2].Text);
            Equal("过）。", reconciled[3].Text);

            var ocrRes = new CaptureOcrResult(string.Join(Environment.NewLine, reconciled.Select(l => l.Text)), reconciled);

            // 1. 智能分段：第 3 行与第 4 行「过）。」自动合并为一段，标题与列表项保持独立段落
            var smartText = CaptureFormatting.FormatOcrResult(ocrRes, new CaptureOcrLayoutOptions(CaptureOcrParagraphMode.SmartParagraphs));
            var smartLines = smartText.Split(Environment.NewLine);
            Equal(3, smartLines.Length);
            Equal("• QBox.DesktopProbe：含实机渲染位图验证通过）。", smartLines[2]);

            // 2. 保留换行：保持 4 行
            var preservedText = CaptureFormatting.FormatOcrResult(ocrRes, new CaptureOcrLayoutOptions(CaptureOcrParagraphMode.PreserveLineBreaks));
            Equal(4, preservedText.Split(Environment.NewLine).Length);

            // 3. 合并换行 + 移除空格
            var mergedNoSpace = CaptureFormatting.FormatOcrResult(ocrRes, new CaptureOcrLayoutOptions(CaptureOcrParagraphMode.MergeLineBreaks, RemoveSpaces: true));
            True(!mergedNoSpace.Contains(Environment.NewLine, StringComparison.Ordinal));
            True(!mergedNoSpace.Contains(' '));
        });

        checks.Run("截图历史快照持久化、容量淘汰与清理", () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "QBox-CaptureHist-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                var store = new CaptureHistoryStore(tempDir, maxEntries: 2);
                var e1 = store.Record([1, 2, 3], [4, 5], 0, 0, 1920, 1080, new CaptureRect(10, 10, 100, 80));
                var e2 = store.Record([6, 7, 8], [9, 10], 0, 0, 1920, 1080, new CaptureRect(20, 20, 120, 90));
                var e3 = store.Record([11, 12], [13, 14], 0, 0, 1920, 1080, new CaptureRect(30, 30, 140, 100));

                Equal(2, store.Count);
                Equal(e3.Id, store.GetAt(0)!.Id);
                Equal(e2.Id, store.GetAt(1)!.Id);
                True(!File.Exists(store.GetCropPath(e1)));

                // 重新加载验证持久化
                var reloaded = new CaptureHistoryStore(tempDir, maxEntries: 2);
                Equal(2, reloaded.Count);
                Equal(e3.Id, reloaded.GetAt(0)!.Id);

                True(reloaded.Delete(e3.Id));
                Equal(1, reloaded.Count);
                reloaded.Clear();
                Equal(0, reloaded.Count);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
                catch { }
            }
        });

        checks.Run("截图历史默认保留 30 条，可调整容量并在索引写入失败后重试", () =>
        {
            var directory = Directory.CreateTempSubdirectory("QBox-CaptureLimit-").FullName;
            try
            {
                var store = new CaptureHistoryStore(directory);
                var selection = new CaptureRect(0, 0, 1, 1);
                CaptureHistoryEntry Record(CaptureHistoryStore history) => history.Record([1], [2], 0, 0, 1, 1, selection);

                var oldest = Record(store);
                for (var i = 0; i < 30; i++) Record(store);
                Equal(30, store.Count);
                True(!File.Exists(store.GetScreenPath(oldest)) && !File.Exists(store.GetCropPath(oldest)));

                store.SetMaxEntries(60);
                var recent = Record(store);
                Equal(31, store.Count);
                var reloaded = new CaptureHistoryStore(directory, maxEntries: 60);
                Equal(31, reloaded.Count);
                Equal(recent.Id, reloaded.GetAt(0)!.Id);

                var indexPath = Path.Combine(directory, "history.json");
                using (File.Open(indexPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    Throws<IOException>(() => reloaded.SetMaxEntries(3));
                Equal(31, reloaded.Count);
                Equal(62, Directory.GetFiles(directory, "*.png").Length);

                // 索引解锁后，下次截图提交新上限并清理旧图片。
                var latest = Record(reloaded);
                Equal(3, reloaded.Count);
                Equal(6, Directory.GetFiles(directory, "*.png").Length);
                Equal(3, new CaptureHistoryStore(directory, maxEntries: 60).Count);

                var loweredOnRestart = new CaptureHistoryStore(directory, maxEntries: 2);
                Equal(2, loweredOnRestart.Count);
                Equal(latest.Id, loweredOnRestart.GetAt(0)!.Id);
                Equal(4, Directory.GetFiles(directory, "*.png").Length);
                Equal(2, new CaptureHistoryStore(directory, maxEntries: 60).Count);
            }
            finally { Directory.Delete(directory, recursive: true); }
        });

        checks.Run("OCR 等宽斜杠零、粗体粘连防护与悬挂缩进智能分段", () =>
        {
            // 1. 等宽斜杠 0 与常见伪影修复
            Equal("9警告、19次已确认、19/10、2970/2970。",
                CaptureFormatting.RepairOcrLineText("9警告、19次已确认、19/10、297e/2970。"));
            Equal("1. 截图遮罩内按做OCRO",
                CaptureFormatting.RepairOcrLineText("1，截图遮罩内按做OCRO"));
            Equal("3. 工作台「截图与贴图]页联动",
                CaptureFormatting.RepairOcrLineText("3，工作台「截图与贴图]页联动"));

            // 2. 双通道融合拒绝粗体粘连伪影（1.0x 原生保真通道优先于粘连字「贜/儼」）
            var reconciledBold = CaptureFormatting.ReconcileLineText(
                "3. 工作台「截图与贴图」页联动：展示「最近截图历史」",
                "3. 工作台贜图与贴图」页联动：展示儼近截图历史」");
            Equal("3. 工作台「截图与贴图」页联动：展示「最近截图历史」", reconciledBold);

            // 3. 悬挂缩进智能分段与中英文标点转换
            var listLines = new List<CaptureOcrLine>
            {
                new("1. 第一条列表内容较长", new CaptureRect(84, 10, 620, 22), []),
                new("延续上一条折行内容", new CaptureRect(106, 36, 400, 22), []),
                new("2. 第二条列表项", new CaptureRect(84, 62, 320, 22), [])
            };
            var listResult = new CaptureOcrResult(string.Empty, listLines);
            var smart = CaptureFormatting.FormatOcrResult(listResult, new CaptureOcrLayoutOptions(CaptureOcrParagraphMode.SmartParagraphs));
            var smartParagraphs = smart.Split(Environment.NewLine);
            Equal(2, smartParagraphs.Length);
            Equal("1. 第一条列表内容较长延续上一条折行内容", smartParagraphs[0]);
            Equal("2. 第二条列表项", smartParagraphs[1]);

            var halfWidth = CaptureFormatting.FormatOcrResult(
                new CaptureOcrResult(string.Empty, [new("测试：第一项、第二项（示例）。", new CaptureRect(0, 0, 300, 22), [])]),
                new CaptureOcrLayoutOptions(CaptureOcrParagraphMode.SmartParagraphs, false, CaptureOcrPunctuationMode.HalfWidthAscii));
            Equal("测试:第一项,第二项(示例).", halfWidth);

            // 4. 英文/UUID/时间/Diff 通用形近字纠偏
            Equal("UI对齐PixPin，圆角胶囊拨片（PillSwitch），窗口OnWindowPreviewMouseDown",
                CaptureFormatting.RepairOcrLineText("IJI对齐PixPin，圆角胶囊拨片（Pi11Switch），窗口0nWindowPreviewMouseDown"));
            Equal("Error Individual quota reached.Please upgrade your subscription tO increase your limits.Resets in 143h13m1s. >",
                CaptureFormatting.RepairOcrLineText("Error lndividual quota reached.PIease upgrade your subscription tO increase your limits.Resets in 143h13m1S．〉"));
            Equal("Error ID: de973d76-7bd8-49b2-99f8-4f1601eee59a-1150",
                CaptureFormatting.RepairOcrLineText("Error ID: de973d76一7bd8一49b2一99f8一4f1601eee59a一1150"));
            Equal("3 files changed+416 -28 >@Review",
                CaptureFormatting.RepairOcrLineText("3 files changed+416·28〉@Review"));
        });
    }
}
