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
        public bool RightMouseDown { get; set; }
        public bool ShiftAltWin { get; set; }
        public int ControlSides { get; set; }
        public bool MouseCapture { get; set; }
        public bool Eligible { get; set; } = true;
        public RadialTargetCategory Category { get; set; } = RadialTargetCategory.Normal;
        public Dictionary<nint, RadialTargetCategory>? CategoryByWindow { get; set; }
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
        public bool IsAnyMouseButtonDown() => OtherMouseDown || RightMouseDown;
        public bool IsShiftAltWinDown() => ShiftAltWin;
        public int GetPressedControlSides() => ControlSides;
        public bool HasMouseCapture() => MouseCapture;
        public bool IsPointInsideRadialPanel(int x, int y) => PanelHitTest?.Invoke(x, y) ?? false;
        public (int X, int Y) GetCursorPosition() => Cursor;
        public RadialTargetCategory GetTargetCategory(nint hwnd) =>
            CategoryByWindow != null && CategoryByWindow.TryGetValue(hwnd, out var category) ? category : Category;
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
            int dragX = 4, int dragY = 4, int jitter = 8, RadialTargetCategory category = RadialTargetCategory.Normal)
        {
            Probe.Category = category;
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
        public void Raw(bool available, bool down, nint device = 0) => Session.HandleRawRightState(available, down, Now, device);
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

        checks.Run("轮盘输入：特殊场景沿用 1.3.53 容差，连续唤起小幅回摆不丢候选，达到系统拖动阈值仍交还", () =>
        {
            foreach (var threshold in new[] { 4, 6, 8 })
            {
                var h = new Harness(dragX: threshold, dragY: threshold, category: RadialTargetCategory.Desktop);
                for (var i = 0; i < 100; i++)
                {
                    True(h.Down());
                    h.Raw(true, true);
                    h.Move(100 + threshold - 1, 100);
                    h.Move(100, 100);
                    h.Now += 500;
                    h.Timer();
                    True(h.Machine.PanelVisible);
                    if (i % 2 == 0) h.Raw(true, false);
                    True(h.Up());
                    if (i % 2 != 0) h.Raw(true, false);
                    True(h.Machine.PanelVisible);
                    True(h.Key(0x1B, true));
                    h.Key(0x1B, false);
                    h.Now += 15;
                }
                Equal(0, h.Replays.Count);
                True(h.Down());
                h.Move(100, 100 + threshold);
                Equal(RadialReplayKind.RightDownOnly, h.Replays.Single());
                True(!h.Up());
            }
        });

        checks.Run("轮盘输入：上一轮 Raw Up 延迟超过复核窗口也不得结束本轮按下", () =>
        {
            foreach (var delay in new[] { 10, 30, 31, 80, 200, 1001 })
            {
                var h = new Harness();
                True(h.Down());
                h.Raw(true, true);
                h.Now += 500;
                h.Timer();
                True(h.Up());
                True(h.Key(0x1B, true));
                h.Key(0x1B, false);
                h.Now += delay - 1;
                True(h.Down());
                h.Now++;
                h.Raw(true, false);
                True(!h.Machine.AuxReleasePending);
                h.Raw(true, true);
                h.Now += 35;
                h.Timer();
                h.Now += 500;
                h.Timer();
                True(h.Machine.PanelVisible);
                h.Raw(true, false);
                True(h.Machine.AuxReleasePending);
                True(h.Up());
                True(h.Machine.PanelVisible);
                Equal(2, h.Count(RadialEffectKind.ShowPanel));
            }
        });

        checks.Run("轮盘输入：另一设备的释放与无配对辅助释放不影响本次按住", () =>
        {
            var h = new Harness();
            True(h.Down());
            h.Session.HandleRawRightState(true, false, 1010, 1);
            True(!h.Machine.AuxReleasePending);
            h.Session.HandleRawRightState(true, true, 1020, 1);
            h.Session.HandleRawRightState(true, false, 1030, 2);
            True(!h.Machine.AuxReleasePending);
            h.Now = 1500;
            h.Timer();
            True(h.Machine.PanelVisible);
            h.Session.HandleRawRightState(true, false, 1510, 1);
            True(h.Machine.AuxReleasePending);
            h.Now = 1511;
            True(h.Up());
            True(h.Machine.PanelVisible);
        });

        checks.Run("轮盘输入：特殊场景显式限制抖动容差为 2 像素时，超过后立即补发 Down 交还拖动", () =>
        {
            var h = new Harness(jitter: 2, category: RadialTargetCategory.Browser);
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
            var tight = new Harness(dragX: 1, dragY: 1, jitter: 2, category: RadialTargetCategory.Explorer);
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
            h.Move(130, 100); // 超过 24px 直接交还；目标已变为其他对象则丢弃不补点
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

        checks.Run("轮盘输入：Raw Up 仅登记待复核，Hook Up 是正常释放唯一权威（两路顺序与时间差 0/1/10/29/30/31ms）", () =>
        {
            foreach (var delta in new[] { 0, 1, 10, 29, 30, 31 })
            {
                // Hook Up 先到：之后迟到的 Raw Up 必须被忽略，面板保留、不产生 ClosePanel。
                var hookFirst = new Harness();
                hookFirst.Now = 1000;
                True(hookFirst.Down());
                hookFirst.Raw(true, true);
                hookFirst.Now = 1500;
                hookFirst.Timer();
                Equal(1L, ShowSequence(hookFirst));
                hookFirst.Now = 1600;
                True(hookFirst.Up());
                hookFirst.Now = 1600 + delta;
                hookFirst.Raw(true, false);
                Equal(1, hookFirst.Count(RadialEffectKind.ShowPanel));
                Equal(0, hookFirst.Count(RadialEffectKind.ClosePanel));
                True(hookFirst.Machine.PanelVisible, $"hook-first delta={delta} 面板应保留");
                True(!hookFirst.Machine.RightSequenceActive);

                // Raw Up 先到：确认截止 30ms 前到达的 Hook Up 必须按真实事件时间正常释放。
                var rawFirst = new Harness();
                rawFirst.Now = 1000;
                True(rawFirst.Down());
                rawFirst.Raw(true, true);
                rawFirst.Now = 1500;
                rawFirst.Timer();
                Equal(1L, ShowSequence(rawFirst));
                rawFirst.Now = 1600;
                rawFirst.Raw(true, false);
                True(rawFirst.Machine.AuxReleasePending, "Raw Up 后应进入待复核");
                Equal(1, rawFirst.Count(RadialEffectKind.ShowPanel));
                Equal(0, rawFirst.Count(RadialEffectKind.ClosePanel));
                if (delta < 30)
                {
                    rawFirst.Now = 1600 + delta;
                    rawFirst.Timer(); // 截止前计时器不得提前确认漏收
                    True(rawFirst.Machine.AuxReleasePending);
                    Equal(0, rawFirst.Count(RadialEffectKind.ClosePanel));
                    True(rawFirst.Up());
                    True(rawFirst.Machine.PanelVisible);
                    Equal(0, rawFirst.Count(RadialEffectKind.ClosePanel));
                }
                else if (delta == 30)
                {
                    // 恰好 30ms：计时器先处理时确认漏收；Held 仅清配对，面板保留，迟到 Hook Up 吞掉一次。
                    rawFirst.Now = 1630;
                    rawFirst.Timer();
                    True(!rawFirst.Machine.AuxReleasePending);
                    True(rawFirst.Machine.PanelVisible);
                    Equal(0, rawFirst.Count(RadialEffectKind.ClosePanel));
                    True(!rawFirst.Machine.RightSequenceActive);
                    True(rawFirst.Up());
                    True(rawFirst.Machine.PanelVisible);
                    Equal(0, rawFirst.Count(RadialEffectKind.ClosePanel));

                    // 同为 30ms，但 Hook Up 先处理：仍按正常释放，面板保留。
                    var tieHookFirst = new Harness();
                    tieHookFirst.Now = 1000;
                    True(tieHookFirst.Down());
                    tieHookFirst.Raw(true, true);
                    tieHookFirst.Now = 1500;
                    tieHookFirst.Timer();
                    tieHookFirst.Now = 1600;
                    tieHookFirst.Raw(true, false);
                    tieHookFirst.Now = 1630;
                    True(tieHookFirst.Up());
                    tieHookFirst.Timer();
                    Equal(0, tieHookFirst.Count(RadialEffectKind.ClosePanel));
                    True(tieHookFirst.Machine.PanelVisible);
                    True(!tieHookFirst.Machine.AuxReleasePending);
                }
                else
                {
                    rawFirst.Now = 1630;
                    rawFirst.Timer();
                    True(!rawFirst.Machine.AuxReleasePending);
                    True(rawFirst.Machine.PanelVisible);
                    Equal(0, rawFirst.Count(RadialEffectKind.ClosePanel));
                    True(!rawFirst.Machine.RightSequenceActive);
                    rawFirst.Now = 1600 + delta;
                    True(rawFirst.Up());
                    True(rawFirst.Machine.PanelVisible);
                    Equal(0, rawFirst.Count(RadialEffectKind.ClosePanel));
                }
            }
        });

        checks.Run("轮盘输入：Raw 先到的短按、拖动与提前点选按时间差正常回放/执行，仅执行一次", () =>
        {
            // 短按：Raw Up 先到 1ms 后 Hook Up，仍立即回放 Down+Up。
            var shortClick = new Harness();
            shortClick.Now = 1000;
            True(shortClick.Down());
            shortClick.Raw(true, true);
            shortClick.Now = 1100;
            shortClick.Raw(true, false);
            shortClick.Now = 1101;
            True(shortClick.Up());
            Equal(1, shortClick.Replays.Count);
            Equal(RadialReplayKind.RightDownUp, shortClick.Replays[0]);
            Equal(0, shortClick.Count(RadialEffectKind.ClosePanel));
            True(!shortClick.Machine.AuxReleasePending);

            // 短按：Raw Up 后 30ms 仍无 Hook Up 才确认漏收；Down 未交付，不补点，迟到 Hook Up 吞掉。
            var shortLost = new Harness();
            shortLost.Now = 1000;
            True(shortLost.Down());
            shortLost.Raw(true, true);
            shortLost.Now = 1100;
            shortLost.Raw(true, false);
            shortLost.Now = 1130;
            shortLost.Timer();
            Equal(0, shortLost.Replays.Count);
            Equal(0, shortLost.Effects.Count);
            True(!shortLost.Machine.RightSequenceActive);
            shortLost.Now = 1140;
            True(shortLost.Up());
            Equal(0, shortLost.Replays.Count);

            // 拖动：Raw Up 先到 1ms 后 Hook Up，补发 Down 后真实 Up 放行（下游 1/1）。
            var drag = new Harness();
            drag.Now = 1000;
            True(drag.Down());
            drag.Raw(true, true);
            drag.Now = 1020;
            drag.Move(130, 100);
            Equal(1, drag.Replays.Count);
            Equal(RadialReplayKind.RightDownOnly, drag.Replays[0]);
            drag.Now = 1600;
            drag.Raw(true, false);
            drag.Now = 1601;
            True(!drag.Up());
            Equal(0, drag.Count(RadialEffectKind.ClosePanel));
            True(!drag.Machine.RightSequenceActive);

            // 提前点选：等待释放期间 Raw 先到 1ms 后 Hook Up，仅执行一次；重复通知/迟到 Up/过期选择不再执行。
            var early = new Harness();
            early.Now = 1000;
            True(early.Down());
            early.Raw(true, true);
            early.Now = 1500;
            early.Timer();
            var seq = ShowSequence(early);
            early.Now = 1520;
            early.Select(seq, "search");
            Equal(0, early.Count(RadialEffectKind.ExecuteAction));
            early.Now = 1600;
            early.Raw(true, false);
            early.Now = 1601;
            True(early.Up());
            Equal(1, early.Count(RadialEffectKind.ExecuteAction));
            Equal(0, early.Count(RadialEffectKind.CancelPending));
            early.Now = 1602;
            early.Raw(true, false);
            early.Now = 1610;
            True(!early.Up());
            early.Now = 1620;
            early.Select(seq, "search");
            Equal(1, early.Count(RadialEffectKind.ExecuteAction));

            // 提前点选但 Hook Up 漏收：确认漏收后取消待执行，不猜测执行。
            var earlyLost = new Harness();
            earlyLost.Now = 1000;
            True(earlyLost.Down());
            earlyLost.Raw(true, true);
            earlyLost.Now = 1500;
            earlyLost.Timer();
            var lostSeq = ShowSequence(earlyLost);
            earlyLost.Now = 1520;
            earlyLost.Select(lostSeq, "search");
            earlyLost.Now = 1600;
            earlyLost.Raw(true, false);
            earlyLost.Now = 1630;
            earlyLost.Timer();
            Equal(0, earlyLost.Count(RadialEffectKind.ExecuteAction));
            Equal(1, earlyLost.Count(RadialEffectKind.CancelPending));
            True(!earlyLost.Machine.IsPanelSessionActive(lostSeq));
            earlyLost.Now = 1631;
            True(earlyLost.Up());
            Equal(0, earlyLost.Count(RadialEffectKind.ExecuteAction));
        });

        checks.Run("轮盘输入：待复核期间暂停候选转长按，Hook Up 按事件时间判定长按或短按", () =>
        {
            // Raw Up 在阈值前 1ms 到达，计时器 1500 不转长按；Hook Up 在 1501 到达按事件时间算长按。
            var late = new Harness();
            late.Now = 1000;
            True(late.Down());
            late.Raw(true, true);
            late.Now = 1499;
            late.Raw(true, false);
            late.Now = 1500;
            late.Timer();
            Equal(0, late.Count(RadialEffectKind.ShowPanel));
            True(late.Machine.AuxReleasePending);
            late.Now = 1501;
            True(late.Up());
            Equal(1, late.Count(RadialEffectKind.ShowPanel));
            Equal(1L, ShowSequence(late));
            Equal(0, late.Count(RadialEffectKind.ClosePanel));

            // 同场景但 Hook Up 在确认截止前 1ms（1528）到达，仍按事件时间算长按。
            var lateBeforeDeadline = new Harness();
            lateBeforeDeadline.Now = 1000;
            True(lateBeforeDeadline.Down());
            lateBeforeDeadline.Raw(true, true);
            lateBeforeDeadline.Now = 1499;
            lateBeforeDeadline.Raw(true, false);
            lateBeforeDeadline.Now = 1500;
            lateBeforeDeadline.Timer();
            Equal(0, lateBeforeDeadline.Count(RadialEffectKind.ShowPanel));
            lateBeforeDeadline.Now = 1528;
            lateBeforeDeadline.Timer();
            Equal(0, lateBeforeDeadline.Count(RadialEffectKind.ShowPanel));
            True(lateBeforeDeadline.Up());
            Equal(1, lateBeforeDeadline.Count(RadialEffectKind.ShowPanel));

            // 短按后迟到计时器不得再次弹出；Raw 待复核取消后迟到计时器无副作用。
            var shortLateTimer = new Harness();
            shortLateTimer.Now = 1000;
            True(shortLateTimer.Down());
            shortLateTimer.Raw(true, true);
            shortLateTimer.Now = 1100;
            shortLateTimer.Raw(true, false);
            shortLateTimer.Now = 1101;
            True(shortLateTimer.Up());
            Equal(1, shortLateTimer.Replays.Count);
            shortLateTimer.Now = 1505;
            shortLateTimer.Timer();
            Equal(0, shortLateTimer.Count(RadialEffectKind.ShowPanel));
        });

        checks.Run("轮盘输入：重复 Raw 通知不延长截止，丢失 Hook Up 按阶段降级，迟到 Hook Up 与下一次 Down 正确处理", () =>
        {
            // 重复 Raw Up 不延长截止：首次 1600，截止仍为 1630。
            var repeat = new Harness();
            repeat.Now = 1000;
            True(repeat.Down());
            repeat.Raw(true, true);
            repeat.Now = 1500;
            repeat.Timer();
            Equal(1L, ShowSequence(repeat));
            repeat.Now = 1600;
            repeat.Raw(true, false);
            repeat.Now = 1615;
            repeat.Raw(true, false);
            repeat.Now = 1629;
            repeat.Timer();
            True(repeat.Machine.AuxReleasePending);
            repeat.Now = 1630;
            repeat.Timer();
            True(!repeat.Machine.AuxReleasePending);
            True(!repeat.Machine.RightSequenceActive);

            // 候选丢失 Hook Up：确认漏收后不显示面板、不补点；迟到 Hook Up 吞掉一次；下一次 Down 正常。
            var candidateLost = new Harness();
            candidateLost.Now = 1000;
            True(candidateLost.Down());
            candidateLost.Raw(true, true);
            candidateLost.Now = 1600;
            candidateLost.Raw(true, false);
            candidateLost.Now = 1630;
            candidateLost.Timer();
            Equal(0, candidateLost.Count(RadialEffectKind.ShowPanel));
            Equal(0, candidateLost.Replays.Count);
            True(!candidateLost.Machine.RightSequenceActive);
            candidateLost.Now = 1650;
            True(candidateLost.Up()); // 迟到 Hook Up 吞掉
            candidateLost.Now = 1700;
            True(candidateLost.Down()); // 下一轮正常
            candidateLost.Now = 2200;
            candidateLost.Timer();
            Equal(2L, ShowSequence(candidateLost));

            // Held 面板可见时丢失 Hook Up：面板保留，下一次 Down 在外部取消面板且 Up 不再被吞。
            var heldLost = new Harness();
            heldLost.Probe.PanelHitTest = (x, _) => x >= 1000;
            heldLost.Now = 1000;
            True(heldLost.Down());
            heldLost.Raw(true, true);
            heldLost.Now = 1500;
            heldLost.Timer();
            Equal(1L, ShowSequence(heldLost));
            heldLost.Now = 1600;
            heldLost.Raw(true, false);
            heldLost.Now = 1630;
            heldLost.Timer();
            True(heldLost.Machine.PanelVisible);
            Equal(0, heldLost.Count(RadialEffectKind.ClosePanel));
            True(!heldLost.Machine.RightSequenceActive);
            heldLost.Now = 1700;
            True(!heldLost.Down(10, 10)); // 外部右键取消面板并原生放行
            Equal(1, heldLost.Count(RadialEffectKind.ClosePanel));
            heldLost.Now = 1750;
            True(!heldLost.Up(10, 10)); // 旧序列配对已结束，不得吞掉 Up

            // 待复核尚未确认就出现新 Down：按阶段结束旧序列并确认释放后按新按下处理。
            var newDown = new Harness();
            newDown.Now = 1000;
            True(newDown.Down());
            newDown.Raw(true, true);
            newDown.Now = 1500;
            newDown.Timer();
            Equal(1L, ShowSequence(newDown));
            newDown.Now = 1600;
            newDown.Raw(true, false);
            newDown.Now = 1610;
            True(!newDown.Down()); // 面板仍可见，外部右键取消并放行
            Equal(1, newDown.Count(RadialEffectKind.ClosePanel));
            newDown.Now = 1650;
            True(!newDown.Up());
            True(!newDown.Machine.RightSequenceActive);
        });

        checks.Run("轮盘输入：Delivered 丢失 Hook Up 时单独检查下游捕获，不盲发 Up", () =>
        {
            var clean = new Harness();
            clean.Now = 1000;
            True(clean.Down());
            clean.Raw(true, true);
            clean.Now = 1020;
            clean.Move(130, 100);
            Equal(RadialReplayKind.RightDownOnly, clean.Replays[0]);
            clean.Probe.MouseCapture = false;
            clean.Now = 1600;
            clean.Raw(true, false);
            clean.Now = 1630;
            clean.Timer();
            Equal(0, clean.Count(RadialEffectKind.StopRightTakeover));
            True(!clean.Machine.RightTakeoverPaused);
            True(!clean.Machine.RightSequenceActive);
            clean.Now = 1640;
            True(!clean.Up()); // Delivered 必须放行真实 Up

            var captured = new Harness();
            captured.Now = 1000;
            True(captured.Down());
            captured.Raw(true, true);
            captured.Now = 1020;
            captured.Move(130, 100);
            captured.Probe.MouseCapture = true;
            captured.Now = 1600;
            captured.Raw(true, false);
            captured.Now = 1630;
            captured.Timer();
            Equal(1, captured.Count(RadialEffectKind.StopRightTakeover));
            True(captured.Machine.RightTakeoverPaused);
            Equal(1, captured.Replays.Count);
            captured.Now = 1640;
            True(!captured.Up()); // 真实 Up 仍放行，让下游自行释放捕获
        });

        checks.Run("轮盘输入：跨序列迟到 Raw Up 不串到下一轮，同轮辅助 Down 可确认有效", () =>
        {
            // 上一轮 Hook Up 正常释放后快速开始新序列，迟到的旧 Raw Up 必须被忽略。
            var stale = new Harness();
            stale.Probe.PanelHitTest = (x, _) => x >= 1000;
            stale.Now = 1000;
            True(stale.Down());
            stale.Now = 1500;
            True(stale.Up()); // Hook Up 先到，面板保留
            True(stale.Key(0x1B, true)); // Esc 关闭面板
            Equal(1, stale.Count(RadialEffectKind.ClosePanel));
            stale.Now = 1505;
            True(stale.Down()); // 新序列（紧邻上一轮释放）
            stale.Now = 1510;
            stale.Raw(true, false); // 上一轮释放的迟到 Raw Up（距 Hook Up 10ms）
            True(!stale.Machine.AuxReleasePending, "跨序列迟到 Raw Up 不得登记到新序列");
            stale.Now = 2005;
            stale.Timer();
            Equal(2L, ShowSequence(stale));
            Equal(1, stale.Count(RadialEffectKind.ClosePanel));
            stale.Now = 2010;
            True(stale.Up());
            Equal(1, stale.Count(RadialEffectKind.ClosePanel));

            // 同轮辅助 Down 已匹配当前序列时，即使紧邻上一轮释放时间也视为有效通知。
            var sameRound = new Harness();
            sameRound.Probe.PanelHitTest = (x, _) => x >= 1000;
            sameRound.Now = 1000;
            True(sameRound.Down());
            sameRound.Now = 1500;
            True(sameRound.Up());
            True(sameRound.Key(0x1B, true));
            sameRound.Now = 1505;
            True(sameRound.Down());
            sameRound.Raw(true, true); // 新序列辅助 Down 先登记
            sameRound.Now = 1510;
            sameRound.Raw(true, false);
            True(sameRound.Machine.AuxReleasePending, "同轮辅助 Down 匹配时应登记待复核");
            sameRound.Now = 1511;
            True(sameRound.Up()); // Hook Up 1ms 后到达正常短按释放
            True(!sameRound.Machine.AuxReleasePending);
            Equal(1, sameRound.Replays.Count);
            Equal(RadialReplayKind.RightDownUp, sameRound.Replays[0]);
            sameRound.Now = 1600;
            sameRound.Timer();
            Equal(1, sameRound.Count(RadialEffectKind.ShowPanel));

            // 辅助 Down 早于钩子 Down 到达时，也应在时间窗口内关联到本轮序列。
            var rawDownFirst = new Harness();
            rawDownFirst.Now = 1000;
            rawDownFirst.Raw(true, true);
            rawDownFirst.Now = 1002;
            True(rawDownFirst.Down());
            rawDownFirst.Now = 1502;
            rawDownFirst.Timer();
            Equal(1L, ShowSequence(rawDownFirst));
            rawDownFirst.Now = 1600;
            rawDownFirst.Raw(true, false);
            True(rawDownFirst.Machine.AuxReleasePending);
            rawDownFirst.Now = 1601;
            True(rawDownFirst.Up());
            True(rawDownFirst.Machine.PanelVisible);
            Equal(0, rawDownFirst.Count(RadialEffectKind.ClosePanel));
        });

        checks.Run("轮盘输入：正常长按松手 2 秒后仍可点选，重复 Up/Select 不重复执行", () =>
        {
            var h = new Harness();
            h.Now = 1000;
            True(h.Down());
            h.Raw(true, true);
            h.Now = 1500;
            h.Timer();
            var seq = ShowSequence(h);
            h.Now = 1600;
            True(h.Up());
            True(h.Machine.PanelVisible);
            h.Now = 3700; // 松手后 2.1 秒，面板仍有效
            h.Timer();
            True(h.Machine.PanelVisible);
            True(h.Machine.IsPanelSessionActive(seq));
            h.Select(seq, "notes");
            Equal(1, h.Count(RadialEffectKind.ExecuteAction));
            Equal(0, h.Count(RadialEffectKind.CancelPending));
            h.Now = 3710;
            True(!h.Up());
            h.Select(seq, "notes");
            Equal(1, h.Count(RadialEffectKind.ExecuteAction));
        });

        checks.Run("轮盘输入：Ctrl 模式右键取消 Ctrl 候选并清双击候选，先按右键再按 Ctrl 不误触", () =>
        {
            // Ctrl 模式：按住 Ctrl 时按右键，先取消 Ctrl 候选并清双击候选，再原生放行。
            var ctrlMode = new Harness(key: RadialMenuItems.ControlBoth);
            ctrlMode.Session.SetSearchDoubleCtrl(true);
            ctrlMode.Now = 1000;
            ctrlMode.Key(0xa2, true);
            ctrlMode.Now = 1100;
            True(!ctrlMode.Down());
            ctrlMode.Now = 1150;
            True(!ctrlMode.Up());
            ctrlMode.Now = 1500;
            ctrlMode.Timer();
            Equal(0, ctrlMode.Count(RadialEffectKind.ShowPanel));
            Equal(0, ctrlMode.Replays.Count);
            ctrlMode.Key(0xa2, false);

            // 单击 Ctrl 待双击后按右键：右键清双击候选，随后一次 Ctrl 单击不得触发搜索。
            var doublePending = new Harness(key: RadialMenuItems.ControlBoth);
            doublePending.Session.SetSearchDoubleCtrl(true);
            doublePending.Now = 1000;
            doublePending.Key(0xa2, true);
            doublePending.Now = 1020;
            doublePending.Key(0xa2, false);
            doublePending.Now = 1060;
            True(!doublePending.Down());
            doublePending.Now = 1070;
            True(!doublePending.Up());
            doublePending.Now = 1100;
            doublePending.Key(0xa2, true);
            doublePending.Now = 1120;
            doublePending.Key(0xa2, false);
            Equal(0, doublePending.Count(RadialEffectKind.ToggleSearch));
            doublePending.Now = 1200;
            doublePending.Key(0xa2, true);
            doublePending.Now = 1220;
            doublePending.Key(0xa2, false);
            Equal(1, doublePending.Count(RadialEffectKind.ToggleSearch));

            // RightMouse 模式：先按右键再按 Ctrl，右键候选交还且不启动 Ctrl 候选。
            var rightThenCtrl = new Harness();
            rightThenCtrl.Now = 1000;
            True(rightThenCtrl.Down());
            rightThenCtrl.Now = 1100;
            True(!rightThenCtrl.Key(0xa2, true));
            Equal(1, rightThenCtrl.Replays.Count);
            Equal(RadialReplayKind.RightDownOnly, rightThenCtrl.Replays[0]);
            rightThenCtrl.Probe.ModifiersDown = true;
            rightThenCtrl.Now = 1500;
            rightThenCtrl.Timer();
            Equal(0, rightThenCtrl.Count(RadialEffectKind.ShowPanel));
            rightThenCtrl.Now = 1600;
            True(!rightThenCtrl.Up());
            rightThenCtrl.Probe.ModifiersDown = false;
            rightThenCtrl.Key(0xa2, false);

            // Ctrl 模式：Ctrl 候选尚未到时时按右键，立即取消候选且后续计时不弹出。
            var ctrlModeCancel = new Harness(key: RadialMenuItems.ControlLeft);
            ctrlModeCancel.Now = 1000;
            ctrlModeCancel.Key(0xa2, true);
            ctrlModeCancel.Now = 1300;
            True(!ctrlModeCancel.Down());
            ctrlModeCancel.Now = 1310;
            True(!ctrlModeCancel.Up());
            ctrlModeCancel.Now = 1600;
            ctrlModeCancel.Timer();
            Equal(0, ctrlModeCancel.Count(RadialEffectKind.ShowPanel));
            Equal(0, ctrlModeCancel.Replays.Count);
            ctrlModeCancel.Key(0xa2, false);

            // Ctrl 模式：先按右键再按 Ctrl，右键保持按住时 Ctrl 长按不得启动。
            var ctrlModeRightFirst = new Harness(key: RadialMenuItems.ControlBoth);
            ctrlModeRightFirst.Probe.RightMouseDown = true;
            ctrlModeRightFirst.Now = 1000;
            True(!ctrlModeRightFirst.Down());
            ctrlModeRightFirst.Now = 1100;
            ctrlModeRightFirst.Key(0xa2, true);
            ctrlModeRightFirst.Now = 1600;
            ctrlModeRightFirst.Timer();
            Equal(0, ctrlModeRightFirst.Count(RadialEffectKind.ShowPanel));
            ctrlModeRightFirst.Now = 1650;
            True(!ctrlModeRightFirst.Up());
            ctrlModeRightFirst.Probe.RightMouseDown = false;
            ctrlModeRightFirst.Key(0xa2, false);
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
            True(right.Up()); // 长按后正常松手，面板保留
            Equal(0, right.Count(RadialEffectKind.ClosePanel));
            right.Now = 1650;
            True(!right.Down(10, 10)); // 面板可见时外部右键取消并原生放行
            Equal(1, right.Count(RadialEffectKind.ClosePanel));
            right.Now = 1700;
            True(!right.Up());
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

        checks.Run("轮盘输入：普通应用 24px 智能容差，缓慢移动 3/5/8/10/15/20/23/24px 保持候选且不重置计时", () =>
        {
            foreach (var distance in new[] { 3, 5, 8, 10, 15, 20, 23, 24 })
            {
                var h = new Harness();
                h.Now = 1000;
                True(h.Down());
                for (var step = 1; step <= distance; step++)
                {
                    h.Now += 15;
                    h.Move(100 + step, 100);
                    Equal(0, h.Replays.Count);
                    Equal(0, h.Count(RadialEffectKind.ShowPanel));
                    True(h.Machine.RightSequenceActive, $"缓慢移动 {step}px 应保持候选");
                }
                // 移动不重置长按起始时间：仍在按下时刻 +500ms 弹出轮盘。
                h.Now = 1500;
                h.Timer();
                Equal(1, h.Count(RadialEffectKind.ShowPanel));
                True(h.Machine.PanelVisible);
                True(h.Machine.MaxMoveDistance >= distance - 0.001);
                True(h.Machine.MoveDecision == "keep");
            }

            // 24px 保持候选，超过 24px 直接交还拖动。
            var over = new Harness();
            over.Now = 1000;
            True(over.Down());
            for (var step = 1; step <= 24; step++)
            {
                over.Now += 15;
                over.Move(100 + step, 100);
            }
            Equal(0, over.Replays.Count);
            True(over.Machine.RightSequenceActive);
            over.Now += 15;
            over.Move(125, 100);
            Equal(1, over.Replays.Count);
            Equal(RadialReplayKind.RightDownOnly, over.Replays[0]);
            True(over.Machine.MoveDecision == "exceeded");
            True(!over.Up());
        });

        checks.Run("轮盘输入：快速定向移动提前交还，单次跳变需 3 个采样点，回摆与观察窗口衰减保持候选", () =>
        {
            // 快速定向：5px/10ms，第二个采样点满足速度、方向与采样点数要求。
            var fast = new Harness();
            fast.Now = 1000;
            True(fast.Down());
            fast.Now = 1010;
            fast.Move(105, 100);
            Equal(0, fast.Replays.Count);
            fast.Now = 1020;
            fast.Move(110, 100);
            Equal(1, fast.Replays.Count);
            Equal(RadialReplayKind.RightDownOnly, fast.Replays[0]);
            True(fast.Machine.MoveDecision == "drag-intent");
            True(!fast.Up());

            // 单次跳变 20px 仅 2 个采样点：先保持候选，第三个采样点才判定拖动。
            var jump = new Harness();
            jump.Now = 1000;
            True(jump.Down());
            jump.Now = 1010;
            jump.Move(120, 100);
            Equal(0, jump.Replays.Count);
            True(jump.Machine.RightSequenceActive);
            jump.Now = 1020;
            jump.Move(121, 100);
            Equal(1, jump.Replays.Count);

            // 8～24px 快速小幅回摆：方向一致性不足，保持候选且不重置计时。
            var zigzag = new Harness();
            zigzag.Now = 1000;
            True(zigzag.Down());
            for (var i = 0; i < 6; i++)
            {
                zigzag.Now += 10;
                zigzag.Move(110, 100);
                zigzag.Now += 10;
                zigzag.Move(102, 100);
            }
            Equal(0, zigzag.Replays.Count);
            True(zigzag.Machine.RightSequenceActive);
            zigzag.Now = 1500;
            zigzag.Timer();
            Equal(1, zigzag.Count(RadialEffectKind.ShowPanel));

            // 超过 100ms 观察窗口后，旧的高速采样不再参与拖动意图判定。
            var decay = new Harness();
            decay.Now = 1000;
            True(decay.Down());
            decay.Now = 1010;
            decay.Move(106, 100);
            decay.Now = 1020;
            decay.Move(107, 100);
            decay.Now = 1200;
            decay.Move(110, 100);
            Equal(0, decay.Replays.Count);
            True(decay.Machine.RightSequenceActive);
            decay.Now = 1210;
            decay.Move(115, 100);
            decay.Now = 1220;
            decay.Move(120, 100);
            Equal(1, decay.Replays.Count);
        });

        checks.Run("轮盘输入：桌面/资源管理器/浏览器/QBox 桌面整理沿用原有容差，策略按下时固定", () =>
        {
            foreach (var category in new[]
                     {
                         RadialTargetCategory.Desktop, RadialTargetCategory.Explorer,
                         RadialTargetCategory.Browser, RadialTargetCategory.QBoxDesktopOrganization
                     })
            {
                var h = new Harness(category: category);
                h.Now = 1000;
                True(h.Down());
                h.Now = 1050;
                h.Move(103, 100); // 默认系统拖动阈值 4：容差 3px 内保持
                Equal(0, h.Replays.Count);
                h.Now = 1100;
                h.Move(104, 100); // 超过 3px 沿用原有逻辑立即交还
                Equal(1, h.Replays.Count);
                Equal(RadialReplayKind.RightDownOnly, h.Replays[0]);
                True(h.Machine.MoveDecision == "legacy-drag");
                True(!h.Up());
            }

            // 普通应用按下后中途切换场景不改变本轮 24px 策略。
            var fixedNormal = new Harness(category: RadialTargetCategory.Normal);
            fixedNormal.Now = 1000;
            True(fixedNormal.Down());
            fixedNormal.Probe.Category = RadialTargetCategory.Desktop;
            fixedNormal.Now = 1050;
            fixedNormal.Move(110, 100);
            Equal(0, fixedNormal.Replays.Count);
            True(fixedNormal.Machine.RightSequenceActive);
            True(fixedNormal.Machine.ScenarioName == "Normal");

            // 特殊场景按下后中途切回普通应用，仍沿用按下时确定的原有容差。
            var fixedSpecial = new Harness(category: RadialTargetCategory.Explorer);
            fixedSpecial.Now = 1000;
            True(fixedSpecial.Down());
            fixedSpecial.Probe.Category = RadialTargetCategory.Normal;
            fixedSpecial.Now = 1050;
            fixedSpecial.Move(104, 100);
            Equal(1, fixedSpecial.Replays.Count);
            True(fixedSpecial.Machine.ScenarioName == "Explorer");
        });

        checks.Run("轮盘输入：Ctrl 三模式 × 两侧 × 五档时长 × 两种键码共 60 组侧别与时长组合", () =>
        {
            var modes = new (string Mode, bool AllowLeft, bool AllowRight)[]
            {
                (RadialMenuItems.ControlBoth, true, true),
                (RadialMenuItems.ControlLeft, true, false),
                (RadialMenuItems.ControlRight, false, true)
            };
            var cases = 0;
            foreach (var (mode, allowLeft, allowRight) in modes)
            foreach (var hold in RadialMenuItems.HoldMillisecondsChoices)
            foreach (var sideLeft in new[] { true, false })
            foreach (var generic in new[] { false, true })
            {
                var h = new Harness(key: mode, hold: hold);
                h.Now = 1000;
                uint vk = generic ? 0x11u : sideLeft ? 0xa2u : 0xa3u;
                var extended = generic && !sideLeft;
                h.Key(vk, true, extended);
                h.Now = 1000 + hold - 1;
                h.Timer();
                Equal(0, h.Count(RadialEffectKind.ShowPanel));
                h.Now = 1000 + hold;
                h.Timer();
                var expected = sideLeft ? allowLeft : allowRight;
                Equal(expected ? 1 : 0, h.Count(RadialEffectKind.ShowPanel));
                if (expected)
                {
                    var source = sideLeft ? RadialTriggerSource.ControlLeft : RadialTriggerSource.ControlRight;
                    Equal(source, h.Last(RadialEffectKind.ShowPanel)!.Value.Source);
                }
                h.Key(vk, false, extended);
                cases++;
            }
            Equal(60, cases);
        });

        checks.Run("轮盘输入：Ctrl 三种模式各连续唤起 5 次并执行/取消", () =>
        {
            foreach (var (mode, vk) in new[]
                     {
                         (RadialMenuItems.ControlBoth, 0xa2u),
                         (RadialMenuItems.ControlLeft, 0xa2u),
                         (RadialMenuItems.ControlRight, 0xa3u)
                     })
            {
                var h = new Harness(key: mode);
                h.Now = 1000;
                for (var i = 0; i < 5; i++)
                {
                    var downAt = h.Now;
                    h.Key(vk, true);
                    h.Now = downAt + 500;
                    h.Timer();
                    var show = h.Last(RadialEffectKind.ShowPanel);
                    True(show.HasValue, $"{mode} 第 {i + 1} 次未唤起");
                    var seq = show!.Value.SequenceId;
                    h.Now += 50;
                    if (i % 2 == 0)
                    {
                        var before = h.Count(RadialEffectKind.ExecuteAction);
                        h.Select(seq, "notes");
                        Equal(before, h.Count(RadialEffectKind.ExecuteAction));
                        h.Now += 1999;
                        h.Key(vk, false);
                        Equal(before + 1, h.Count(RadialEffectKind.ExecuteAction));
                    }
                    else
                    {
                        h.Key(vk, false);
                        h.Now += 10;
                        True(h.Key(0x1B, true));
                        h.Key(0x1B, false);
                    }
                    h.Now += 50;
                }
                Equal(5, h.Count(RadialEffectKind.ShowPanel));
                Equal(3, h.Count(RadialEffectKind.ExecuteAction));
            }
        });

        checks.Run("轮盘输入：Ctrl 模式空闲释放鼠标钩子，仅候选/面板/预览/配对期间需要监听", () =>
        {
            var ctrl = new Harness(key: RadialMenuItems.ControlBoth);
            True(!ctrl.Machine.NeedsMouseHook);
            True(ctrl.Machine.NeedsKeyboardHook);
            ctrl.Now = 1000;
            ctrl.Key(0xa2, true);
            True(ctrl.Machine.NeedsMouseHook);
            ctrl.Now = 1500;
            ctrl.Timer();
            True(ctrl.Machine.NeedsMouseHook);
            ctrl.Key(0xa2, false);
            ctrl.Now = 1600;
            True(ctrl.Key(0x1B, true));
            True(!ctrl.Machine.NeedsMouseHook);
            True(ctrl.Machine.NeedsKeyboardHook);

            var right = new Harness(key: RadialMenuItems.ControlRightMouse);
            True(right.Machine.NeedsMouseHook);
            right.Now = 1000;
            True(right.Down());
            True(right.Machine.NeedsMouseHook);
            right.Now = 1100;
            True(right.Up());
            True(right.Machine.NeedsMouseHook);

            var preview = new Harness(key: RadialMenuItems.ControlBoth);
            preview.Session.SetPreviewVisible(true, 100);
            True(preview.Machine.NeedsMouseHook);
            preview.Session.SetPreviewVisible(false, 0);
            True(!preview.Machine.NeedsMouseHook);
        });

        checks.Run("轮盘输入：鼠标钩子故障时右键模式暂停接管，Ctrl 模式仅取消当前候选不误报", () =>
        {
            var right = new Harness();
            right.Now = 1000;
            True(right.Down());
            right.Now = 1500;
            right.Timer();
            var seq = ShowSequence(right);
            right.Session.HandleMouseHookFault("鼠标钩子安装失败");
            True(right.Machine.RightTakeoverPaused);
            Equal(1, right.Count(RadialEffectKind.StopRightTakeover));
            True(!right.Machine.IsPanelSessionActive(seq));

            var ctrl = new Harness(key: RadialMenuItems.ControlBoth);
            ctrl.Now = 1000;
            ctrl.Key(0xa2, true);
            ctrl.Session.HandleMouseHookFault("鼠标钩子安装失败");
            True(!ctrl.Machine.RightTakeoverPaused);
            Equal(0, ctrl.Count(RadialEffectKind.StopRightTakeover));
            ctrl.Now = 1500;
            ctrl.Timer();
            Equal(0, ctrl.Count(RadialEffectKind.ShowPanel));
            True(!ctrl.Machine.NeedsMouseHook);
        });

        checks.Run("轮盘输入：300 轮混合操作（不同设备）无卡死、错投、重复执行或状态残留，P99 低于 2 毫秒", () =>
        {
            var h = new Harness();
            var samples = new List<double>(4096);
            void Measure(Action action)
            {
                var start = Stopwatch.GetTimestamp();
                action();
                samples.Add((Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency);
            }

            h.Now = 10_000;
            h.Raw(true, false); // 启用辅助通道
            for (var round = 0; round < 300; round++)
            {
                var device = (nint)(round % 2 + 1);
                switch (round % 4)
                {
                    case 0:
                        Measure(() => True(h.Down()));
                        Measure(() => h.Raw(true, true, device));
                        h.Now += 100;
                        Measure(() => h.Raw(true, false, device));
                        h.Now += 1;
                        Measure(() => True(h.Up()));
                        h.Now += 99;
                        break;
                    case 1:
                        Measure(() => True(h.Down()));
                        Measure(() => h.Raw(true, true, device));
                        h.Now += 500;
                        Measure(h.Timer);
                        var seq = ShowSequence(h);
                        h.Now += 50;
                        Measure(() => h.Select(seq, "notes"));
                        h.Now += 1998;
                        Measure(() => h.Raw(true, false, device));
                        h.Now += 1;
                        Measure(() => True(h.Up()));
                        h.Now += 21;
                        break;
                    case 2:
                        Measure(() => True(h.Down()));
                        Measure(() => h.Raw(true, true, device));
                        h.Now += 50;
                        Measure(() => h.Move(130, 100));
                        h.Now += 30;
                        Measure(() => h.Raw(true, false, device));
                        h.Now += 1;
                        Measure(() => True(!h.Up()));
                        h.Now += 19;
                        break;
                    default:
                        Measure(() => True(h.Down()));
                        Measure(() => h.Raw(true, true, device));
                        h.Now += 100;
                        Measure(() => True(!h.Key(0x43, true)));
                        h.Now += 10;
                        Measure(() => True(!h.Key(0x43, false)));
                        h.Now += 9;
                        Measure(() => h.Raw(true, false, device));
                        h.Now += 1;
                        Measure(() => True(!h.Up()));
                        h.Now += 10;
                        break;
                }
            }

            Equal(225, h.Replays.Count);
            Equal(75, h.Count(RadialEffectKind.ShowPanel));
            Equal(75, h.Count(RadialEffectKind.ExecuteAction));
            Equal(0, h.Count(RadialEffectKind.StopRightTakeover));
            Equal(0, h.Count(RadialEffectKind.CancelPending));
            True(!h.Machine.RightSequenceActive);
            True(!h.Machine.PanelVisible);
            True(!h.Machine.RightTakeoverPaused);
            samples.Sort();
            var p99 = samples[(int)Math.Floor((samples.Count - 1) * 0.99)];
            True(p99 < 2.0, $"P99 处理耗时过高：{p99:F3} ms");
        });

        checks.Run("轮盘输入：300 轮跨轮次迟到释放、不同设备与丢失释放边界回归", () =>
        {
            // 100 轮跨轮次迟到释放：上一轮 Raw Up 在下一轮按下后迟到，不得影响新轮。
            var stale = new Harness();
            stale.Now = 10_000;
            for (var i = 0; i < 100; i++)
            {
                True(stale.Down());
                stale.Raw(true, true, 1);
                stale.Now += 500;
                stale.Timer();
                True(stale.Up());
                True(stale.Key(0x1B, true));
                stale.Key(0x1B, false);
                stale.Now += 1;
                True(stale.Down());
                stale.Raw(true, true, 1);
                stale.Now += 1;
                stale.Raw(true, false, 1);
                stale.Now += 1;
                True(stale.Up());
                stale.Now += 20;
            }
            Equal(0, stale.Count(RadialEffectKind.StopRightTakeover));
            Equal(0, stale.Count(RadialEffectKind.CancelPending));
            True(!stale.Machine.RightSequenceActive);
            True(!stale.Machine.RightTakeoverPaused);

            // 100 轮不同设备：设备 2 的孤立释放不得结束设备 1 的候选。
            var devices = new Harness();
            devices.Now = 10_000;
            for (var i = 0; i < 100; i++)
            {
                True(devices.Down());
                devices.Raw(true, true, 1);
                devices.Now += 10;
                devices.Raw(true, false, 2);
                True(!devices.Machine.AuxReleasePending);
                devices.Now += 490;
                devices.Timer();
                True(devices.Machine.PanelVisible);
                devices.Raw(true, false, 1);
                True(devices.Machine.AuxReleasePending);
                devices.Now += 1;
                True(devices.Up());
                True(devices.Machine.PanelVisible);
                True(devices.Key(0x1B, true));
                devices.Key(0x1B, false);
                devices.Now += 20;
            }
            Equal(0, devices.Count(RadialEffectKind.StopRightTakeover));
            True(!devices.Machine.RightSequenceActive);

            // 100 轮丢失释放：Raw 确认后 30ms 无 Hook Up 按阶段降级，迟到 Hook Up 吞掉，下一轮正常。
            var lost = new Harness();
            lost.Now = 10_000;
            for (var i = 0; i < 100; i++)
            {
                True(lost.Down());
                lost.Raw(true, true, 1);
                lost.Now += 50;
                lost.Raw(true, false, 1);
                lost.Now += 30;
                lost.Timer();
                True(!lost.Machine.RightSequenceActive);
                lost.Now += 5;
                True(lost.Up()); // 迟到 Hook Up 吞掉一次
                True(lost.Down()); // 下一轮正常
                lost.Raw(true, true, 1);
                lost.Now += 500;
                lost.Timer();
                True(lost.Machine.PanelVisible);
                lost.Raw(true, false, 1);
                lost.Now += 1;
                True(lost.Up());
                True(lost.Key(0x1B, true));
                lost.Key(0x1B, false);
                lost.Now += 20;
            }
            Equal(0, lost.Count(RadialEffectKind.StopRightTakeover));
            True(!lost.Machine.RightSequenceActive);
        });

        checks.Run("轮盘输入：双触发模式 Ctrl 与右键分别长按均可唤起，双击 Ctrl 与短按回放保持", () =>
        {
            var h = new Harness(key: RadialMenuItems.ControlCtrlOrRightMouse);
            True(h.Machine.NeedsMouseHook);
            True(h.Machine.NeedsKeyboardHook);
            // 左 Ctrl 长按打开轮盘，松手保留面板，Esc 收起。
            h.Now = 1000;
            h.Key(0xa2, true);
            h.Now = 1500;
            h.Timer();
            var ctrlShow = h.Last(RadialEffectKind.ShowPanel);
            True(ctrlShow.HasValue, "双触发模式 Ctrl 未唤起轮盘");
            Equal(RadialTriggerSource.ControlLeft, ctrlShow!.Value.Source);
            h.Now = 1600;
            h.Key(0xa2, false);
            True(h.Machine.PanelVisible);
            True(h.Key(0x1B, true));
            h.Key(0x1B, false);
            True(!h.Machine.PanelVisible);
            True(h.Machine.NeedsMouseHook);

            // 右键长按同样打开轮盘，松手后点选立即执行。
            h.Now = 2000;
            True(h.Down());
            h.Now = 2500;
            h.Timer();
            var rightShow = h.Last(RadialEffectKind.ShowPanel);
            True(rightShow.HasValue, "双触发模式右键未唤起轮盘");
            Equal(RadialTriggerSource.RightMouse, rightShow!.Value.Source);
            h.Now = 2510;
            True(h.Up());
            True(h.Machine.PanelVisible);
            h.Select(rightShow.Value.SequenceId, "notes");
            Equal(1, h.Count(RadialEffectKind.ExecuteAction));

            // 右键短按仍立即回放完整点击。
            h.Now = 3000;
            True(h.Down());
            h.Now = 3100;
            True(h.Up());
            Equal(1, h.Replays.Count);
            Equal(RadialReplayKind.RightDownUp, h.Replays[0]);

            // 双击 Ctrl 搜索在双触发模式下保持不变。
            var search = new Harness(key: RadialMenuItems.ControlCtrlOrRightMouse);
            search.Session.SetSearchDoubleCtrl(true);
            search.Now = 1000;
            search.Key(0xa2, true);
            search.Now = 1020;
            search.Key(0xa2, false);
            search.Now = 1100;
            search.Key(0xa2, true);
            search.Now = 1120;
            search.Key(0xa2, false);
            Equal(1, search.Count(RadialEffectKind.ToggleSearch));
        });

        checks.Run("轮盘输入：双触发模式 Ctrl 与右键重叠按原生组合处理，不自动切换触发来源", () =>
        {
            // 先按住 Ctrl 再按右键：取消 Ctrl 候选，右键放行且不转为右键候选。
            var ctrlFirst = new Harness(key: RadialMenuItems.ControlCtrlOrRightMouse);
            ctrlFirst.Session.SetSearchDoubleCtrl(true);
            ctrlFirst.Now = 1000;
            ctrlFirst.Key(0xa2, true);
            ctrlFirst.Now = 1200;
            True(!ctrlFirst.Down());
            Equal(0, ctrlFirst.Replays.Count);
            True(!ctrlFirst.Machine.RightSequenceActive);
            ctrlFirst.Probe.RightMouseDown = true;
            ctrlFirst.Now = 1500;
            ctrlFirst.Timer();
            Equal(0, ctrlFirst.Count(RadialEffectKind.ShowPanel));
            ctrlFirst.Probe.RightMouseDown = false;
            ctrlFirst.Now = 1600;
            ctrlFirst.Key(0xa2, false);
            ctrlFirst.Now = 1700;
            ctrlFirst.Key(0xa2, true);
            ctrlFirst.Now = 1720;
            ctrlFirst.Key(0xa2, false);
            Equal(0, ctrlFirst.Count(RadialEffectKind.ToggleSearch));
            ctrlFirst.Now = 1800;
            ctrlFirst.Key(0xa2, true);
            ctrlFirst.Now = 1820;
            ctrlFirst.Key(0xa2, false);
            Equal(1, ctrlFirst.Count(RadialEffectKind.ToggleSearch));

            // 先按住右键再按 Ctrl：右键候选交还原生，不转为 Ctrl 候选。
            var rightFirst = new Harness(key: RadialMenuItems.ControlCtrlOrRightMouse);
            rightFirst.Now = 1000;
            True(rightFirst.Down());
            rightFirst.Now = 1200;
            True(!rightFirst.Key(0xa2, true));
            Equal(1, rightFirst.Replays.Count);
            Equal(RadialReplayKind.RightDownOnly, rightFirst.Replays[0]);
            rightFirst.Probe.RightMouseDown = true;
            rightFirst.Now = 1600;
            rightFirst.Timer();
            Equal(0, rightFirst.Count(RadialEffectKind.ShowPanel));
            rightFirst.Key(0xa2, false);
            rightFirst.Now = 1700;
            rightFirst.Probe.RightMouseDown = false;
            True(!rightFirst.Up());
            rightFirst.Now = 2000;
            rightFirst.Key(0xa2, true);
            rightFirst.Now = 2500;
            rightFirst.Timer();
            Equal(1, rightFirst.Count(RadialEffectKind.ShowPanel));
        });

        checks.Run("轮盘输入：双触发模式鼠标钩子异常仅暂停右键，Ctrl 长按保持可用", () =>
        {
            var rightPanel = new Harness(key: RadialMenuItems.ControlCtrlOrRightMouse);
            rightPanel.Now = 1000;
            True(rightPanel.Down());
            rightPanel.Now = 1500;
            rightPanel.Timer();
            var seq = ShowSequence(rightPanel);
            rightPanel.Session.HandleMouseHookFault("鼠标钩子安装失败");
            True(rightPanel.Machine.RightTakeoverPaused);
            Equal(1, rightPanel.Count(RadialEffectKind.StopRightTakeover));
            True(!rightPanel.Machine.IsPanelSessionActive(seq));
            True(!rightPanel.Machine.NeedsMouseHook);
            rightPanel.Now = 2000;
            True(!rightPanel.Down());
            True(!rightPanel.Up());
            rightPanel.Now = 3000;
            rightPanel.Key(0xa2, true);
            True(!rightPanel.Machine.NeedsMouseHook);
            rightPanel.Now = 3500;
            rightPanel.Timer();
            Equal(2, rightPanel.Count(RadialEffectKind.ShowPanel));
            True(rightPanel.Machine.PanelVisible);
            rightPanel.Session.HandleMouseHookFault("鼠标钩子安装失败");
            Equal(1, rightPanel.Count(RadialEffectKind.StopRightTakeover));

            var ctrlCandidate = new Harness(key: RadialMenuItems.ControlCtrlOrRightMouse);
            ctrlCandidate.Now = 1000;
            ctrlCandidate.Key(0xa2, true);
            ctrlCandidate.Session.HandleMouseHookFault("鼠标钩子安装失败");
            True(ctrlCandidate.Machine.RightTakeoverPaused);
            Equal(1, ctrlCandidate.Count(RadialEffectKind.StopRightTakeover));
            ctrlCandidate.Now = 1500;
            ctrlCandidate.Timer();
            Equal(0, ctrlCandidate.Count(RadialEffectKind.ShowPanel));
            True(!ctrlCandidate.Machine.NeedsMouseHook);
            ctrlCandidate.Key(0xa2, false);
            ctrlCandidate.Now = 2000;
            ctrlCandidate.Key(0xa2, true);
            ctrlCandidate.Now = 2500;
            ctrlCandidate.Timer();
            Equal(1, ctrlCandidate.Count(RadialEffectKind.ShowPanel));

            // 鼠标钩子不可用时通过轮询识别 Ctrl+鼠标组合，取消候选。
            var polled = new Harness(key: RadialMenuItems.ControlCtrlOrRightMouse);
            polled.Session.HandleMouseHookFault("鼠标钩子安装失败");
            polled.Now = 1000;
            polled.Key(0xa2, true);
            polled.Probe.RightMouseDown = true;
            polled.Now = 1050;
            polled.Timer();
            polled.Now = 1500;
            polled.Timer();
            Equal(0, polled.Count(RadialEffectKind.ShowPanel));
        });

        checks.Run("轮盘输入：双触发模式 300 轮混合唤起、取消与执行无残留", () =>
        {
            var h = new Harness(key: RadialMenuItems.ControlCtrlOrRightMouse);
            h.Now = 10_000;
            for (var round = 0; round < 300; round++)
            {
                if (round % 3 == 0)
                {
                    True(h.Down());
                    h.Now += 500;
                    h.Timer();
                    var seq = ShowSequence(h);
                    h.Now += 10;
                    True(h.Up());
                    h.Now += 50;
                    h.Select(seq, "notes");
                }
                else if (round % 3 == 1)
                {
                    var vk = round % 2 == 0 ? 0xa2u : 0xa3u;
                    h.Key(vk, true);
                    h.Now += 500;
                    h.Timer();
                    _ = ShowSequence(h);
                    h.Now += 10;
                    h.Key(vk, false);
                    True(h.Key(0x1B, true));
                    h.Key(0x1B, false);
                }
                else
                {
                    True(h.Down());
                    h.Now += 50;
                    True(h.Up());
                    h.Now += 50;
                    h.Key(0xa2, true);
                    h.Now += 100;
                    h.Key(0xa2, false);
                }
                h.Now += 50;
                True(!h.Machine.PanelVisible);
                True(!h.Machine.RightSequenceActive);
                Equal(0, h.Count(RadialEffectKind.StopRightTakeover));
            }
            Equal(100, h.Count(RadialEffectKind.ExecuteAction));
            Equal(200, h.Count(RadialEffectKind.ShowPanel));
            Equal(100, h.Replays.Count);
            True(!h.Machine.RightTakeoverPaused);
        });
    }
}
