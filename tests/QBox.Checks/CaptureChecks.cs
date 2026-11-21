using QBox.Core.Capture;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class CaptureChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("截图选区归一化、边界钳制与平移", () =>
        {
            var rect = CaptureRect.FromPoints(200, 150, 50, 30);
            Equal(new CaptureRect(50, 30, 150, 120), rect);

            var clamped = new CaptureRect(-10, -5, 100, 80).ClampTo(0, 0, 1920, 1080);
            Equal(new CaptureRect(0, 0, 90, 75), clamped);

            var moved = new CaptureRect(100, 100, 200, 100).MoveBy(2000, -200, 0, 0, 1920, 1080);
            Equal(new CaptureRect(1720, 0, 200, 100), moved);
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
    }
}
