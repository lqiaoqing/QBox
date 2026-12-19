using System.Runtime.InteropServices;
using System.Text;
using QBox.Core.Input;
using QBox.Windows.Input;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

/// <summary>
/// Win32 边界与接收窗口检查：真实探针快照、SendInput 回放顺序、捕获释放与协调器生命周期。
/// 只有在测试窗口成功取得前台时才执行输入注入，否则跳过注入部分，避免干扰用户桌面。
/// </summary>
internal static class RadialWin32Checks
{
    private const int WmRButtonDown = 0x0204;
    private const int WmRButtonUp = 0x0205;
    private const int PmRemove = 1;
    private const int SwShow = 5;
    private const uint SwpShowWindow = 0x0040;
    private const int HwndTopmost = -1;

    private sealed class ReceiverWindow : IDisposable
    {
        private readonly Win32RadialNative.WndProc _proc;
        private readonly string _className;
        public nint Handle { get; }
        public int DownCount { get; private set; }
        public int UpCount { get; private set; }
        public int LeftDownCount { get; private set; }
        public int LeftUpCount { get; private set; }
        public int MenuCount { get; private set; }
        public bool Captured { get; private set; }
        public StringBuilder Order { get; } = new();

        public ReceiverWindow(int x, int y, int width, int height)
        {
            _className = "QBoxChecksRadialReceiver_" + Environment.ProcessId + "_" + Win32RadialNative.GetCurrentThreadId();
            _proc = WndProc;
            var windowClass = new Win32RadialNative.WndClassEx
            {
                CbSize = (uint)Marshal.SizeOf<Win32RadialNative.WndClassEx>(),
                WndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                Instance = Win32RadialNative.GetModuleHandleW(null),
                ClassName = _className
            };
            RegisterClassExW(ref windowClass);
            Handle = CreateWindowExW(0x00000008 /*WS_EX_TOPMOST*/, _className, "QBoxChecksReceiver",
                Win32RadialNative.WsPopup, x, y, width, height, 0, 0, windowClass.Instance, 0);
            if (Handle == 0) throw new InvalidOperationException("无法创建接收窗口");
            ShowWindow(Handle, SwShow);
            SetWindowPos(Handle, HwndTopmost, x, y, width, height, SwpShowWindow);
            Pump(30);
        }

        public void Reset()
        {
            DownCount = 0;
            UpCount = 0;
            LeftDownCount = 0;
            LeftUpCount = 0;
            MenuCount = 0;
            Captured = false;
            Order.Clear();
            ReleaseCapture();
        }

        public bool TryBringToForeground()
        {
            ShowWindow(Handle, SwShow);
            BringWindowToTop(Handle);
            SetForegroundWindow(Handle);
            SetWindowPos(Handle, HwndTopmost, 0, 0, 0, 0, SwpShowWindow | 0x0001 /*SWP_NOSIZE*/ | 0x0002 /*SWP_NOMOVE*/);
            Pump(60, () => Win32RadialNative.GetForegroundWindow() == Handle);
            return Win32RadialNative.GetForegroundWindow() == Handle;
        }

        public void Pump(int milliseconds, Func<bool>? until = null)
        {
            var end = Environment.TickCount64 + milliseconds;
            while (true)
            {
                while (PeekMessageW(out var message, 0, 0, 0, PmRemove))
                {
                    Win32RadialNative.TranslateMessage(ref message);
                    Win32RadialNative.DispatchMessageW(ref message);
                }
                if (until?.Invoke() == true || Environment.TickCount64 >= end) break;
                Thread.Sleep(1);
            }
        }

        private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
        {
            if (msg == WmRButtonDown)
            {
                DownCount++;
                Order.Append('D');
                Captured = true;
                SetCapture(hwnd);
            }
            else if (msg == WmRButtonUp)
            {
                UpCount++;
                Order.Append('U');
                Captured = false;
                ReleaseCapture();
            }
            else if (msg == 0x007B /*WM_CONTEXTMENU*/)
            {
                MenuCount++;
            }
            else if (msg == 0x0201 /*WM_LBUTTONDOWN*/)
            {
                LeftDownCount++;
            }
            else if (msg == 0x0202 /*WM_LBUTTONUP*/)
            {
                LeftUpCount++;
            }
            return Win32RadialNative.DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        public void Dispose()
        {
            ReleaseCapture();
            if (Handle != 0) DestroyWindow(Handle);
            UnregisterClassW(_className, Win32RadialNative.GetModuleHandleW(null));
        }
    }

    public static void Run(CheckSuite checks)
    {
        checks.Run("Win32 轮盘适配：目标探针快照、命中窗口、捕获与面板命中委托", () =>
        {
            var cursorBefore = new Win32RadialNative.Point();
            GetCursorPos(out cursorBefore);
            try
            {
                using var receiver = new ReceiverWindow(120, 120, 220, 180);
                if (!receiver.TryBringToForeground())
                {
                    // 无法取得前台时不注入输入，只验证探针不抛异常。
                    var probe = new Win32RadialTargetProbe();
                    probe.Refresh(RadialClock.MonotonicNowMs);
                    True(probe.IsWindow(receiver.Handle));
                    return;
                }
                SetCursorPos(220, 210);
                receiver.Pump(30);
                var target = new Win32RadialTargetProbe
                {
                    PanelHitTest = (x, y) => x >= 0 && y >= 0
                };
                target.Refresh(RadialClock.MonotonicNowMs);
                True(target.IsWindow(receiver.Handle));
                True(target.GetForegroundWindow() == receiver.Handle, "测试窗口应处于前台");
                Equal(receiver.Handle, target.HitTestWindow(220, 210));
                True(target.IsTargetEligible(receiver.Handle), "同进程窗口应具备可用权限快照");
                True(target.IsPointInsideRadialPanel(10, 10));
                True(!target.IsPointInsideRadialPanel(-1, 10));
                Equal(RadialTargetCategory.Normal, target.GetTargetCategory(receiver.Handle));
                // 标记为 QBox 桌面整理窗口后，快照分类应切换为 QBoxDesktopOrganization。
                DesktopOrganizationWindowMarker.Mark(receiver.Handle);
                var marked = new Win32RadialTargetProbe();
                marked.Refresh(RadialClock.MonotonicNowMs);
                True(marked.IsTargetEligible(receiver.Handle));
                Equal(RadialTargetCategory.QBoxDesktopOrganization, marked.GetTargetCategory(receiver.Handle));
                Equal(Win32RadialNative.GetSystemMetrics(Win32RadialNative.SmSwapButton) != 0, target.IsRightButtonSwapped());
                var sides = target.GetPressedControlSides();
                True(sides is >= 0 and <= 3);
                True(!target.HasMouseCapture(), "前台窗口初始不应持有捕获");
                SetCapture(receiver.Handle);
                True(target.HasMouseCapture(), "探针应检测到前台线程鼠标捕获");
                ReleaseCapture();
                True(!target.HasMouseCapture(), "释放捕获后应恢复");
            }
            finally
            {
                SetCursorPos(cursorBefore.X, cursorBefore.Y);
            }
        });

        checks.Run("Win32 轮盘适配：SendInput 回放顺序与下游捕获释放（接收窗口）", () =>
        {
            var cursorBefore = new Win32RadialNative.Point();
            GetCursorPos(out cursorBefore);
            try
            {
                using var receiver = new ReceiverWindow(120, 120, 220, 180);
                if (!receiver.TryBringToForeground())
                {
                    Console.WriteLine("Win32 接收窗口检查：无法取得前台窗口，跳过 SendInput 注入");
                    return;
                }
                Console.WriteLine("Win32 接收窗口检查：已取得前台窗口，执行 SendInput 回放与捕获验证");
                SetCursorPos(220, 210);
                receiver.Pump(30);
                receiver.Reset();

                var inserted = Win32RightButtonReplayer.Send(RadialReplayKind.RightDownUp);
                Equal(2, inserted);
                receiver.Pump(500, () => receiver.DownCount >= 1 && receiver.UpCount >= 1);
                Equal(1, receiver.DownCount);
                Equal(1, receiver.UpCount);
                Equal("DU", receiver.Order.ToString());
                receiver.Pump(80);
                Equal(1, receiver.MenuCount);
                True(!receiver.Captured, "抬起后下游捕获应释放");

                receiver.Reset();
                Equal(1, Win32RightButtonReplayer.Send(RadialReplayKind.RightDownOnly));
                receiver.Pump(500, () => receiver.DownCount >= 1);
                Equal(1, receiver.DownCount);
                Equal(0, receiver.UpCount);
                True(receiver.Captured, "仅按下时下游应处于捕获状态");
                Equal(1, Win32RightButtonReplayer.Send(RadialReplayKind.RightUpOnly));
                receiver.Pump(500, () => receiver.UpCount >= 1);
                Equal(1, receiver.UpCount);
                True(!receiver.Captured, "仅抬起后下游捕获应释放");
                Equal("DU", receiver.Order.ToString());
            }
            finally
            {
                SetCursorPos(cursorBefore.X, cursorBefore.Y);
            }
        });

        checks.Run("Win32 轮盘适配：真实协调器会话与接收窗口的短按/长按/拖动 1:1 配对", () =>
        {
            var cursorBefore = new Win32RadialNative.Point();
            GetCursorPos(out cursorBefore);
            try
            {
                using var receiver = new ReceiverWindow(120, 120, 220, 180);
                if (!receiver.TryBringToForeground())
                {
                    Console.WriteLine("Win32 协调器会话检查：无法取得前台窗口，跳过注入");
                    return;
                }
                SetCursorPos(220, 210);
                receiver.Pump(30);
                var probe = new Win32RadialTargetProbe();
                probe.Refresh(RadialClock.MonotonicNowMs);
                // 环境存在修饰键、交换主副键或捕获时不注入，避免产生错误验证结论。
                if (probe.IsRightButtonSwapped() || probe.IsAnyModifierDown() || probe.IsAnyOtherMouseButtonDown() ||
                    probe.HasMouseCapture() || !probe.IsTargetEligible(receiver.Handle))
                {
                    Console.WriteLine("Win32 协调器会话检查：当前环境存在修饰键/交换按键/捕获，跳过注入");
                    return;
                }
                Console.WriteLine("Win32 协调器会话检查：执行短按/长按/拖动接收窗口配对验证");
                var effects = new List<RadialEffect>();
                var session = new RadialInputSession(probe, Win32RightButtonReplayer.Send, effect => effects.Add(effect));
                session.Configure(true, RadialMenuItems.ControlRightMouse, 500, 4, 4);
                var now = RadialClock.MonotonicNowMs;

                // 短按：暂存物理 Down/Up 后立即回放一对 Down+Up，接收窗口收到 1/1。
                receiver.Reset();
                True(session.HandleMouseButton(RadialMouseButton.Right, true, 220, 210, false, now));
                receiver.Pump(40);
                Equal(0, receiver.DownCount);
                True(session.HandleMouseButton(RadialMouseButton.Right, false, 220, 210, false, now + 100));
                receiver.Pump(500, () => receiver.DownCount >= 1 && receiver.UpCount >= 1);
                Equal(1, receiver.DownCount);
                Equal(1, receiver.UpCount);
                Equal("DU", receiver.Order.ToString());
                receiver.Pump(80);
                Equal(1, receiver.MenuCount);
                True(!receiver.Captured);

                // 长按：整对消费，接收窗口 0/0，面板显示一次。
                receiver.Reset();
                effects.Clear();
                True(session.HandleMouseButton(RadialMouseButton.Right, true, 220, 210, false, now + 1000));
                session.HandleTimer(now + 1500);
                receiver.Pump(40);
                Equal(0, receiver.DownCount);
                Equal(0, receiver.UpCount);
                var show = effects.LastOrDefault(effect => effect.Kind == RadialEffectKind.ShowPanel);
                True(show.Kind == RadialEffectKind.ShowPanel, "长按应显示轮盘");
                True(session.HandleMouseButton(RadialMouseButton.Right, false, 220, 210, false, now + 1520));
                receiver.Pump(40);
                Equal(0, receiver.DownCount);
                Equal(0, receiver.UpCount);
                Equal(0, receiver.MenuCount);
                // 长按结束后左键仍正常送达接收窗口，且无残留捕获。
                SendLeftClick();
                receiver.Pump(500, () => receiver.LeftDownCount >= 1 && receiver.LeftUpCount >= 1);
                Equal(1, receiver.LeftDownCount);
                Equal(1, receiver.LeftUpCount);
                True(!receiver.Captured);
                // 正常长按松手 2 秒后仍可点选执行一次，不产生任何右键回放。
                session.HandleTimer(now + 3600);
                True(session.Machine.PanelVisible, "松手 2 秒后面板应保留");
                session.SelectRadialItem(show.SequenceId, "notes", now + 3700);
                Equal(1, effects.Count(effect => effect.Kind == RadialEffectKind.ExecuteAction && effect.Text == "notes"));
                True(!session.Machine.PanelVisible);
                receiver.Pump(40);
                Equal(0, receiver.DownCount);
                Equal(0, receiver.UpCount);

                // 拖动：普通应用缓慢移动 24px 保持候选，超过 24px 直接交还，后续真实 Up 放行。
                receiver.Reset();
                effects.Clear();
                True(session.HandleMouseButton(RadialMouseButton.Right, true, 220, 210, false, now + 2000));
                for (var step = 1; step <= 24; step++)
                    session.HandleMouseMove(220 + step, 210, false, now + 2000 + step * 15);
                True(session.Machine.RightSequenceActive);
                receiver.Pump(40);
                Equal(0, receiver.DownCount);
                session.HandleMouseMove(250, 210, false, now + 2000 + 25 * 15);
                receiver.Pump(500, () => receiver.DownCount >= 1);
                Equal(1, receiver.DownCount);
                Equal(0, receiver.UpCount);
                True(receiver.Captured);
                // 真实系统中物理 Up 由操作系统送达；此处放行判定为 false 后补发同向 Up 模拟送达。
                True(!session.HandleMouseButton(RadialMouseButton.Right, false, 250, 210, false, now + 2000 + 26 * 15));
                Win32RightButtonReplayer.Send(RadialReplayKind.RightUpOnly);
                receiver.Pump(500, () => receiver.UpCount >= 1);
                Equal(1, receiver.DownCount);
                Equal(1, receiver.UpCount);
                Equal("DU", receiver.Order.ToString());
                receiver.Pump(80);
                Equal(1, receiver.MenuCount);
                True(!receiver.Captured, "拖动结束下游捕获应释放");
            }
            finally
            {
                SetCursorPos(cursorBefore.X, cursorBefore.Y);
            }
        });

        checks.Run("Win32 轮盘适配：协调器独立输入线程可创建、查询并干净释放", () =>
        {
            var effects = new List<RadialEffect>();
            using var coordinator = new RadialInputCoordinator(effect => { lock (effects) effects.Add(effect); });
            coordinator.ConfigureRadial(false, RadialMenuItems.ControlBoth, 500);
            coordinator.SetPause(RadialPauseReason.Screenshot, true);
            coordinator.SetPause(RadialPauseReason.Screenshot, false);
            coordinator.EnsureHooks();
            Thread.Sleep(60);
            True(!coordinator.RightTakeoverPaused);
            True(!coordinator.IsPanelSessionActive(1));
            True(coordinator.IsExecutionAllowed(0));
        });
    }

    private static void SendLeftClick()
    {
        var inputs = new Win32RadialNative.Input[2];
        inputs[0].Type = Win32RadialNative.InputMouse;
        inputs[0].Data = new Win32RadialNative.InputUnion
        {
            Mouse = new Win32RadialNative.MouseInput { Flags = 0x0002 /*MOUSEEVENTF_LEFTDOWN*/ }
        };
        inputs[1].Type = Win32RadialNative.InputMouse;
        inputs[1].Data = new Win32RadialNative.InputUnion
        {
            Mouse = new Win32RadialNative.MouseInput { Flags = 0x0004 /*MOUSEEVENTF_LEFTUP*/ }
        };
        Win32RadialNative.SendInput(2, inputs, Marshal.SizeOf<Win32RadialNative.Input>());
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Win32RadialNative.Point point);

    [DllImport("user32.dll")]
    private static extern nint SetCapture(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hwnd, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, int insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref Win32RadialNative.WndClassEx windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string className, nint instance);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(out Win32RadialNative.Msg msg, nint hwnd, uint min, uint max, uint remove);
}
