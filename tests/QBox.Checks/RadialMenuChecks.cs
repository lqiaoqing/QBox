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

        checks.Run("轮盘配置：默认左右 Ctrl 0.5 秒，选项顺序为左右/仅左/仅右/长按右键/Ctrl 或右键", () =>
        {
            Equal(RadialMenuItems.ControlLeft, RadialMenuItems.NormalizeControlKey("left"));
            Equal(RadialMenuItems.ControlRight, RadialMenuItems.NormalizeControlKey("RIGHT"));
            Equal(RadialMenuItems.ControlBoth, RadialMenuItems.NormalizeControlKey("both"));
            Equal(RadialMenuItems.ControlRightMouse, RadialMenuItems.NormalizeControlKey("rightmouse"));
            Equal(RadialMenuItems.ControlCtrlOrRightMouse, RadialMenuItems.NormalizeControlKey("ctrlorrightmouse"));
            Equal(RadialMenuItems.ControlCtrlOrRightMouse, RadialMenuItems.NormalizeControlKey("CtrlOrRightMouse"));
            Equal(RadialMenuItems.ControlBoth, RadialMenuItems.NormalizeControlKey(null));
            Equal(RadialMenuItems.ControlBoth, RadialMenuItems.NormalizeControlKey("weird"));
            Equal(RadialMenuItems.ControlBoth, RadialMenuItems.DefaultControlKey);
            // 触发能力拆分：右键模式仅右键；双触发模式两种能力均为真；纯 Ctrl 模式不支持右键。
            True(RadialMenuItems.SupportsRightMouseTrigger(RadialMenuItems.ControlRightMouse));
            True(!RadialMenuItems.SupportsControlTrigger(RadialMenuItems.ControlRightMouse));
            True(RadialMenuItems.SupportsControlTrigger(RadialMenuItems.ControlBoth));
            True(RadialMenuItems.SupportsControlTrigger(RadialMenuItems.ControlLeft));
            True(RadialMenuItems.SupportsControlTrigger(RadialMenuItems.ControlRight));
            True(!RadialMenuItems.SupportsRightMouseTrigger(RadialMenuItems.ControlBoth));
            True(RadialMenuItems.SupportsControlTrigger(RadialMenuItems.ControlCtrlOrRightMouse));
            True(RadialMenuItems.SupportsRightMouseTrigger(RadialMenuItems.ControlCtrlOrRightMouse));
            Equal(800, RadialMenuItems.NormalizeHoldMilliseconds(800));
            Equal(500, RadialMenuItems.NormalizeHoldMilliseconds(1234));
            Equal(500, RadialMenuItems.NormalizeHoldMilliseconds(0));
            Equal(string.Join(",", new[]
            {
                RadialMenuItems.ControlBoth, RadialMenuItems.ControlLeft,
                RadialMenuItems.ControlRight, RadialMenuItems.ControlRightMouse,
                RadialMenuItems.ControlCtrlOrRightMouse
            }), string.Join(",", RadialMenuItems.ControlKeyChoices));
        });

        checks.Run("轮盘配置：1.3.54 迁移将右键用户切换为左右 Ctrl/0.5 秒，Ctrl 用户保留侧别与自定义时长", () =>
        {
            var migrated = RadialMenuItems.MigrateRightMouseToCtrlDefault("RightMouse", 800);
            Equal(RadialMenuItems.ControlBoth, migrated.ControlKey);
            Equal(500, migrated.HoldMilliseconds);

            var migratedDefault = RadialMenuItems.MigrateRightMouseToCtrlDefault("RightMouse", 500);
            Equal(RadialMenuItems.ControlBoth, migratedDefault.ControlKey);
            Equal(500, migratedDefault.HoldMilliseconds);

            var keptBoth800 = RadialMenuItems.MigrateRightMouseToCtrlDefault("Both", 800);
            Equal(RadialMenuItems.ControlBoth, keptBoth800.ControlKey);
            Equal(800, keptBoth800.HoldMilliseconds);

            var keptLeft1000 = RadialMenuItems.MigrateRightMouseToCtrlDefault("Left", 1000);
            Equal(RadialMenuItems.ControlLeft, keptLeft1000.ControlKey);
            Equal(1000, keptLeft1000.HoldMilliseconds);

            var keptRight1500 = RadialMenuItems.MigrateRightMouseToCtrlDefault("Right", 1500);
            Equal(RadialMenuItems.ControlRight, keptRight1500.ControlKey);
            Equal(1500, keptRight1500.HoldMilliseconds);

            var missing = RadialMenuItems.MigrateRightMouseToCtrlDefault(null, 0);
            Equal(RadialMenuItems.ControlBoth, missing.ControlKey);
            Equal(500, missing.HoldMilliseconds);

            var missingKey = RadialMenuItems.MigrateRightMouseToCtrlDefault(null, 800);
            Equal(RadialMenuItems.ControlBoth, missingKey.ControlKey);
            Equal(800, missingKey.HoldMilliseconds);

            var missingHold = RadialMenuItems.MigrateRightMouseToCtrlDefault("Both", 0);
            Equal(RadialMenuItems.ControlBoth, missingHold.ControlKey);
            Equal(500, missingHold.HoldMilliseconds);

            // 1.3.55 双触发模式已是有效配置，迁移规则不得覆盖用户选择或自定义时长。
            var dual = RadialMenuItems.MigrateRightMouseToCtrlDefault("CtrlOrRightMouse", 1500);
            Equal(RadialMenuItems.ControlCtrlOrRightMouse, dual.ControlKey);
            Equal(1500, dual.HoldMilliseconds);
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

        checks.Run("Ctrl 长按检测：左右侧码与扩展标志识别，Both 任选一侧", () =>
        {
            Equal(ControlHoldDetector.LeftControl, ControlHoldDetector.ResolveControlSide(0xa2, false));
            Equal(ControlHoldDetector.RightControl, ControlHoldDetector.ResolveControlSide(0xa3, false));
            Equal(ControlHoldDetector.LeftControl, ControlHoldDetector.ResolveControlSide(0x11, false));
            Equal(ControlHoldDetector.RightControl, ControlHoldDetector.ResolveControlSide(0x11, true));
            Equal(0, ControlHoldDetector.ResolveControlSide(0x43, false));

            var both = new ControlHoldDetector(500, RadialMenuItems.ControlBoth);
            both.OnKey(0xa2, false, true, 100);
            True(both.CandidateActive);
            Equal(ControlHoldDetector.LeftControl, both.CandidateControl);
            True(both.TryComplete(600, true, true, true));
            True(!both.CandidateActive);
            True(!both.TryComplete(700, true, true, true));

            // 成功后尚未松开 Ctrl，保持阻塞，自动重复也不能再次开始。
            both.OnKey(0xa2, false, true, 610);
            True(!both.CandidateActive);
            both.OnKey(0xa2, false, false, 650);
            both.OnKey(0xa3, false, true, 700);
            True(both.CandidateActive);
            Equal(ControlHoldDetector.RightControl, both.CandidateControl);
            True(both.TryComplete(1200, true, true, true));
            both.OnKey(0x11, true, false, 1210);
            both.OnKey(0x11, false, true, 1300);
            True(both.CandidateActive);
            Equal(ControlHoldDetector.LeftControl, both.CandidateControl);
        });

        checks.Run("Ctrl 长按检测：指定侧独占，另一侧不误触，Shift/Alt/Win 与其他键取消", () =>
        {
            var leftOnly = new ControlHoldDetector(500, RadialMenuItems.ControlLeft);
            leftOnly.OnKey(0xa3, false, true, 0);
            True(!leftOnly.CandidateActive);
            leftOnly.OnKey(0xa3, false, false, 10);
            leftOnly.OnKey(0xa2, false, true, 20);
            True(leftOnly.CandidateActive);

            var rightOnly = new ControlHoldDetector(500, RadialMenuItems.ControlRight);
            rightOnly.OnKey(0xa2, false, true, 0);
            True(!rightOnly.CandidateActive);
            rightOnly.OnKey(0xa2, false, false, 10);
            rightOnly.OnKey(0xa3, false, true, 20);
            True(rightOnly.CandidateActive);

            var modified = new ControlHoldDetector(500, RadialMenuItems.ControlBoth);
            modified.OnKey(0xa0, false, true, 0);
            modified.OnKey(0xa2, false, true, 10);
            True(!modified.CandidateActive);
            modified.OnKey(0xa2, false, false, 20);
            modified.OnKey(0xa0, false, false, 30);
            modified.OnKey(0xa2, false, true, 40);
            True(modified.CandidateActive);
            // 计时中按下其他键立即取消，并且 Ctrl 未抬起前保持阻塞。
            modified.OnKey(0x43, false, true, 50);
            True(!modified.CandidateActive);
            modified.OnKey(0x43, false, false, 60);
            modified.OnKey(0xa2, false, true, 70);
            True(!modified.CandidateActive);
            modified.OnKey(0xa2, false, false, 80);
            modified.OnKey(0xa2, false, true, 90);
            True(modified.CandidateActive);
            // 另一侧 Ctrl 按下属于组合键。
            modified.OnKey(0xa3, false, true, 100);
            True(!modified.CandidateActive);
            modified.OnKey(0xa2, false, false, 110);
            modified.OnKey(0xa3, false, false, 120);
            modified.OnKey(0xa2, false, true, 130);
            True(modified.CandidateActive);
        });

        checks.Run("Ctrl 长按检测：超时复核失败取消，状态同步清理残留，暂停取消候选", () =>
        {
            var detector = new ControlHoldDetector(500, RadialMenuItems.ControlBoth);
            detector.OnKey(0xa2, false, true, 0);
            True(!detector.TryComplete(499, true, true, true));
            True(!detector.CandidateActive);
            detector.OnKey(0xa2, false, false, 10);

            detector.OnKey(0xa2, false, true, 20);
            True(!detector.TryComplete(520, false, true, true));
            detector.OnKey(0xa2, false, false, 30);
            detector.OnKey(0xa2, false, true, 40);
            True(!detector.TryComplete(540, true, false, true));
            detector.OnKey(0xa2, false, false, 50);
            detector.OnKey(0xa2, false, true, 60);
            True(!detector.TryComplete(560, true, true, false));
            detector.OnKey(0xa2, false, false, 70);

            detector.OnKey(0xa2, false, true, 80);
            True(detector.CandidateActive);
            detector.SyncState(0, 0);
            True(!detector.CandidateActive);

            detector.OnKey(0xa2, false, true, 90);
            True(detector.CandidateActive);
            detector.Suppressed = true;
            True(!detector.CandidateActive);
            detector.Suppressed = false;
            detector.OnKey(0xa2, false, false, 100);
            detector.OnKey(0xa2, false, true, 110);
            True(detector.CandidateActive);
        });

        checks.Run("双击 Ctrl 检测：长按成功清除待确认候选，重置清空残留", () =>
        {
            var detector = new DoubleControlDetector();
            True(!detector.OnKey(0xa2, true, 10));
            True(!detector.OnKey(0xa2, false, 30));
            detector.ClearPending();
            True(!detector.OnKey(0xa2, true, 100));
            True(!detector.OnKey(0xa2, false, 120));
            True(!detector.OnKey(0xa2, true, 200));
            True(detector.OnKey(0xa2, false, 220));
            detector.Reset();
            True(!detector.OnKey(0xa2, true, 230));
            True(!detector.OnKey(0xa2, false, 240));
            True(!detector.OnKey(0xa2, true, 250));
            True(detector.OnKey(0xa2, false, 260));
        });
    }
}
