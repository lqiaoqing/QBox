using QBox.Core.Input;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class RadialMenuChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("轮盘配置：顺序去重、忽略未知 ID 并补齐缺项", () =>
        {
            var order = RadialMenuItems.NormalizeOrder(["SETTINGS", "search", "unknown", "search", "notes"]);
            Equal(8, order.Length);
            Equal(RadialMenuItems.Settings, order[0]);
            Equal(RadialMenuItems.Search, order[1]);
            Equal(RadialMenuItems.Notes, order[2]);
            Equal(8, order.Distinct().Count());
            foreach (var id in RadialMenuItems.DefaultOrder) True(order.Contains(id), "缺少默认入口 " + id);
        });

        checks.Run("轮盘配置：隐藏项去重并忽略未知，全隐藏恢复默认顺序与全显", () =>
        {
            var (_, hidden) = RadialMenuItems.Normalize(RadialMenuItems.DefaultOrder, ["notes", "bogus", "notes", "pin"]);
            Equal(2, hidden.Length);
            True(hidden.Contains(RadialMenuItems.Notes) && hidden.Contains(RadialMenuItems.Pin));

            var (order, resetHidden) = RadialMenuItems.Normalize(["settings", .. RadialMenuItems.DefaultOrder], RadialMenuItems.DefaultOrder);
            Equal(0, resetHidden.Length);
            Equal(string.Join(",", RadialMenuItems.DefaultOrder), string.Join(",", order));
        });

        checks.Run("轮盘配置：触发方式与长按时间归一化，默认长按右键 0.5 秒", () =>
        {
            Equal(RadialMenuItems.ControlLeft, RadialMenuItems.NormalizeControlKey("left"));
            Equal(RadialMenuItems.ControlRight, RadialMenuItems.NormalizeControlKey("RIGHT"));
            Equal(RadialMenuItems.ControlBoth, RadialMenuItems.NormalizeControlKey("both"));
            Equal(RadialMenuItems.ControlRightMouse, RadialMenuItems.NormalizeControlKey("rightmouse"));
            Equal(RadialMenuItems.ControlRightMouse, RadialMenuItems.NormalizeControlKey(null));
            Equal(RadialMenuItems.ControlRightMouse, RadialMenuItems.NormalizeControlKey("weird"));
            True(RadialMenuItems.IsMouseControl(RadialMenuItems.ControlRightMouse));
            True(!RadialMenuItems.IsMouseControl(RadialMenuItems.ControlBoth));
            Equal(800, RadialMenuItems.NormalizeHoldMilliseconds(800));
            Equal(500, RadialMenuItems.NormalizeHoldMilliseconds(1234));
            Equal(500, RadialMenuItems.NormalizeHoldMilliseconds(0));
        });

        checks.Run("轮盘配置：旧版默认左右 Ctrl/1 秒迁移为长按右键/0.5 秒", () =>
        {
            var migrated = RadialMenuItems.MigrateLegacyDefaults("Both", 1000);
            Equal(RadialMenuItems.ControlRightMouse, migrated.ControlKey);
            Equal(500, migrated.HoldMilliseconds);

            var keptLeft = RadialMenuItems.MigrateLegacyDefaults("Left", 1500);
            Equal(RadialMenuItems.ControlLeft, keptLeft.ControlKey);
            Equal(1500, keptLeft.HoldMilliseconds);

            var keptHold = RadialMenuItems.MigrateLegacyDefaults("Both", 800);
            Equal(RadialMenuItems.ControlRightMouse, keptHold.ControlKey);
            Equal(800, keptHold.HoldMilliseconds);

            var missing = RadialMenuItems.MigrateLegacyDefaults(null, 0);
            Equal(RadialMenuItems.ControlRightMouse, missing.ControlKey);
            Equal(500, missing.HoldMilliseconds);
        });

        checks.Run("右键长按检测：满阈值成功，短按/取消/修饰键/前台变化不触发", () =>
        {
            var detector = new RightButtonHoldDetector(500);
            detector.OnButtonDown(100);
            True(detector.CandidateActive);
            True(!detector.TryComplete(499, true, true, true, true));
            True(!detector.CandidateActive);

            detector.OnButtonDown(600);
            True(detector.TryComplete(1100, true, true, true, true));
            True(!detector.CandidateActive);

            detector.OnButtonDown(1200);
            detector.OnButtonUp();
            True(!detector.CandidateActive);
            True(!detector.TryComplete(1800, true, true, true, true));

            detector.OnButtonDown(2000);
            True(!detector.TryComplete(2500, false, true, true, true));
            detector.OnButtonDown(2600);
            True(!detector.TryComplete(3100, true, false, true, true));
            detector.OnButtonDown(3200);
            True(!detector.TryComplete(3700, true, true, false, true));
            detector.OnButtonDown(3800);
            True(!detector.TryComplete(4300, true, true, true, false));

            detector.Suppressed = true;
            detector.OnButtonDown(4400);
            True(!detector.CandidateActive);
            detector.Suppressed = false;
            detector.OnButtonDown(4500);
            True(detector.CandidateActive);
            detector.Cancel();
            True(!detector.CandidateActive);
        });

        checks.Run("轮盘布局：八个扇区顺时针命中、圆心与外部判定", () =>
        {
            var directions = new (double X, double Y, int Expected)[]
            {
                (0, -100, 0), (70, -70, 1), (100, 0, 2), (70, 70, 3),
                (0, 100, 4), (-70, 70, 5), (-100, 0, 6), (-70, -70, 7)
            };
            foreach (var (x, y, expected) in directions)
                Equal(expected, RadialMenuLayout.HitTest(x, y, 8));
            Equal(RadialMenuLayout.Hub, RadialMenuLayout.HitTest(0, 0, 8));
            Equal(RadialMenuLayout.Hub, RadialMenuLayout.HitTest(50, 20, 8));
            Equal(RadialMenuLayout.Outside, RadialMenuLayout.HitTest(183, 0, 8));
            Equal(RadialMenuLayout.Outside, RadialMenuLayout.HitTest(0, 0, 0));
        });

        checks.Run("轮盘布局：单项为完整圆环、三项等分扇区", () =>
        {
            Equal(0, RadialMenuLayout.HitTest(0, -120, 1));
            Equal(0, RadialMenuLayout.HitTest(120, 0, 1));
            Equal(0, RadialMenuLayout.HitTest(-90, 90, 1));
            Equal(0, RadialMenuLayout.HitTest(0, -120, 3));
            Equal(1, RadialMenuLayout.HitTest(104, 60, 3));
            Equal(2, RadialMenuLayout.HitTest(-104, 60, 3));
        });

        checks.Run("Ctrl 长按检测：满阈值复核成功，成功后需松开才能再次开始", () =>
        {
            var detector = new ControlHoldDetector(1000, RadialMenuItems.ControlBoth);
            detector.OnKey(0xa2, true, 100);
            True(detector.CandidateActive);
            True(!detector.TryComplete(1099, true, true, true, true));
            True(!detector.CandidateActive);

            detector.OnKey(0xa2, false, 1200);
            detector.OnKey(0xa2, true, 1300);
            True(detector.CandidateActive);
            True(detector.TryComplete(2300, true, true, true, true));
            True(!detector.CandidateActive);
            // 尚未松开 Ctrl，保持阻塞。
            detector.OnKey(0xa2, true, 2310);
            True(!detector.CandidateActive);
            detector.OnKey(0xa2, false, 2400);
            detector.OnKey(0xa2, true, 2500);
            True(detector.CandidateActive);
        });

        checks.Run("Ctrl 长按检测：提前松开、其他键、另一侧 Ctrl 取消并等待全部抬起", () =>
        {
            var detector = new ControlHoldDetector(1000, RadialMenuItems.ControlBoth);
            detector.OnKey(0xa2, true, 0);
            detector.OnKey(0xa2, false, 400);
            True(!detector.CandidateActive);
            detector.OnKey(0xa2, true, 500);
            True(detector.CandidateActive);

            detector.OnKey(0x43, true, 600);
            True(!detector.CandidateActive);
            detector.OnKey(0x43, false, 610);
            // Ctrl 未抬起前不能重新开始。
            detector.OnKey(0xa2, true, 620);
            True(!detector.CandidateActive);
            detector.OnKey(0xa2, false, 700);
            detector.OnKey(0xa2, true, 800);
            True(detector.CandidateActive);

            detector.OnKey(0xa3, true, 900);
            True(!detector.CandidateActive);
            detector.OnKey(0xa2, false, 910);
            detector.OnKey(0xa3, false, 920);
            detector.OnKey(0xa2, true, 1000);
            True(detector.CandidateActive);
        });

        checks.Run("Ctrl 长按检测：左右侧配置、修饰键与自动重复", () =>
        {
            var leftOnly = new ControlHoldDetector(1000, RadialMenuItems.ControlLeft);
            leftOnly.OnKey(0xa3, true, 0);
            True(!leftOnly.CandidateActive);
            leftOnly.OnKey(0xa3, false, 10);
            leftOnly.OnKey(0xa2, true, 20);
            True(leftOnly.CandidateActive);
            leftOnly.OnKey(0xa2, true, 30);
            True(leftOnly.CandidateActive);

            var rightOnly = new ControlHoldDetector(1000, RadialMenuItems.ControlRight);
            rightOnly.OnKey(0xa2, true, 0);
            True(!rightOnly.CandidateActive);
            rightOnly.OnKey(0xa2, false, 10);
            rightOnly.OnKey(0xa3, true, 20);
            True(rightOnly.CandidateActive);

            var modified = new ControlHoldDetector(1000, RadialMenuItems.ControlBoth);
            modified.OnKey(0xa0, true, 0);
            modified.OnKey(0xa2, true, 10);
            True(!modified.CandidateActive);
            modified.OnKey(0xa2, false, 20);
            modified.OnKey(0xa0, false, 30);
            modified.OnKey(0xa2, true, 40);
            True(modified.CandidateActive);
        });

        checks.Run("Ctrl 长按检测：超时复核失败取消，状态同步清理残留", () =>
        {
            var detector = new ControlHoldDetector(1000, RadialMenuItems.ControlBoth);
            detector.OnKey(0xa2, true, 0);
            True(!detector.TryComplete(1000, false, true, true, true));
            True(!detector.CandidateActive);

            detector.OnKey(0xa2, false, 10);
            detector.OnKey(0xa2, true, 20);
            True(!detector.TryComplete(1020, true, false, true, true));
            detector.OnKey(0xa2, false, 30);
            detector.OnKey(0xa2, true, 40);
            True(!detector.TryComplete(1040, true, true, false, true));
            detector.OnKey(0xa2, false, 50);
            detector.OnKey(0xa2, true, 60);
            True(!detector.TryComplete(1060, true, true, true, false));
            detector.OnKey(0xa2, false, 70);

            detector.OnKey(0xa2, true, 80);
            True(detector.CandidateActive);
            detector.SyncState(0, 0);
            True(!detector.CandidateActive);

            detector.Suppressed = true;
            detector.OnKey(0xa2, true, 90);
            True(!detector.CandidateActive);
            detector.Suppressed = false;
            detector.OnKey(0xa2, false, 100);
            detector.OnKey(0xa2, true, 110);
            True(detector.CandidateActive);
        });

        checks.Run("双击 Ctrl 检测：长按成功清除待确认候选", () =>
        {
            var detector = new DoubleControlDetector();
            True(!detector.OnKey(0xa2, true, 10));
            True(!detector.OnKey(0xa2, false, 30));
            detector.ClearPending();
            True(!detector.OnKey(0xa2, true, 100));
            True(!detector.OnKey(0xa2, false, 120));
            True(!detector.OnKey(0xa2, true, 200));
            True(detector.OnKey(0xa2, false, 220));
        });
    }
}
