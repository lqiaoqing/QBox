using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using QBox.Core.Input;

namespace QBox.Windows.Input;

/// <summary>
/// 快捷轮盘输入协调器：独立消息线程持有键盘与鼠标低级钩子、单调时钟、候选计时、
/// 原始鼠标辅助校验与 SendInput 回放，界面只通过投递效果与线程安全查询交互。
/// </summary>
public sealed class RadialInputCoordinator : IDisposable
{
    private const uint WmApp = 0x8000;
    private const uint WmRunCommands = WmApp + 1;
    private const uint WmRefreshTarget = WmApp + 2;
    private const uint WmUpdateHooks = WmApp + 3;
    private const uint WmShutdown = WmApp + 10;
    private const uint TimerId = 1;
    private const int SnapshotRefreshMs = 300;

    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly Action<RadialEffect> _effectSink;
    private readonly Func<int, int, bool>? _panelHitTest;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private volatile RadialInputSession? _session;
    private nint _hwnd;
    private bool _disposed;

    // 以下状态仅在输入线程访问
    private Win32RadialTargetProbe? _probe;
    private nint _keyboardHook, _mouseHook, _winEventHook;
    private Win32RadialNative.HookProc? _keyboardProc, _mouseProc;
    private Win32RadialNative.WndProc? _wndProc;
    private Win32RadialNative.WinEventProc? _winEventProc;
    private int? _timerDelay;
    private bool _inSendInput;
    private bool _refreshPosted;
    private bool _hooksUpdatePosted;
    private bool _lastNeedKeyboard, _lastNeedMouse;
    private bool _auxAvailable;
    private bool _rawRegistered;
    private nint _rawBuffer;
    private long _startedAtMs;
    private RadialTraceWriter? _trace;
    private readonly nint[] _traceDevices = new nint[8];
    private string _traceLastPhase = "";
    private long _traceLastSeq;
    private bool _traceLastPanel;
    private bool _traceLastAux;

    public RadialInputCoordinator(Action<RadialEffect> effectSink, Func<int, int, bool>? panelHitTest = null)
    {
        _effectSink = effectSink;
        _panelHitTest = panelHitTest;
        _thread = new Thread(ThreadMain)
        {
            Name = "QBox Radial Input",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _thread.Start();
        _ready.Wait(3000);
    }

    public bool RightTakeoverPaused => _session?.Machine.RightTakeoverPaused ?? false;
    public string? RightPauseNotice => _session?.Machine.RightPauseNotice;
    public bool IsPanelSessionActive(long sequenceId) => _session?.Machine.IsPanelSessionActive(sequenceId) ?? false;
    public bool IsExecutionAllowed(long generation) => _session?.Machine.IsExecutionAllowed(generation) ?? false;

    public void ConfigureRadial(bool enabled, string? controlKey, int holdMilliseconds) => Post(() =>
    {
        var key = RadialMenuItems.NormalizeControlKey(controlKey);
        var hold = RadialMenuItems.NormalizeHoldMilliseconds(holdMilliseconds);
        Trace($"configure enabled={enabled} key={key} hold={hold}");
        _session!.Configure(enabled, key, hold,
            Win32RadialNative.GetSystemMetrics(Win32RadialNative.SmCxDrag),
            Win32RadialNative.GetSystemMetrics(Win32RadialNative.SmCyDrag));
    });

    public void SetSearchDoubleCtrl(bool enabled) => Post(() => _session!.SetSearchDoubleCtrl(enabled));

    public void SetPause(RadialPauseReason reason, bool paused) => Post(() => _session!.SetPause(reason, paused));

    public void SetSessionLocked(bool locked) => Post(() => _session!.SetSessionLocked(locked));

    public void SetPreviewVisible(bool visible) => Post(() =>
    {
        _probe!.Refresh(RadialClock.MonotonicNowMs);
        _session!.SetPreviewVisible(visible, _probe.GetForegroundWindow());
    });

    public void CancelPanelRequested(long sequenceId, string reason) =>
        Post(() => _session!.CancelPanelRequested(sequenceId, reason));

    public void SelectRadialItem(long sequenceId, string actionId) =>
        Post(() => _session!.SelectRadialItem(sequenceId, actionId, RadialClock.MonotonicNowMs));

    /// <summary>按需补齐被系统摘除或尚未安装的钩子；安装失败时使会话失效并降级为原生直通。</summary>
    public void EnsureHooks() => Post(UpdateHookNeeds);

    // 轮盘隐藏后鼠标可能没有移动，主动刷新露出的底层窗口，避免等空闲计时器。
    public void PanelHidden() => Post(() => _probe!.Refresh(RadialClock.MonotonicNowMs));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var hwnd = _hwnd;
        if (hwnd != 0) Win32RadialNative.PostMessageW(hwnd, WmShutdown, 0, 0);
        _thread.Join(2000);
        _ready.Dispose();
    }

    private void Post(Action action)
    {
        if (_disposed) return;
        _commands.Enqueue(action);
        var hwnd = _hwnd;
        if (hwnd != 0) Win32RadialNative.PostMessageW(hwnd, WmRunCommands, 0, 0);
    }

    private void ThreadMain()
    {
        try
        {
            _startedAtMs = RadialClock.MonotonicNowMs;
            InitTrace();
            _rawBuffer = Marshal.AllocHGlobal(64);
            _probe = new Win32RadialTargetProbe { PanelHitTest = _panelHitTest };
            _session = new RadialInputSession(_probe, Replay, DispatchEffect, Trace);
            _wndProc = WndProc;
            _keyboardProc = KeyboardHookProc;
            _mouseProc = MouseHookProc;
            CreateHiddenWindow();
            _probe.Refresh(RadialClock.MonotonicNowMs);
            InitRawInput();
            _winEventProc = OnForegroundEvent;
            _winEventHook = Win32RadialNative.SetWinEventHook(Win32RadialNative.EventSystemForeground,
                Win32RadialNative.EventSystemForeground, 0, _winEventProc, 0, 0, Win32RadialNative.WineventOutofcontext);
            ScheduleTimer();
            _ready.Set();
            RunMessageLoop();
        }
        catch (Exception error)
        {
            _ready.Set();
            Trace("fatal " + error.GetType().Name);
            try { _session?.HandleHookFault("输入协调器异常"); }
            catch { /* 退出路径不再抛出 */ }
        }
        finally
        {
            Cleanup();
        }
    }

    private void CreateHiddenWindow()
    {
        var className = "QBoxRadialInput_" + Environment.ProcessId;
        var windowClass = new Win32RadialNative.WndClassEx
        {
            CbSize = (uint)Marshal.SizeOf<Win32RadialNative.WndClassEx>(),
            WndProc = Marshal.GetFunctionPointerForDelegate(_wndProc!),
            Instance = Win32RadialNative.GetModuleHandleW(null),
            ClassName = className
        };
        Win32RadialNative.RegisterClassExW(ref windowClass);
        _hwnd = Win32RadialNative.CreateWindowExW(
            Win32RadialNative.WsExToolWindow | Win32RadialNative.WsExNoActivate,
            className, "QBoxRadialInput", Win32RadialNative.WsPopup,
            0, 0, 1, 1, 0, 0, windowClass.Instance, 0);
        if (_hwnd == 0) throw new InvalidOperationException("无法创建输入协调窗口");
    }

    private void InitRawInput()
    {
        // 先检查本进程是否已有鼠标原始输入注册，不抢占其他模块；不使用禁止传统消息的标志。
        var existing = new Win32RadialNative.RawInputDevice[8];
        var count = (uint)existing.Length;
        var size = (uint)Marshal.SizeOf<Win32RadialNative.RawInputDevice>();
        var registered = Win32RadialNative.GetRegisteredRawInputDevices(existing, ref count, size);
        if (registered == uint.MaxValue)
        {
            if (count > 0)
            {
                SetAuxAvailability(false);
                return;
            }
        }
        else
        {
            for (var i = 0; i < Math.Min(count, (uint)existing.Length); i++)
            {
                if (existing[i].UsagePage != 0x01 || existing[i].Usage != 0x02) continue;
                SetAuxAvailability(false);
                return;
            }
        }
        var device = new Win32RadialNative.RawInputDevice
        {
            UsagePage = 0x01,
            Usage = 0x02,
            Flags = Win32RadialNative.RidevInputSink,
            Target = _hwnd
        };
        _rawRegistered = Win32RadialNative.RegisterRawInputDevices(ref device, 1, size);
        SetAuxAvailability(_rawRegistered);
    }

    private void SetAuxAvailability(bool available)
    {
        _auxAvailable = available;
        Trace($"raw-aux available={available}");
        _session?.HandleRawRightState(available, false, RadialClock.MonotonicNowMs);
    }

    private void RunMessageLoop()
    {
        while (Win32RadialNative.GetMessageW(out var message, 0, 0, 0) > 0)
        {
            Win32RadialNative.TranslateMessage(ref message);
            Win32RadialNative.DispatchMessageW(ref message);
        }
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        switch (msg)
        {
            case WmRunCommands:
                DrainCommands();
                return 0;
            case WmRefreshTarget:
                _refreshPosted = false;
                _probe?.Refresh(RadialClock.MonotonicNowMs);
                return 0;
            case WmUpdateHooks:
                _hooksUpdatePosted = false;
                UpdateHookNeeds();
                return 0;
            case Win32RadialNative.WmTimer:
                HandleTimerMessage();
                return 0;
            case Win32RadialNative.WmInput:
                HandleRawInput(lParam);
                return Win32RadialNative.DefWindowProcW(hwnd, msg, wParam, lParam);
            case WmShutdown:
                Win32RadialNative.DestroyWindow(hwnd);
                return 0;
            case Win32RadialNative.WmDestroy:
                if (hwnd == _hwnd) _hwnd = 0;
                Win32RadialNative.PostQuitMessage(0);
                return 0;
            default:
                return Win32RadialNative.DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    private void DrainCommands()
    {
        while (_commands.TryDequeue(out var command))
        {
            try { command(); }
            catch (Exception error) { Trace("command-error " + error.GetType().Name); }
            ScheduleTimer();
            RequestHookUpdateIfNeeded();
        }
    }

    private void HandleTimerMessage()
    {
        _timerDelay = null;
        var now = RadialClock.MonotonicNowMs;
        // 窗口与权限快照在钩子外定期准备，保证右键按下时可用的可信快照保持新鲜。
        _probe!.Refresh(now);
        try { _session!.HandleTimer(now); }
        catch (Exception error) { Trace("timer-error " + error.GetType().Name); }
        TraceTimerTransition(now);
        ScheduleTimer();
        RequestHookUpdateIfNeeded();
    }

    private void TraceTimerTransition(long now)
    {
        if (_trace == null || _session == null) return;
        var machine = _session.Machine;
        var phase = machine.PhaseName;
        var sequenceId = machine.ActiveSequenceId;
        var panel = machine.PanelVisible;
        var auxPending = machine.AuxReleasePending;
        if (phase == _traceLastPhase && sequenceId == _traceLastSeq && panel == _traceLastPanel && auxPending == _traceLastAux) return;
        Trace($"timer evt={now} seq={sequenceId} phase={_traceLastPhase}->{phase} panel={_traceLastPanel}->{panel} " +
              $"auxPending={_traceLastAux}->{auxPending} trigger={machine.TriggerModeName} scenario={machine.ScenarioName} " +
              $"move={machine.MoveDecision} maxMove={machine.MaxMoveDistance:0.0} reason={machine.RightDecision}");
        _traceLastPhase = phase;
        _traceLastSeq = sequenceId;
        _traceLastPanel = panel;
        _traceLastAux = auxPending;
    }

    private void OnForegroundEvent(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint thread, uint time) =>
        PostRefreshIfNeeded();

    private void PostRefreshIfNeeded()
    {
        if (_refreshPosted || _hwnd == 0) return;
        _refreshPosted = true;
        Win32RadialNative.PostMessageW(_hwnd, WmRefreshTarget, 0, 0);
    }

    private void ScheduleTimer()
    {
        if (_session == null || _hwnd == 0) return;
        var now = RadialClock.MonotonicNowMs;
        var machineDelay = _session.NextTimerDelay(now);
        // 即使空闲也保持慢速刷新快照，避免长时间空闲后首次右键因快照过期而直通。
        var delay = machineDelay is int value ? Math.Min(value, SnapshotRefreshMs) : SnapshotRefreshMs;
        if (delay < 1) delay = 1;
        if (_timerDelay == delay) return;
        _timerDelay = delay;
        Win32RadialNative.SetTimer(_hwnd, TimerId, (uint)delay, 0);
    }

    private void RequestHookUpdateIfNeeded()
    {
        if (_session == null || _hwnd == 0 || _hooksUpdatePosted) return;
        var machine = _session.Machine;
        var needKeyboard = machine.NeedsKeyboardHook;
        var needMouse = machine.NeedsMouseHook;
        var removableKeyboard = !needKeyboard && _keyboardHook != 0;
        var removableMouse = !needMouse && _mouseHook != 0 && !machine.RightSequenceActive;
        if (needKeyboard == _lastNeedKeyboard && needMouse == _lastNeedMouse &&
            !removableKeyboard && !removableMouse) return;
        _lastNeedKeyboard = needKeyboard;
        _lastNeedMouse = needMouse;
        _hooksUpdatePosted = true;
        Win32RadialNative.PostMessageW(_hwnd, WmUpdateHooks, 0, 0);
    }

    private void UpdateHookNeeds()
    {
        if (_session == null || _hwnd == 0) return;
        var machine = _session.Machine;
        var needKeyboard = machine.NeedsKeyboardHook;
        var needMouse = machine.NeedsMouseHook;
        if (needKeyboard && _keyboardHook == 0)
        {
            var hook = Win32RadialNative.SetWindowsHookExW(Win32RadialNative.WhKeyboardLl, _keyboardProc!,
                Win32RadialNative.GetModuleHandleW(null), 0);
            if (hook == 0) Trace("keyboard-hook-failed");
            else { _keyboardHook = hook; Trace("keyboard-hook-installed"); }
        }
        else if (!needKeyboard && _keyboardHook != 0)
        {
            Win32RadialNative.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = 0;
            Trace("keyboard-hook-removed");
        }

        if (needMouse && _mouseHook == 0)
        {
            var hook = Win32RadialNative.SetWindowsHookExW(Win32RadialNative.WhMouseLl, _mouseProc!,
                Win32RadialNative.GetModuleHandleW(null), 0);
            if (hook == 0)
            {
                // 鼠标钩子不可用：右键模式暂停接管并提示；Ctrl 模式仅取消当前候选，不误报右键暂停。
                Trace("mouse-hook-failed");
                _session.HandleMouseHookFault("鼠标钩子安装失败");
                return;
            }
            _mouseHook = hook;
            Trace("mouse-hook-installed");
        }
        else if (!needMouse && _mouseHook != 0 && !machine.RightSequenceActive)
        {
            Win32RadialNative.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = 0;
            Trace("mouse-hook-removed");
        }
        _lastNeedKeyboard = needKeyboard;
        _lastNeedMouse = needMouse;
    }

    private nint KeyboardHookProc(int code, nint wParam, nint lParam)
    {
        if (code < 0) return Win32RadialNative.CallNextHookEx(_keyboardHook, code, wParam, lParam);
        var traceStart = _trace != null ? Stopwatch.GetTimestamp() : 0;
        var trace = _trace != null && _session != null;
        var beforePhase = trace ? _session!.Machine.PhaseName : "";
        var beforeSeq = trace ? _session!.Machine.ActiveSequenceId : 0;
        var beforePanel = trace && _session!.Machine.PanelVisible;
        var beforeAux = trace && _session!.Machine.AuxReleasePending;
        long eventMs = 0;
        var swallow = false;
        try
        {
            var message = (uint)wParam;
            if (message is Win32RadialNative.WmKeyDown or Win32RadialNative.WmKeyUp
                or Win32RadialNative.WmSysKeyDown or Win32RadialNative.WmSysKeyUp)
            {
                var data = Marshal.PtrToStructure<Win32RadialNative.KbdllHookStruct>(lParam);
                var down = message is Win32RadialNative.WmKeyDown or Win32RadialNative.WmSysKeyDown;
                var extended = (data.Flags & Win32RadialNative.LlkhfExtended) != 0;
                var injected = (data.Flags & Win32RadialNative.LlkhfInjected) != 0;
                var now = RadialClock.MonotonicNowMs;
                eventMs = RadialClock.ToMonotonic(now, unchecked((uint)Environment.TickCount), data.Time);
                swallow = _session!.HandleKey(data.VirtualKey, extended, down, injected, eventMs);
                if (trace)
                    TraceHookEvent(down ? "hook-key-down" : "hook-key-up", eventMs, swallow, beforePhase, beforeSeq, beforePanel, beforeAux);
                if (swallow)
                {
                    AfterHookEvent(traceStart, "key-swallow");
                    return 1;
                }
            }
        }
        catch (Exception error)
        {
            HandleHookException("keyboard", error);
        }
        AfterHookEvent(traceStart, "key");
        return Win32RadialNative.CallNextHookEx(_keyboardHook, code, wParam, lParam);
    }

    private nint MouseHookProc(int code, nint wParam, nint lParam)
    {
        if (code < 0) return Win32RadialNative.CallNextHookEx(_mouseHook, code, wParam, lParam);
        if (_inSendInput) return Win32RadialNative.CallNextHookEx(_mouseHook, code, wParam, lParam);
        var traceStart = _trace != null ? Stopwatch.GetTimestamp() : 0;
        var trace = _trace != null && _session != null;
        var beforePhase = trace ? _session!.Machine.PhaseName : "";
        var beforeSeq = trace ? _session!.Machine.ActiveSequenceId : 0;
        var beforePanel = trace && _session!.Machine.PanelVisible;
        var beforeAux = trace && _session!.Machine.AuxReleasePending;
        var traceCategory = "";
        long eventMs = 0;
        try
        {
            var message = (uint)wParam;
            var data = Marshal.PtrToStructure<Win32RadialNative.MsllHookStruct>(lParam);
            var injected = (data.Flags & (Win32RadialNative.LlmhfInjected | Win32RadialNative.LlmhfLowerIlInjected)) != 0;
            var now = RadialClock.MonotonicNowMs;
            eventMs = RadialClock.ToMonotonic(now, unchecked((uint)Environment.TickCount), data.Time);
            var swallow = false;
            switch (message)
            {
                case Win32RadialNative.WmRButtonDown:
                    traceCategory = "hook-right-down";
                    swallow = _session!.HandleMouseButton(RadialMouseButton.Right, true, data.X, data.Y, injected, eventMs);
                    break;
                case Win32RadialNative.WmRButtonUp:
                    traceCategory = "hook-right-up";
                    swallow = _session!.HandleMouseButton(RadialMouseButton.Right, false, data.X, data.Y, injected, eventMs);
                    break;
                case Win32RadialNative.WmLButtonDown:
                    traceCategory = "hook-left-down";
                    swallow = _session!.HandleMouseButton(RadialMouseButton.Left, true, data.X, data.Y, injected, eventMs);
                    break;
                case Win32RadialNative.WmLButtonUp:
                    traceCategory = "hook-left-up";
                    swallow = _session!.HandleMouseButton(RadialMouseButton.Left, false, data.X, data.Y, injected, eventMs);
                    break;
                case Win32RadialNative.WmMButtonDown:
                    swallow = _session!.HandleMouseButton(RadialMouseButton.Middle, true, data.X, data.Y, injected, eventMs);
                    break;
                case Win32RadialNative.WmMButtonUp:
                    swallow = _session!.HandleMouseButton(RadialMouseButton.Middle, false, data.X, data.Y, injected, eventMs);
                    break;
                case Win32RadialNative.WmXButtonDown:
                    swallow = _session!.HandleMouseButton(RadialMouseButton.X1, true, data.X, data.Y, injected, eventMs);
                    break;
                case Win32RadialNative.WmXButtonUp:
                    swallow = _session!.HandleMouseButton(RadialMouseButton.X1, false, data.X, data.Y, injected, eventMs);
                    break;
                case Win32RadialNative.WmMouseMove:
                    _session!.HandleMouseMove(data.X, data.Y, injected, eventMs);
                    if (!injected) PostRefreshIfNeeded();
                    if (trace && beforePhase != _session.Machine.PhaseName) traceCategory = "move-transition";
                    break;
                case Win32RadialNative.WmMouseWheel:
                case Win32RadialNative.WmMouseHWheel:
                    traceCategory = "hook-wheel";
                    _session!.HandleMouseWheel(injected, data.X, data.Y, eventMs);
                    break;
            }
            if (trace && traceCategory.Length > 0)
                TraceHookEvent(traceCategory, eventMs, swallow, beforePhase, beforeSeq, beforePanel, beforeAux);
            if (swallow)
            {
                AfterHookEvent(traceStart, "mouse-swallow");
                return 1;
            }
        }
        catch (Exception error)
        {
            HandleHookException("mouse", error);
        }
        AfterHookEvent(traceStart, "mouse");
        return Win32RadialNative.CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private void TraceHookEvent(string category, long eventMs, bool swallow, string beforePhase, long beforeSeq,
        bool beforePanel, bool beforeAux)
    {
        if (_trace == null || _session == null) return;
        var machine = _session.Machine;
        Trace($"{category} evt={eventMs} swallow={swallow} seq={machine.ActiveSequenceId} " +
              $"phase={beforePhase}->{machine.PhaseName} panel={beforePanel}->{machine.PanelVisible} " +
              $"auxPending={beforeAux}->{machine.AuxReleasePending} trigger={machine.TriggerModeName} " +
              $"scenario={machine.ScenarioName} move={machine.MoveDecision} maxMove={machine.MaxMoveDistance:0.0} " +
              $"reason={machine.RightDecision}");
        _traceLastPhase = machine.PhaseName;
        _traceLastSeq = machine.ActiveSequenceId;
        _traceLastPanel = machine.PanelVisible;
        _traceLastAux = machine.AuxReleasePending;
    }

    private void AfterHookEvent(long traceStart, string source)
    {
        TraceHook(source, traceStart);
        ScheduleTimer();
        RequestHookUpdateIfNeeded();
    }

    private void HandleHookException(string source, Exception error)
    {
        Trace($"hook-error {source} {error.GetType().Name}");
        try
        {
            if (source == "mouse") _session?.HandleHookFault("鼠标钩子异常");
            else _session?.HandleKeyboardFault();
        }
        catch { /* 异常路径不再抛出 */ }
    }

    private void HandleRawInput(nint rawInputHandle)
    {
        if (_rawBuffer == 0) return;
        var headerSize = (uint)Marshal.SizeOf<Win32RadialNative.RawInputHeader>();
        var size = 64u;
        var read = Win32RadialNative.GetRawInputData(rawInputHandle, Win32RadialNative.RidInput, _rawBuffer, ref size, headerSize);
        if (read == uint.MaxValue || read < headerSize + 6) return;
        var header = Marshal.PtrToStructure<Win32RadialNative.RawInputHeader>(_rawBuffer);
        if (header.Type != Win32RadialNative.RimTypeMouse) return;
        // RAWINPUT 的 RAWMOUSE.usButtonFlags 位于头结构之后的第 4 字节（usFlags 占 2 字节并含 2 字节对齐）。
        var buttonFlags = (ushort)Marshal.ReadInt16(_rawBuffer, (int)headerSize + 4);
        var now = RadialClock.MonotonicNowMs;
        if ((buttonFlags & Win32RadialNative.RiMouseRightButtonDown) != 0)
            HandleRawRightButton(true, now, header.Device);
        if ((buttonFlags & Win32RadialNative.RiMouseRightButtonUp) != 0)
        {
            HandleRawRightButton(false, now, header.Device);
            // Raw Up 可能是最后一条消息，必须立即把 30ms 复核截止纳入调度。
            ScheduleTimer();
        }
    }

    private void HandleRawRightButton(bool down, long now, nint device)
    {
        if (_trace != null && _session != null)
        {
            var machine = _session.Machine;
            var beforePhase = machine.PhaseName;
            var beforeSeq = machine.ActiveSequenceId;
            var beforePanel = machine.PanelVisible;
            var beforeAux = machine.AuxReleasePending;
            _session.HandleRawRightState(_auxAvailable, down, now, device);
            Trace($"{(down ? "raw-right-down" : "raw-right-up")} evt={now} device={DeviceOrdinal(device)} " +
                  $"seq={machine.ActiveSequenceId} phase={beforePhase}->{machine.PhaseName} " +
                  $"panel={beforePanel}->{machine.PanelVisible} auxPending={beforeAux}->{machine.AuxReleasePending} " +
                  $"trigger={machine.TriggerModeName} scenario={machine.ScenarioName} reason={machine.RightDecision}");
            _traceLastPhase = machine.PhaseName;
            _traceLastSeq = machine.ActiveSequenceId;
            _traceLastPanel = machine.PanelVisible;
            _traceLastAux = machine.AuxReleasePending;
            return;
        }
        _session!.HandleRawRightState(_auxAvailable, down, now, device);
    }

    private int DeviceOrdinal(nint device)
    {
        // 仅记录设备序号，不写入设备句柄或鼠标绝对位置。
        if (device == 0) return 0;
        for (var i = 0; i < _traceDevices.Length; i++)
        {
            if (_traceDevices[i] == device) return i + 1;
            if (_traceDevices[i] == 0)
            {
                _traceDevices[i] = device;
                return i + 1;
            }
        }
        return _traceDevices.Length;
    }

    private int Replay(RadialReplayKind kind)
    {
        _inSendInput = true;
        try { return Win32RightButtonReplayer.Send(kind); }
        finally { _inSendInput = false; }
    }

    private void DispatchEffect(RadialEffect effect)
    {
        Trace($"effect={effect.Kind} seq={effect.SequenceId} text={effect.Text} deadline={effect.DeadlineMs}");
        try { _effectSink(effect); }
        catch { /* 界面已退出时忽略投递失败 */ }
    }

    private void InitTrace()
    {
        if (Environment.GetEnvironmentVariable("QBOX_RADIAL_TRACE") != "1") return;
        try
        {
            var path = Environment.GetEnvironmentVariable("QBOX_RADIAL_TRACE_FILE");
            if (string.IsNullOrWhiteSpace(path))
                path = Path.Combine(Path.GetTempPath(), "QBox-radial-trace.log");
            _trace = new RadialTraceWriter(path);
        }
        catch
        {
            _trace = null;
        }
    }

    private void Trace(string message)
    {
        // 仅入队，不在钩子回调或输入线程同步写盘。
        _trace?.Write($"{RadialClock.MonotonicNowMs - _startedAtMs}ms {message}");
    }

    private void TraceHook(string source, long traceStart)
    {
        if (_trace == null || traceStart == 0) return;
        var elapsedUs = (Stopwatch.GetTimestamp() - traceStart) * 1_000_000L / Stopwatch.Frequency;
        Trace($"hook {source} {elapsedUs}us");
    }

    private void Cleanup()
    {
        if (_keyboardHook != 0) { Win32RadialNative.UnhookWindowsHookEx(_keyboardHook); _keyboardHook = 0; }
        if (_mouseHook != 0) { Win32RadialNative.UnhookWindowsHookEx(_mouseHook); _mouseHook = 0; }
        if (_winEventHook != 0) { Win32RadialNative.UnhookWinEvent(_winEventHook); _winEventHook = 0; }
        if (_hwnd != 0)
        {
            Win32RadialNative.KillTimer(_hwnd, TimerId);
            Win32RadialNative.DestroyWindow(_hwnd);
            _hwnd = 0;
        }
        if (_rawRegistered)
        {
            var remove = new Win32RadialNative.RawInputDevice
            {
                UsagePage = 0x01,
                Usage = 0x02,
                Flags = Win32RadialNative.RidevRemove,
                Target = 0
            };
            Win32RadialNative.RegisterRawInputDevices(ref remove, 1, (uint)Marshal.SizeOf<Win32RadialNative.RawInputDevice>());
            _rawRegistered = false;
        }
        if (_rawBuffer != 0) { Marshal.FreeHGlobal(_rawBuffer); _rawBuffer = 0; }
        _trace?.Dispose();
        _trace = null;
    }
}
