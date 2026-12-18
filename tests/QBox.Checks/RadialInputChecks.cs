using System.Diagnostics;
using QBox.Core.Input;
using QBox.Windows.Input;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class RadialInputChecks
{
    private sealed class FakeRadialProbe : IRadialTargetProbe
    {
        public nint Foreground { get; set; } = 100;
        public nint HitWindow { get; set; } = 100;
        public Func<int, int, nint>? HitAt { get; set; }
        public (int X, int Y) Cursor { get; set; } = (100, 100);
        public bool Swapped { get; set; }
        public bool ModifiersDown { get; set; }
        public bool OtherMouseDown { get; set; }
        public bool ShiftAltWin { get; set; }
        public int ControlSides { get; set; }
        public bool MouseCapture { get; set; }
        public bool Eligible { get; set; } = true;
        public HashSet<nint> IneligibleWindows { get; } = [];
        public HashSet<nint> DestroyedWindows { get; } = [];
        public Func<int, int, bool>? PanelHitTest { get; set; }

        public nint GetForegroundWindow() => Foreground;
        public nint HitTestWindow(int x, int y) => HitAt?.Invoke(x, y) ?? HitWindow;
        public bool IsWindow(nint hwnd) => hwnd != 0 && !DestroyedWindows.Contains(hwnd);
        public bool IsTargetEligible(nint hwnd) => Eligible && !IneligibleWindows.Contains(hwnd);
        public bool IsRightButtonSwapped() => Swapped;
        public bool IsAnyModifierDown() => ModifiersDown;
        public bool IsAnyOtherMouseButtonDown() => OtherMouseDown;
        public bool IsShiftAltWinDown() => ShiftAltWin;
        public int GetPressedControlSides() => ControlSides;
        public bool HasMouseCapture() => MouseCapture;
        public bool IsPointInsideRadialPanel(int x, int y) => PanelHitTest?.Invoke(x, y) ?? false;
        public (int X, int Y) GetCursorPosition() => Cursor;
    }

    private sealed class Harness
    {
        public readonly FakeRadialProbe Probe = new();
        public readonly List<RadialEffect> Effects = [];
        public readonly List<RadialReplayKind> Replays = [];
        public Func<RadialReplayKind, int> ReplayHandler = kind => kind == RadialReplayKind.RightDownUp ? 2 : 1;
        public readonly RadialInputSession Session;
        public long Now = 1000;

        public Harness(bool enabled = true, string key = RadialMenuItems.ControlRightMouse, int hold = 500,
            int dragX = 4, int dragY = 4, int jitter = 2)
        {
            Session = new RadialInputSession(Probe, kind =>
            {
                Replays.Add(kind);
                return ReplayHandler(kind);
            }, effect => Effects.Add(effect));
            Session.Configure(enabled, key, hold, dragX, dragY, jitter);
        }

        public RadialInputStateMachine Machine => Session.Machine;

        public bool Down(int x = 100, int y = 100, bool injected = false) =>
            Session.HandleMouseButton(RadialMouseButton.Right, true, x, y, injected, Now);
        public bool Up(int x = 100, int y = 100, bool injected = false) =>
            Session.HandleMouseButton(RadialMouseButton.Right, false, x, y, injected, Now);
        public bool Left(bool down, int x = 100, int y = 100) =>
            Session.HandleMouseButton(RadialMouseButton.Left, down, x, y, false, Now);
        public void Move(int x, int y) => Session.HandleMouseMove(x, y, false, Now);
        public void Wheel(int x = 100, int y = 100) => Session.HandleMouseWheel(false, x, y, Now);
        public void Timer() => Session.HandleTimer(Now);
        public bool Key(uint vk, bool down, bool extended = false) => Session.HandleKey(vk, extended, down, false, Now);
        public void Raw(bool available, bool down) => Session.HandleRawRightState(available, down, Now);
        public void Select(long sequenceId, string id) => Session.SelectRadialItem(sequenceId, id, Now);
        public RadialEffect? Last(RadialEffectKind kind) => Effects.LastOrDefault(effect => effect.Kind == kind);
        public int Count(RadialEffectKind kind) => Effects.Count(effect => effect.Kind == kind);
    }

    private static long ShowSequence(Harness h)
    {
        var show = h.Last(RadialEffectKind.ShowPanel);
        True(show.HasValue, "未产生显示面板效果");
        return show!.Value.SequenceId;
    }

    public static void Run(CheckSuite checks)
    {
        checks.Run("轮盘输入：右键短按立即回放一对 Down+Up，不等待长按时长", () =>
        {
            var h = new Harness();
            h.Now = 1000;
            True(h.Down());
            h.Now = 1100;
            True(h.Up());
            Equal(1, h.Replays.Count);
            Equal(RadialReplayKind.RightDownUp, h.Replays[0]);
            Equal(0, h.Effects.Count);
            True(!h.Machine.RightSequenceActive);
            True(h.Down());
        });

        checks.Run("轮盘输入：短按仅插入 Down 时补发一次 Up，失败或目标变化后停止接管", () =>
        {
            var h = new Harness();
            h.ReplayHandler = kind => kind == RadialReplayKind.RightDownUp ? 1 : 1;
            h.Now = 1000;
            True(h.Down());
            h.Now = 1100;
            True(h.Up());
            Equal(2, h.Replays.Count);
            Equal(RadialReplayKind.RightDownUp, h.Replays[0]);
            Equal(RadialReplayKind.RightUpOnly, h.Replays[1]);
            Equal(0, h.Count(RadialEffectKind.StopRightTakeover));
            True(!h.Machine.RightTakeoverPaused);

            var failed = new Harness();
            failed.ReplayHandler = kind => kind == RadialReplayKind.RightDownUp ? 1 : 0;
            failed.Now = 1000;
            True(failed.Down());
            failed.Now = 1100;
            True(failed.Up());
            Equal(2, failed.Replays.Count);
            Equal(1, failed.Count(RadialEffectKind.StopRightTakeover));
            True(failed.Machine.RightTakeoverPaused);
            True(!failed.Down());

            var changed = new Harness();
            changed.ReplayHandler = kind =>
            {
                if (kind == RadialReplayKind.RightDownUp) changed.Probe.HitWindow = 200;
                return 1;
            };
            changed.Now = 1000;
            True(changed.Down());
            changed.Now = 1100;
            True(changed.Up());
            Equal(1, changed.Replays.Count);
            Equal(1, changed.Count(RadialEffectKind.StopRightTakeover));
        });

        checks.Run("轮盘输入：回放零成功停止本次运行右键接管，后续原生直通", () =>
        {
            var h = new Harness();
            h.ReplayHandler = _ => 0;
            h.Now = 1000;
            True(h.Down());
            h.Now = 1100;
            True(h.Up());
            Equal(1, h.Replays.Count);
            Equal(1, h.Count(RadialEffectKind.StopRightTakeover));
            True(h.Machine.RightTakeoverPaused);
            True(!string.IsNullOrEmpty(h.Machine.RightPauseNotice));
            True(!h.Down());
            True(!h.Up());
        });

        checks.Run("轮盘输入：回放回调重入注入事件不递归、不重复触发", () =>
        {
            Harness h = null!;
            h = new Harness();
            h.ReplayHandler = kind =>
            {
                if (kind == RadialReplayKind.RightDownUp)
                {
                    // 模拟 SendInput 引发的注入事件重入钩子。
                    True(!h.Session.HandleMouseButton(RadialMouseButton.Right, true, 100, 100, injected: true, h.Now));
                    True(!h.Session.HandleMouseButton(RadialMouseButton.Right, false, 100, 100, injected: true, h.Now));
                }
                return 2;
            };
            h.Now = 1000;
            True(h.Down());
            h.Now = 1100;
            True(h.Up());
            Equal(1, h.Replays.Count);
            Equal(0, h.Effects.Count);
            True(!h.Machine.RightSequenceActive);
            True(h.Down());
        });

        checks.Run("轮盘输入：抖动容差 2 像素内保持候选，超过后立即补发 Down 交还拖动", () =>
        {
            var h = new Harness();
            h.Now = 1000;
            True(h.Down());
            h.Now = 1050;
            h.Move(102, 102);
            Equal(0, h.Replays.Count);
            h.Now = 1060;
            h.Move(103, 100);
            Equal(1, h.Replays.Count);
            Equal(RadialReplayKind.RightDownOnly, h.Replays[0]);
            True(h.Machine.RightSequenceActive);
            h.Now = 1100;
            h.Move(180, 140);
            Equal(1, h.Replays.Count);
            h.Now = 1200;
            True(!h.Up());
            True(!h.Machine.RightSequenceActive);
            Equal(0, h.Effects.Count);

            // 抖动容差受系统拖动阈值限制。
            var tight = new Harness(dragX: 1, dragY: 1, jitter: 2);
            tight.Now = 1000;
            True(tight.Down());
            tight.Now = 1020;
            tight.Move(102, 100);
            Equal(1, tight.Replays.Count);
            Equal(RadialReplayKind.RightDownOnly, tight.Replays[0]);
        });

        checks.Run("轮盘输入：拖动到其他对象不补点并吞掉对应 Up，不给新窗口补发点击", () =>
        {
            var h = new Harness();
            h.Probe.HitAt = (x, _) => x >= 110 ? 200 : 100;
            h.Now = 1000;
            True(h.Down());
            h.Now = 1050;
            h.Move(110, 100);
            Equal(0, h.Replays.Count);
            h.Now = 1100;
            True(h.Up());
            Equal(0, h.Effects.Count);
            True(!h.Machine.RightSequenceActive);
        });

        checks.Run("轮盘输入：达到阈值显示一次，物理 Up 仅结束配对，面板保留", () =>
        {
            var h = new Harness();
            h.Now = 1000;
            True(h.Down());
            h.Now = 1499;
            h.Timer();
            Equal(0, h.Effects.Count);
            h.Now = 1500;
            h.Timer();
            Equal(1, h.Count(RadialEffectKind.ShowPanel));
            var show = h.Last(RadialEffectKind.ShowPanel)!.Value;
            Equal(1L, show.SequenceId);
            Equal(RadialTriggerSource.RightMouse, show.Source);
            Equal((nint)100, show.TargetWindow);
            True(h.Machine.IsPanelSessionActive(show.SequenceId));
            h.Now = 1600;
            True(h.Up());
            Equal(1, h.Count(RadialEffectKind.ShowPanel));
            Equal(0, h.Count(RadialEffectKind.ClosePanel));
            True(h.Machine.IsPanelSessionActive(show.SequenceId));
            Equal(0, h.Replays.Count);
        });

        checks.Run("轮盘输入：Up 先于迟到计时器到达时按事件时间判定长按或短按", () =>
        {
            var h = new Harness();
            h.Now = 1000;
            True(h.Down());
            h.Now = 1499;
            True(h.Up());
            Equal(1, h.Replays.Count);
            Equal(0, h.Count(RadialEffectKind.ShowPanel));

            h.Now = 2000;
            True(h.Down());
            h.Now = 2500;
            True(h.Up());
            Equal(1, h.Count(RadialEffectKind.ShowPanel));
            Equal(2L, ShowSequence(h));

            // 关闭上一轮保留的面板后再测短按与迟到计时器。
            True(h.Key(0x1B, true));
            h.Now = 3000;
            True(h.Down());
            h.Now = 3499;
            True(h.Up());
            Equal(2, h.Replays.Count);

            // 已短按释放的序列，迟到计时器不能再次弹出。
            h.Now = 3600;
            h.Timer();
            Equal(1, h.Count(RadialEffectKind.ShowPanel));

            // 迟到计时器补触发长按。
            h.Now = 4000;
            True(h.Down());
            h.Now = 4520;
            h.Timer();
            Equal(2, h.Count(RadialEffectKind.ShowPanel));
        });

        checks.Run("轮盘输入：注入事件不启动候选，真实重复 Down 不重置计时", () =>
        {
            var h = new Harness();
            h.Now = 1000;
            True(!h.Down(injected: true));
            True(!h.Up(injected: true));
            Equal(0, h.Replays.Count);
            Equal(0, h.Effects.Count);

            True(h.Down());
            h.Now = 1200;
            True(!h.Down()); // 辅助校验不可用时无法确认释放：降级直通
            Equal(1, h.Count(RadialEffectKind.StopRightTakeover));
            True(h.Machine.RightTakeoverPaused);

            var confirmed = new Harness();
            confirmed.Raw(true, false);
            confirmed.Now = 1000;
            True(confirmed.Down());
            confirmed.Now = 1100;
            True(confirmed.Down()); // 已确认上一轮释放，按新序列处理
            confirmed.Now = 1600;
            confirmed.Timer();
            Equal(2L, ShowSequence(confirmed));
        });

        checks.Run("轮盘输入：候选期间组合键/其他鼠标键/滚轮取消并交还，目标不可靠时不补点", () =>
        {
            var key = new Harness();
            key.Now = 1000;
            True(key.Down());
            key.Now = 1100;
            True(!key.Key(0x43, true));
            Equal(1, key.Replays.Count);
            Equal(RadialReplayKind.RightDownOnly, key.Replays[0]);
            key.Now = 1150;
            True(!key.Up());
            Equal(0, key.Effects.Count);

            var mouse = new Harness();
            mouse.Now = 1000;
            True(mouse.Down());
            mouse.Now = 1050;
            True(!mouse.Left(true));
            Equal(1, mouse.Replays.Count);
            Equal(RadialReplayKind.RightDownOnly, mouse.Replays[0]);
            mouse.Now = 1100;
            True(!mouse.Up());

            var wheel = new Harness();
            wheel.Now = 1000;
            True(wheel.Down());
            wheel.Now = 1050;
            wheel.Wheel();
            Equal(1, wheel.Replays.Count);
            Equal(RadialReplayKind.RightDownOnly, wheel.Replays[0]);
            wheel.Now = 1100;
            True(!wheel.Up());

            var unreliable = new Harness();
            unreliable.Now = 1000;
            True(unreliable.Down());
            unreliable.Probe.HitWindow = 200;
            unreliable.Now = 1100;
            True(!unreliable.Key(0x43, true));
            Equal(0, unreliable.Replays.Count);
            unreliable.Now = 1150;
            True(unreliable.Up());
        });

        checks.Run("轮盘输入：候选期间焦点切换或目标销毁立即取消，不补点也不弹出", () =>
        {
            var focus = new Harness();
            focus.Now = 1000;
            True(focus.Down());
            focus.Probe.Foreground = 200;
            focus.Now = 1100;
            focus.Timer();
            focus.Now = 1500;
            focus.Timer();
            Equal(0, focus.Effects.Count);
            Equal(0, focus.Replays.Count);
            focus.Now = 1600;
            True(focus.Up());
            True(!focus.Machine.RightSequenceActive);

            var destroyed = new Harness();
            destroyed.Now = 1000;
            True(destroyed.Down());
            destroyed.Probe.DestroyedWindows.Add(100);
            destroyed.Now = 1100;
            destroyed.Timer();
            destroyed.Now = 1500;
            destroyed.Timer();
            Equal(0, destroyed.Effects.Count);
            Equal(0, destroyed.Replays.Count);
            destroyed.Now = 1600;
            True(destroyed.Up());
        });

        checks.Run("轮盘输入：原始鼠标辅助校验恢复丢失抬起，并忽略与钩子同时到达的原始事件", () =>
        {
            var lost = new Harness();
            lost.Raw(true, false);
            lost.Now = 1000;
            True(lost.Down());
            lost.Now = 1500;
            lost.Timer();
            Equal(1L, ShowSequence(lost));
            lost.Now = 1600;
            lost.Raw(true, false);
            Equal(1, lost.Count(RadialEffectKind.ClosePanel));
            True(!lost.Machine.IsPanelSessionActive(1));
            True(!lost.Machine.RightTakeoverPaused);
            True(!lost.Machine.RightSequenceActive);
            lost.Now = 1700;
            True(lost.Down());

            var race = new Harness();
            race.Raw(true, false);
            race.Now = 1000;
            True(race.Down());
            race.Now = 1010;
            race.Raw(true, false);
            race.Now = 1500;
            race.Timer();
            Equal(1, race.Count(RadialEffectKind.ShowPanel));
        });

        checks.Run("轮盘输入：已选动作等待触发键释放，1999/2000/2001 毫秒与点击起算硬截止", () =>
        {
            var ok = new Harness();
            ok.Now = 1000;
            True(ok.Down());
            ok.Now = 1500;
            ok.Timer();
            var seq = ShowSequence(ok);
            ok.Now = 1600;
            ok.Select(seq, "clipboard");
            Equal(0, ok.Count(RadialEffectKind.ExecuteAction));
            ok.Now = 3599;
            True(ok.Up());
            var execute = ok.Last(RadialEffectKind.ExecuteAction);
            True(execute.HasValue, "1999ms 释放应执行一次");
            Equal("clipboard", execute!.Value.Text);
            Equal(3600L, execute.Value.DeadlineMs);
            Equal(0, ok.Count(RadialEffectKind.CancelPending));
            True(!ok.Machine.IsPanelSessionActive(seq));

            var exact = new Harness();
            exact.Now = 1000;
            True(exact.Down());
            exact.Now = 1500;
            exact.Timer();
            exact.Now = 1600;
            exact.Select(ShowSequence(exact), "clipboard");
            exact.Now = 3600;
            True(exact.Up());
            Equal(0, exact.Count(RadialEffectKind.ExecuteAction));
            Equal(1, exact.Count(RadialEffectKind.CancelPending));

            var late = new Harness();
            late.Now = 1000;
            True(late.Down());
            late.Now = 1500;
            late.Timer();
            late.Now = 1600;
            late.Select(ShowSequence(late), "clipboard");
            late.Now = 3601;
            True(late.Up());
            Equal(0, late.Count(RadialEffectKind.ExecuteAction));
            Equal(1, late.Count(RadialEffectKind.CancelPending));

            // 等待超时由输入线程使令牌失效，之后释放不再执行。
            var timeout = new Harness();
            timeout.Now = 1000;
            True(timeout.Down());
            timeout.Now = 1500;
            timeout.Timer();
            var timeoutSeq = ShowSequence(timeout);
            timeout.Now = 1600;
            timeout.Select(timeoutSeq, "clipboard");
            timeout.Now = 3600;
            timeout.Timer();
            Equal(1, timeout.Count(RadialEffectKind.CancelPending));
            True(!timeout.Machine.IsPanelSessionActive(timeoutSeq));
            timeout.Now = 3700;
            True(timeout.Up());
            Equal(0, timeout.Count(RadialEffectKind.ExecuteAction));

            // 2 秒从点击确认开始计算，而不是从面板显示开始。
            var fromClick = new Harness();
            fromClick.Now = 1000;
            True(fromClick.Down());
            fromClick.Now = 1500;
            fromClick.Timer();
            fromClick.Now = 4500;
            fromClick.Select(ShowSequence(fromClick), "notes");
            fromClick.Now = 6499;
            True(fromClick.Up());
            Equal(1, fromClick.Count(RadialEffectKind.ExecuteAction));
            Equal(6500L, fromClick.Last(RadialEffectKind.ExecuteAction)!.Value.DeadlineMs);

            // 触发键已松开时点击立即执行。
            var released = new Harness();
            released.Now = 1000;
            True(released.Down());
            released.Now = 1500;
            released.Timer();
            released.Now = 1600;
            True(released.Up());
            released.Now = 1700;
            released.Select(ShowSequence(released), "notes");
            var immediate = released.Last(RadialEffectKind.ExecuteAction);
            True(immediate.HasValue);
            Equal(long.MaxValue, immediate!.Value.DeadlineMs);
        });

        checks.Run("轮盘输入：Esc 取消面板或待执行并吞掉按键，下一轮可正常使用", () =>
        {
            var h = new Harness();
            h.Now = 1000;
            True(h.Down());
            h.Now = 1500;
            h.Timer();
            var seq = ShowSequence(h);
            h.Now = 1600;
            True(h.Key(0x1B, true));
            Equal(1, h.Count(RadialEffectKind.ClosePanel));
            True(!h.Machine.IsPanelSessionActive(seq));
            True(h.Up());
            h.Now = 2000;
            True(h.Down());
            h.Now = 2500;
            h.Timer();
            Equal(2, h.Count(RadialEffectKind.ShowPanel));
            Equal(2L, ShowSequence(h));

            var pending = new Harness();
            pending.Now = 1000;
            True(pending.Down());
            pending.Now = 1500;
            pending.Timer();
            pending.Now = 1600;
            pending.Select(ShowSequence(pending), "notes");
            pending.Now = 1700;
            True(pending.Key(0x1B, true));
            Equal(1, pending.Count(RadialEffectKind.CancelPending));
            pending.Now = 1800;
            True(pending.Up());
            Equal(0, pending.Count(RadialEffectKind.ExecuteAction));
        });

        checks.Run("轮盘输入：外部点击取消面板且不穿透，不吞点击、不启动第二次候选", () =>
        {
            var h = new Harness();
            h.Probe.PanelHitTest = (x, _) => x >= 1000;
            h.Now = 1000;
            True(h.Down());
            h.Now = 1500;
            h.Timer();
            var seq = ShowSequence(h);
            h.Now = 1550;
            True(!h.Left(true, 1100, 500));
            Equal(0, h.Count(RadialEffectKind.ClosePanel));
            True(!h.Left(false, 1100, 500));
            True(!h.Left(true, 10, 10));
            Equal(1, h.Count(RadialEffectKind.ClosePanel));
            True(!h.Machine.IsPanelSessionActive(seq));
            True(h.Up());
            h.Now = 2000;
            True(h.Down());

            var right = new Harness();
            right.Probe.PanelHitTest = (x, _) => x >= 1000;
            right.Now = 1000;
            True(right.Down());
            right.Now = 1500;
            right.Timer();
            Equal(1, right.Count(RadialEffectKind.ShowPanel));
            right.Now = 1600;
            True(!right.Down(10, 10));
            Equal(1, right.Count(RadialEffectKind.ClosePanel));
            right.Now = 1650;
            True(right.Up());
            True(!right.Machine.RightSequenceActive);
        });

        checks.Run("轮盘输入：Ctrl 三模式侧别、独占规则、自动重复与修饰键取消", () =>
        {
            var both = new Harness(key: RadialMenuItems.ControlBoth);
            both.Now = 1000;
            True(!both.Key(0xa2, true));
            both.Now = 1500;
            both.Timer();
            var leftShow = both.Last(RadialEffectKind.ShowPanel);
            True(leftShow.HasValue);
            Equal(RadialTriggerSource.ControlLeft, leftShow!.Value.Source);
            True(!both.Key(0xa2, false));
            Equal(0, both.Count(RadialEffectKind.ClosePanel));
            both.Now = 1600;
            both.Select(ShowSequence(both), "notes");
            Equal(1, both.Count(RadialEffectKind.ExecuteAction));

            var rightBoth = new Harness(key: RadialMenuItems.ControlBoth);
            rightBoth.Now = 1000;
            rightBoth.Key(0x11, true, extended: true);
            rightBoth.Now = 1500;
            rightBoth.Timer();
            Equal(RadialTriggerSource.ControlRight, rightBoth.Last(RadialEffectKind.ShowPanel)!.Value.Source);

            var leftOnly = new Harness(key: RadialMenuItems.ControlLeft);
            leftOnly.Now = 1000;
            leftOnly.Key(0xa3, true);
            leftOnly.Now = 1500;
            leftOnly.Timer();
            Equal(0, leftOnly.Count(RadialEffectKind.ShowPanel));
            leftOnly.Key(0xa3, false);
            leftOnly.Now = 1600;
            leftOnly.Key(0xa2, true);
            leftOnly.Now = 2100;
            leftOnly.Timer();
            Equal(1, leftOnly.Count(RadialEffectKind.ShowPanel));

            var rightOnly = new Harness(key: RadialMenuItems.ControlRight);
            rightOnly.Now = 1000;
            rightOnly.Key(0xa2, true);
            rightOnly.Now = 1500;
            rightOnly.Timer();
            Equal(0, rightOnly.Count(RadialEffectKind.ShowPanel));
            rightOnly.Key(0xa2, false);
            rightOnly.Now = 1600;
            rightOnly.Key(0xa3, true);
            rightOnly.Now = 2100;
            rightOnly.Timer();
            Equal(1, rightOnly.Count(RadialEffectKind.ShowPanel));

            // 另一侧 Ctrl、Shift、其他键均取消，并需全部松开后重新开始。
            var otherSide = new Harness(key: RadialMenuItems.ControlBoth);
            otherSide.Now = 1000;
            otherSide.Key(0xa2, true);
            otherSide.Now = 1100;
            otherSide.Key(0xa3, true);
            otherSide.Now = 1500;
            otherSide.Timer();
            Equal(0, otherSide.Count(RadialEffectKind.ShowPanel));
            otherSide.Key(0xa2, false);
            otherSide.Key(0xa3, false);
            otherSide.Now = 1600;
            otherSide.Key(0xa2, true);
            otherSide.Now = 2100;
            otherSide.Timer();
            Equal(1, otherSide.Count(RadialEffectKind.ShowPanel));
            otherSide.Key(0xa2, false);

            var modifier = new Harness(key: RadialMenuItems.ControlBoth);
            modifier.Now = 1000;
            modifier.Key(0xa2, true);
            modifier.Now = 1100;
            modifier.Key(0xa0, true);
            modifier.Now = 1500;
            modifier.Timer();
            Equal(0, modifier.Count(RadialEffectKind.ShowPanel));
            modifier.Key(0xa0, false);
            modifier.Key(0xa2, false);
            modifier.Now = 1600;
            modifier.Key(0xa2, true);
            modifier.Now = 2100;
            modifier.Timer();
            Equal(1, modifier.Count(RadialEffectKind.ShowPanel));

            var autoRepeat = new Harness(key: RadialMenuItems.ControlBoth);
            autoRepeat.Now = 1000;
            autoRepeat.Key(0xa2, true);
            autoRepeat.Now = 1200;
            autoRepeat.Key(0xa2, true);
            autoRepeat.Now = 1500;
            autoRepeat.Timer();
            Equal(1, autoRepeat.Count(RadialEffectKind.ShowPanel));

            var foreground = new Harness(key: RadialMenuItems.ControlBoth);
            foreground.Now = 1000;
            foreground.Key(0xa2, true);
            foreground.Probe.Foreground = 200;
            foreground.Now = 1100;
            foreground.Timer();
            foreground.Now = 1500;
            foreground.Timer();
            Equal(0, foreground.Count(RadialEffectKind.ShowPanel));
        });

        checks.Run("轮盘输入：Ctrl 触发等待释放执行一次，超时取消，松开后点击立即执行", () =>
        {
            var held = new Harness(key: RadialMenuItems.ControlBoth);
            held.Now = 1000;
            held.Key(0xa2, true);
            held.Now = 1500;
            held.Timer();
            var seq = ShowSequence(held);
            held.Now = 1600;
            held.Select(seq, "notes");
            Equal(0, held.Count(RadialEffectKind.ExecuteAction));
            held.Now = 3599;
            held.Key(0xa2, false);
            var execute = held.Last(RadialEffectKind.ExecuteAction);
            True(execute.HasValue);
            Equal(3600L, execute!.Value.DeadlineMs);

            var exact = new Harness(key: RadialMenuItems.ControlBoth);
            exact.Now = 1000;
            exact.Key(0xa2, true);
            exact.Now = 1500;
            exact.Timer();
            exact.Now = 1600;
            exact.Select(ShowSequence(exact), "notes");
            exact.Now = 3600;
            exact.Key(0xa2, false);
            Equal(0, exact.Count(RadialEffectKind.ExecuteAction));
            Equal(1, exact.Count(RadialEffectKind.CancelPending));

            var released = new Harness(key: RadialMenuItems.ControlBoth);
            released.Now = 1000;
            released.Key(0xa2, true);
            released.Now = 1500;
            released.Timer();
            released.Now = 1600;
            released.Key(0xa2, false);
            released.Now = 1700;
            released.Select(ShowSequence(released), "notes");
            Equal(1, released.Count(RadialEffectKind.ExecuteAction));
            Equal(long.MaxValue, released.Last(RadialEffectKind.ExecuteAction)!.Value.DeadlineMs);
        });

        checks.Run("轮盘输入：双击 Ctrl 搜索与长按互斥，组合取消不残留单击，搜索改键不影响轮盘", () =>
        {
            var h = new Harness(key: RadialMenuItems.ControlBoth);
            h.Session.SetSearchDoubleCtrl(true);
            h.Now = 1000;
            h.Key(0xa2, true);
            h.Now = 1020;
            h.Key(0xa2, false);
            Equal(0, h.Count(RadialEffectKind.ToggleSearch));
            h.Now = 1100;
            h.Key(0xa2, true);
            h.Now = 1120;
            h.Key(0xa2, false);
            Equal(1, h.Count(RadialEffectKind.ToggleSearch));

            var hold = new Harness(key: RadialMenuItems.ControlBoth);
            hold.Session.SetSearchDoubleCtrl(true);
            hold.Now = 1000;
            hold.Key(0xa2, true);
            hold.Now = 1500;
            hold.Timer();
            Equal(1, hold.Count(RadialEffectKind.ShowPanel));
            hold.Now = 1600;
            hold.Key(0xa2, false);
            Equal(0, hold.Count(RadialEffectKind.ToggleSearch));

            // 长按候选被鼠标点击取消：松开 Ctrl 不得被当成双击搜索的第一次短按。
            var canceled = new Harness(key: RadialMenuItems.ControlBoth);
            canceled.Session.SetSearchDoubleCtrl(true);
            canceled.Now = 1000;
            canceled.Key(0xa2, true);
            canceled.Now = 1200;
            True(!canceled.Left(true));
            True(!canceled.Left(false));
            canceled.Now = 1300;
            canceled.Key(0xa2, false);
            Equal(0, canceled.Count(RadialEffectKind.ToggleSearch));
            canceled.Now = 1400;
            canceled.Key(0xa2, true);
            canceled.Now = 1420;
            canceled.Key(0xa2, false);
            canceled.Now = 1500;
            canceled.Key(0xa2, true);
            canceled.Now = 1520;
            canceled.Key(0xa2, false);
            Equal(1, canceled.Count(RadialEffectKind.ToggleSearch));

            // 搜索改为其他热键后关闭双击检测，轮盘 Ctrl 长按仍可用。
            var changed = new Harness(key: RadialMenuItems.ControlBoth);
            changed.Session.SetSearchDoubleCtrl(true);
            changed.Session.SetSearchDoubleCtrl(false);
            changed.Now = 1000;
            changed.Key(0xa2, true);
            changed.Now = 1020;
            changed.Key(0xa2, false);
            changed.Now = 1100;
            changed.Key(0xa2, true);
            changed.Now = 1120;
            changed.Key(0xa2, false);
            Equal(0, changed.Count(RadialEffectKind.ToggleSearch));
            changed.Now = 1200;
            changed.Key(0xa2, true);
            changed.Now = 1700;
            changed.Timer();
            Equal(1, changed.Count(RadialEffectKind.ShowPanel));
        });

        checks.Run("轮盘输入：锁屏取消会话并使令牌失效，右键未释放时暂停本次运行接管", () =>
        {
            var held = new Harness();
            held.Now = 1000;
            True(held.Down());
            held.Now = 1500;
            held.Timer();
            var seq = ShowSequence(held);
            held.Now = 1600;
            var generation = held.Last(RadialEffectKind.ShowPanel)!.Value.Generation;
            True(held.Machine.IsExecutionAllowed(generation));
            held.Session.SetSessionLocked(true);
            Equal(1, held.Count(RadialEffectKind.ClosePanel));
            Equal(1, held.Count(RadialEffectKind.StopRightTakeover));
            True(held.Machine.RightTakeoverPaused);
            True(!held.Machine.IsPanelSessionActive(seq));
            True(!held.Machine.IsExecutionAllowed(generation));
            held.Session.SetSessionLocked(false);
            held.Now = 1700;
            True(!held.Down());

            var released = new Harness();
            released.Now = 1000;
            True(released.Down());
            released.Now = 1500;
            True(released.Up());
            Equal(1, released.Count(RadialEffectKind.ShowPanel));
            released.Now = 1600;
            released.Session.SetSessionLocked(true);
            Equal(1, released.Count(RadialEffectKind.ClosePanel));
            Equal(0, released.Count(RadialEffectKind.StopRightTakeover));
            True(!released.Machine.RightTakeoverPaused);
            released.Session.SetSessionLocked(false);
            released.Now = 1700;
            True(released.Down());

            var ctrl = new Harness(key: RadialMenuItems.ControlBoth);
            ctrl.Now = 1000;
            ctrl.Key(0xa2, true);
            ctrl.Now = 1100;
            ctrl.Session.SetSessionLocked(true);
            ctrl.Now = 1500;
            ctrl.Timer();
            Equal(0, ctrl.Count(RadialEffectKind.ShowPanel));
            ctrl.Session.SetSessionLocked(false);
            ctrl.Now = 1600;
            ctrl.Key(0xa2, false);
            ctrl.Now = 1700;
            ctrl.Key(0xa2, true);
            ctrl.Now = 2200;
            ctrl.Timer();
            Equal(1, ctrl.Count(RadialEffectKind.ShowPanel));
        });

        checks.Run("轮盘输入：钩子故障取消会话并使令牌失效，进入原生直通并提示一次", () =>
        {
            var h = new Harness();
            h.Now = 1000;
            True(h.Down());
            h.Now = 1500;
            h.Timer();
            var seq = ShowSequence(h);
            var generation = h.Last(RadialEffectKind.ShowPanel)!.Value.Generation;
            h.Now = 1600;
            h.Session.HandleHookFault("鼠标钩子异常");
            Equal(1, h.Count(RadialEffectKind.ClosePanel));
            Equal(1, h.Count(RadialEffectKind.StopRightTakeover));
            True(!h.Machine.IsPanelSessionActive(seq));
            True(!h.Machine.IsExecutionAllowed(generation));
            True(h.Machine.RightTakeoverPaused);
            h.Now = 1700;
            True(!h.Down());
            True(!h.Up());
        });

        checks.Run("轮盘输入：暂停原因独立集合，取消候选与面板但不遗忘右键抬起配对", () =>
        {
            var h = new Harness();
            h.Now = 1000;
            True(h.Down());
            h.Now = 1100;
            h.Session.SetPause(RadialPauseReason.HotkeyCapture, true);
            h.Now = 1120;
            True(h.Up());
            h.Now = 1200;
            True(!h.Down());
            h.Session.SetPause(RadialPauseReason.Screenshot, true);
            h.Session.SetPause(RadialPauseReason.HotkeyCapture, false);
            h.Now = 1300;
            True(!h.Down());
            h.Session.SetPause(RadialPauseReason.Screenshot, false);
            h.Now = 1400;
            True(h.Down());

            var panel = new Harness();
            panel.Now = 1000;
            True(panel.Down());
            panel.Now = 1500;
            panel.Timer();
            var seq = ShowSequence(panel);
            panel.Now = 1600;
            panel.Select(seq, "notes");
            panel.Now = 1700;
            panel.Session.SetPause(RadialPauseReason.Screenshot, true);
            Equal(1, panel.Count(RadialEffectKind.CancelPending));
            True(!panel.Machine.IsPanelSessionActive(seq));
            panel.Now = 1800;
            True(panel.Up());
            Equal(0, panel.Count(RadialEffectKind.ExecuteAction));
        });

        checks.Run("轮盘输入：配置变化保留已按下序列快照，禁用或切换触发方式取消候选与面板", () =>
        {
            var hold = new Harness();
            hold.Now = 1000;
            True(hold.Down());
            hold.Session.Configure(true, RadialMenuItems.ControlRightMouse, 800, 4, 4, 2);
            hold.Now = 1500;
            hold.Timer();
            Equal(1, hold.Count(RadialEffectKind.ShowPanel));

            var disabled = new Harness();
            disabled.Now = 1000;
            True(disabled.Down());
            disabled.Session.Configure(false, RadialMenuItems.ControlRightMouse, 500, 4, 4, 2);
            Equal(0, disabled.Replays.Count);
            disabled.Now = 1100;
            True(disabled.Up());
            disabled.Now = 1200;
            True(!disabled.Down());

            var panel = new Harness();
            panel.Now = 1000;
            True(panel.Down());
            panel.Now = 1500;
            panel.Timer();
            var seq = ShowSequence(panel);
            panel.Now = 1600;
            panel.Session.Configure(true, RadialMenuItems.ControlLeft, 500, 4, 4, 2);
            Equal(1, panel.Count(RadialEffectKind.ClosePanel));
            True(!panel.Machine.IsPanelSessionActive(seq));
            True(panel.Up());
        });

        checks.Run("轮盘输入：交换主副键、修饰键、其他鼠标键、已有捕获、权限不可信时整轮原生直通", () =>
        {
            var cases = new Action<FakeRadialProbe>[]
            {
                probe => probe.Swapped = true,
                probe => probe.ModifiersDown = true,
                probe => probe.OtherMouseDown = true,
                probe => probe.MouseCapture = true,
                probe => probe.IneligibleWindows.Add(100),
                probe => probe.Eligible = false
            };
            foreach (var configure in cases)
            {
                var h = new Harness();
                configure(h.Probe);
                h.Now = 1000;
                True(!h.Down());
                h.Now = 1600;
                True(!h.Up());
                Equal(0, h.Replays.Count);
                Equal(0, h.Effects.Count);
                True(!h.Machine.RightSequenceActive);
            }
        });

        checks.Run("轮盘输入：五档长按时长阈值前1ms、到点、后1ms与迟到计时器", () =>
        {
            foreach (var hold in RadialMenuItems.HoldMillisecondsChoices)
            {
                var shortClick = new Harness(hold: hold);
                shortClick.Now = 1000;
                True(shortClick.Down());
                shortClick.Now = 1000 + hold - 1;
                True(shortClick.Up());
                Equal(1, shortClick.Replays.Count);
                Equal(0, shortClick.Count(RadialEffectKind.ShowPanel));

                var atThreshold = new Harness(hold: hold);
                atThreshold.Now = 1000;
                True(atThreshold.Down());
                atThreshold.Now = 1000 + hold;
                True(atThreshold.Up());
                Equal(1, atThreshold.Count(RadialEffectKind.ShowPanel));
                Equal(0, atThreshold.Replays.Count);

                var afterThreshold = new Harness(hold: hold);
                afterThreshold.Now = 1000;
                True(afterThreshold.Down());
                afterThreshold.Now = 1000 + hold + 1;
                True(afterThreshold.Up());
                Equal(1, afterThreshold.Count(RadialEffectKind.ShowPanel));

                var lateTimer = new Harness(hold: hold);
                lateTimer.Now = 1000;
                True(lateTimer.Down());
                lateTimer.Now = 1000 + hold - 1;
                lateTimer.Timer();
                Equal(0, lateTimer.Count(RadialEffectKind.ShowPanel));
                lateTimer.Now = 1000 + hold + 20;
                lateTimer.Timer();
                Equal(1, lateTimer.Count(RadialEffectKind.ShowPanel));
                Equal(1L, ShowSequence(lateTimer));

                var shortThenLate = new Harness(hold: hold);
                shortThenLate.Now = 1000;
                True(shortThenLate.Down());
                shortThenLate.Now = 1000 + hold - 1;
                True(shortThenLate.Up());
                shortThenLate.Now = 1000 + hold + 30;
                shortThenLate.Timer();
                Equal(0, shortThenLate.Count(RadialEffectKind.ShowPanel));
            }
        });

        checks.Run("轮盘输入：Ctrl 候选期间按住其他鼠标键或拖动取消", () =>
        {
            var drag = new Harness(key: RadialMenuItems.ControlBoth);
            drag.Now = 1000;
            drag.Key(0xa2, true);
            drag.Now = 1100;
            drag.Probe.OtherMouseDown = true;
            drag.Move(120, 120);
            drag.Now = 1500;
            drag.Timer();
            Equal(0, drag.Count(RadialEffectKind.ShowPanel));

            var deadline = new Harness(key: RadialMenuItems.ControlBoth);
            deadline.Now = 1000;
            deadline.Key(0xa2, true);
            deadline.Probe.OtherMouseDown = true;
            deadline.Now = 1500;
            deadline.Timer();
            Equal(0, deadline.Count(RadialEffectKind.ShowPanel));
        });

        checks.Run("轮盘输入：事件时间映射兼容 32 位计时器回绕", () =>
        {
            Equal(980L, RadialClock.ToMonotonic(1000, 5, unchecked((uint)(-15))));
            Equal(1000L, RadialClock.ToMonotonic(1000, 0, 0));
            Equal(1000L, RadialClock.ToMonotonic(1000, 0, 0x80000000u));
            Equal(990L, RadialClock.ToMonotonic(1000, 0, unchecked((uint)(-10))));
        });

        checks.Run("轮盘输入：100 轮混合操作无卡死、错投、重复执行或状态残留，处理耗时 P99 低于 2 毫秒", () =>
        {
            var h = new Harness();
            var samples = new List<double>(1024);
            void Measure(Action action)
            {
                var start = Stopwatch.GetTimestamp();
                action();
                samples.Add((Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency);
            }

            h.Now = 10_000;
            for (var round = 0; round < 100; round++)
            {
                switch (round % 4)
                {
                    case 0:
                        Measure(() => True(h.Down()));
                        h.Now += 100;
                        Measure(() => True(h.Up()));
                        h.Now += 100;
                        break;
                    case 1:
                        Measure(() => True(h.Down()));
                        h.Now += 500;
                        Measure(h.Timer);
                        var seq = ShowSequence(h);
                        h.Now += 50;
                        Measure(() => h.Select(seq, "notes"));
                        h.Now += 1999;
                        Measure(() => True(h.Up()));
                        h.Now += 20;
                        break;
                    case 2:
                        Measure(() => True(h.Down()));
                        h.Now += 50;
                        Measure(() => h.Move(103, 100));
                        h.Now += 30;
                        Measure(() => True(!h.Up()));
                        h.Now += 20;
                        break;
                    default:
                        Measure(() => True(h.Down()));
                        h.Now += 100;
                        Measure(() => True(!h.Key(0x43, true)));
                        h.Now += 10;
                        Measure(() => True(!h.Key(0x43, false)));
                        h.Now += 10;
                        Measure(() => True(!h.Up()));
                        h.Now += 20;
                        break;
                }
            }

            Equal(75, h.Replays.Count);
            Equal(25, h.Count(RadialEffectKind.ShowPanel));
            Equal(25, h.Count(RadialEffectKind.ExecuteAction));
            Equal(0, h.Count(RadialEffectKind.StopRightTakeover));
            Equal(0, h.Count(RadialEffectKind.CancelPending));
            True(!h.Machine.RightSequenceActive);
            True(!h.Machine.PanelVisible);
            True(!h.Machine.RightTakeoverPaused);
            samples.Sort();
            var p99 = samples[(int)Math.Floor((samples.Count - 1) * 0.99)];
            True(p99 < 2.0, $"P99 处理耗时过高：{p99:F3} ms");
        });
    }
}
