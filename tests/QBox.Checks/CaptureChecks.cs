using QBox.Core.Capture;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class CaptureChecks
{
    public static void Run(CheckSuite checks)
    {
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
    }
}
