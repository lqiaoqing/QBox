using System.Diagnostics;

namespace QBox.Core.Input;

public enum RadialMouseButton { Left, Right, Middle, X1, X2 }

/// <summary>记录触发来源；待执行动作按当次来源判断触发键是否已释放，禁止按最新配置倒推。</summary>
public enum RadialTriggerSource { None, RightMouse, ControlLeft, ControlRight }

/// <summary>暂停原因独立集合：任一原因存在时暂停轮盘识别，单项解除不能清除其他原因。</summary>
[Flags]
public enum RadialPauseReason
{
    None = 0,
    HotkeyCapture = 1,
    Screenshot = 2,
    Lock = 4
}

public enum RadialReplayKind { None, RightDownUp, RightDownOnly, RightUpOnly }

public enum RadialEffectKind
{
    None,
    ShowPanel,
    ClosePanel,
    ExecuteAction,
    CancelPending,
    ReplayRight,
    StopRightTakeover,
    ToggleSearch
}

/// <summary>状态机输出给协调器/界面的有序效果；回放效果由协调器执行后必须回传实际插入数量。</summary>
public readonly record struct RadialEffect(
    RadialEffectKind Kind,
    long SequenceId = 0,
    RadialTriggerSource Source = RadialTriggerSource.None,
    nint TargetWindow = 0,
    string? Text = null,
    long Generation = 0,
    RadialReplayKind ReplayKind = RadialReplayKind.None,
    long DeadlineMs = long.MaxValue);

/// <summary>Core 状态机依赖的外部环境查询接口；Win32 实现负责快照与异步状态，测试注入可控实现。</summary>
public interface IRadialTargetProbe
{
    nint GetForegroundWindow();
    nint HitTestWindow(int x, int y);
    bool IsWindow(nint hwnd);
    /// <summary>目标权限快照与当前目标匹配且允许接管；缺失或过期返回 false。</summary>
    bool IsTargetEligible(nint hwnd);
    bool IsRightButtonSwapped();
    bool IsAnyModifierDown();
    bool IsAnyOtherMouseButtonDown();
    bool IsShiftAltWinDown();
    int GetPressedControlSides();
    bool HasMouseCapture();
    bool IsPointInsideRadialPanel(int x, int y);
    (int X, int Y) GetCursorPosition();
}

/// <summary>单调毫秒时钟与事件时间映射；所有内部比较使用单调时间，不依赖系统时间调整。</summary>
public static class RadialClock
{
    private static readonly long Origin = Stopwatch.GetTimestamp();

    public static long MonotonicNowMs => (Stopwatch.GetTimestamp() - Origin) * 1000L / Stopwatch.Frequency;

    /// <summary>把低级钩子的 GetTickCount 事件时间映射到单调毫秒，兼容 32 位计时器 49.7 天回绕。</summary>
    public static long ToMonotonic(long nowMonotonicMs, uint systemTickNow, uint eventTick)
    {
        var delay = unchecked(systemTickNow - eventTick);
        // 事件时间晚于当前时间或延迟超过半小时视为异常，直接按当前时刻处理。
        if (delay > 0x8000_0000u || delay > 30u * 60u * 1000u) return nowMonotonicMs;
        return nowMonotonicMs - delay;
    }
}

public readonly record struct RadialTriggerConfig(bool Enabled, string ControlKey, int HoldMilliseconds);

/// <summary>
/// 快捷轮盘输入状态机：右键候选暂存/短按回放/长按消费/拖动交还、Ctrl 长按、双击 Ctrl 互斥、
/// 面板会话令牌、等待释放 2 秒硬截止与本次运行右键暂停均在此集中管理，不依赖 Win32。
/// </summary>
public sealed class RadialInputStateMachine
{
    private const int PendingActionDeadlineMs = 2000;
    private const int PollIntervalMs = 50;
    private const int AuxiliaryRaceGuardMs = 30;

    private enum RightPhase
    {
        Idle,
        Candidate,
        HandbackPending,
        Delivered,
        Held,
        DiscardUntilUp
    }

    private readonly IRadialTargetProbe _probe;
    private readonly ControlHoldDetector _ctrlHold = new();
    private readonly DoubleControlDetector _doubleCtrl = new();

    private RadialTriggerConfig _config = new(false, RadialMenuItems.ControlRightMouse, RadialMenuItems.DefaultHoldMilliseconds);
    private int _dragThresholdX = 4, _dragThresholdY = 4, _jitterTolerance = 2;
    private RadialPauseReason _pauseReasons;
    private bool _searchDoubleCtrl;

    // 右键物理序列
    private RightPhase _phase = RightPhase.Idle;
    private long _sequence;
    private long _activeSeqId;
    private long _rightDownTime;
    private int _rightDownX, _rightDownY;
    private int _rightHoldMs;
    private nint _rightForeground, _rightHitWindow;
    private RadialReplayKind _pendingReplayKind = RadialReplayKind.None;
    private bool _rightRetriedUp;
    private long _lastRightHookEventMs = long.MinValue / 4;

    // 原始鼠标辅助校验
    private bool _auxAvailable;
    private bool _auxRightDown;

    // 面板/预览会话
    private long _sessionId;
    private long _activeSessionToken;
    private bool _sessionActive;
    private RadialTriggerSource _sessionSource;
    private nint _sessionTarget;
    private bool _panelVisible;
    private string? _pendingActionId;
    private long _pendingDeadline;
    private bool _pendingWaitingRelease;
    private bool _previewVisible;
    private nint _previewTarget;
    private long _epoch;

    // Ctrl 物理状态
    private int _ctrlHeldSides;
    private nint _ctrlForeground;

    // 本次运行右键接管暂停
    private volatile bool _rightPausedForSession;
    private volatile string? _rightPauseNotice;

    public RadialInputStateMachine(IRadialTargetProbe probe)
    {
        _probe = probe;
    }

    public bool RightTakeoverPaused => _rightPausedForSession;
    public string? RightPauseNotice => _rightPauseNotice;
    public bool PanelVisible => _panelVisible;
    public bool PreviewVisible => _previewVisible;
    public bool RightSequenceActive => _phase != RightPhase.Idle;
    public long CurrentGeneration => Volatile.Read(ref _epoch);
    public bool IsPaused => _pauseReasons != RadialPauseReason.None;

    /// <summary>仅当序列号与当前活动会话一致时返回 true，供 UI 丢弃过期显示/执行请求。</summary>
    public bool IsPanelSessionActive(long sequenceId) =>
        sequenceId != 0 && Volatile.Read(ref _activeSessionToken) == sequenceId;

    /// <summary>执行令牌在锁屏、禁用、切换触发方式或退出后失效。</summary>
    public bool IsExecutionAllowed(long generation) => Volatile.Read(ref _epoch) == generation;

    public bool NeedsKeyboardHook =>
        _searchDoubleCtrl || _config.Enabled || _previewVisible || _panelVisible || _sessionActive || _phase != RightPhase.Idle;

    public bool NeedsMouseHook =>
        (_config.Enabled && !_rightPausedForSession) || _previewVisible || _panelVisible || _sessionActive || _phase != RightPhase.Idle;

    public void SetSearchDoubleCtrl(bool enabled)
    {
        if (_searchDoubleCtrl == enabled) return;
        _searchDoubleCtrl = enabled;
        _doubleCtrl.Reset();
    }

    /// <summary>应用触发配置；活动中的右键序列沿用按下时的快照，配置变化只取消尚未完成的候选与面板。</summary>
    public void Configure(RadialTriggerConfig config, int dragThresholdX, int dragThresholdY, int jitterTolerance,
        List<RadialEffect> effects)
    {
        var previous = _config;
        _config = new RadialTriggerConfig(
            config.Enabled,
            RadialMenuItems.NormalizeControlKey(config.ControlKey),
            RadialMenuItems.NormalizeHoldMilliseconds(config.HoldMilliseconds));
        _dragThresholdX = Math.Max(1, dragThresholdX);
        _dragThresholdY = Math.Max(1, dragThresholdY);
        _jitterTolerance = Math.Clamp(jitterTolerance, 0, 8);

        var triggerChanged = previous.Enabled != _config.Enabled || previous.ControlKey != _config.ControlKey;
        if (triggerChanged)
        {
            Interlocked.Increment(ref _epoch);
            // 中途配置变化不得接管本轮右键：候选不补点并等待吞掉对应 Up，已显示的轮盘取消，Held 保留配对责任。
            if (_phase == RightPhase.Candidate) _phase = RightPhase.DiscardUntilUp;
            CancelPreview("config", effects);
            if (_panelVisible || _sessionActive) CancelPanelState("config", effects, closePanel: _panelVisible);
            _ctrlHold.Configure(_config.HoldMilliseconds, _config.ControlKey);
            _ctrlHold.Suppressed = IsPaused;
            _doubleCtrl.MarkCurrentChord();
        }
        else if (previous.HoldMilliseconds != _config.HoldMilliseconds)
        {
            // 长按时间变化不影响已按下右键序列的阈值快照，仅重置 Ctrl 候选。
            if (_ctrlHold.CandidateActive)
            {
                _ctrlHold.Cancel();
                _doubleCtrl.MarkCurrentChord();
            }
            _ctrlHold.Configure(_config.HoldMilliseconds, _config.ControlKey);
            _ctrlHold.Suppressed = IsPaused;
        }
        else
        {
            _ctrlHold.Suppressed = IsPaused;
        }
    }

    /// <summary>设置或解除独立的暂停原因；新增暂停时取消候选与面板，但不遗忘右键抬起配对责任。</summary>
    public void SetPause(RadialPauseReason reason, bool paused, List<RadialEffect> effects)
    {
        if (reason == RadialPauseReason.None) return;
        var before = _pauseReasons;
        if (paused) _pauseReasons |= reason;
        else _pauseReasons &= ~reason;
        _ctrlHold.Suppressed = IsPaused;
        if (paused && _pauseReasons != before) CancelForInterference(effects);
    }

    /// <summary>锁屏/解锁：取消会话并使旧令牌失效；锁屏时若右键序列未结束则状态无法确认，停止本次运行右键接管。</summary>
    public void SetLocked(bool locked, List<RadialEffect> effects)
    {
        var wasLocked = (_pauseReasons & RadialPauseReason.Lock) != 0;
        if (locked == wasLocked) return;
        if (locked)
        {
            _pauseReasons |= RadialPauseReason.Lock;
            var hadRightSequence = _phase != RightPhase.Idle;
            CancelPanelState("lock", effects, closePanel: _panelVisible);
            CancelPreview("lock", effects);
            _phase = RightPhase.Idle;
            _pendingReplayKind = RadialReplayKind.None;
            _ctrlHold.Reset();
            _doubleCtrl.Reset();
            _ctrlHeldSides = 0;
            Interlocked.Increment(ref _epoch);
            if (hadRightSequence) PauseRightForSession("锁屏后无法确认右键状态", effects);
        }
        else
        {
            _pauseReasons &= ~RadialPauseReason.Lock;
            _phase = RightPhase.Idle;
            _pendingReplayKind = RadialReplayKind.None;
            _ctrlHold.Reset();
            _doubleCtrl.Reset();
            _ctrlHeldSides = _probe.GetPressedControlSides();
            Interlocked.Increment(ref _epoch);
        }
        _ctrlHold.Suppressed = IsPaused;
    }

    /// <summary>钩子安装失败或回调异常：取消会话并使旧令牌失效，本次运行右键改为原生直通并提示一次。</summary>
    public void OnHookFault(string reason, List<RadialEffect> effects)
    {
        CancelPanelState(reason, effects, closePanel: _panelVisible);
        CancelPreview(reason, effects);
        _ctrlHold.Reset();
        _doubleCtrl.Reset();
        _ctrlHeldSides = 0;
        _phase = RightPhase.Idle;
        _pendingReplayKind = RadialReplayKind.None;
        Interlocked.Increment(ref _epoch);
        PauseRightForSession(reason, effects);
    }

    /// <summary>键盘钩子异常：清空 Ctrl 与双击残留状态，不影响已显示的右键面板配对责任。</summary>
    public void OnKeyboardFault()
    {
        _ctrlHold.Reset();
        _doubleCtrl.Reset();
        _ctrlHeldSides = _probe.GetPressedControlSides();
        _ctrlHold.Suppressed = IsPaused;
    }

    public void SetPreviewVisible(bool visible, nint target)
    {
        if (visible)
        {
            _previewVisible = true;
            _previewTarget = target;
        }
        else if (_previewVisible)
        {
            _previewVisible = false;
            _previewTarget = 0;
        }
    }

    /// <summary>UI 主动取消当前面板（透明角落点击或视图取消），由状态机统一关闭并清理待执行。</summary>
    public void OnPanelCancelRequested(long sequenceId, string reason, List<RadialEffect> effects)
    {
        if (sequenceId == 0)
        {
            CancelPreview(reason, effects);
            return;
        }
        if ((_panelVisible || _sessionActive) && sequenceId == _sessionId)
            CancelPanelState(reason, effects, closePanel: true);
    }

    /// <summary>面板选中入口：触发键仍按住则进入等待释放，否则立即执行一次；2 秒硬截止从点击确认开始计算。</summary>
    public bool OnPanelItemClicked(long sequenceId, string actionId, long timeMs, List<RadialEffect> effects)
    {
        if (!_panelVisible || !_sessionActive || sequenceId != _sessionId) return false;
        _panelVisible = false;
        if (IsTriggerHeld())
        {
            _pendingActionId = actionId;
            _pendingWaitingRelease = true;
            _pendingDeadline = timeMs + PendingActionDeadlineMs;
            return true;
        }
        var source = _sessionSource;
        var target = _sessionTarget;
        _sessionActive = false;
        _sessionId = 0;
        _pendingActionId = null;
        _pendingWaitingRelease = false;
        _pendingDeadline = 0;
        Volatile.Write(ref _activeSessionToken, 0);
        effects.Add(new RadialEffect(RadialEffectKind.ExecuteAction, sequenceId, source, target, actionId, CurrentGeneration));
        return true;
    }

    /// <summary>处理键盘事件；Ctrl 事件始终放行，仅在轮盘显示或等待释放时吞掉 Esc。</summary>
    public bool OnKey(uint virtualKey, bool extended, bool down, bool injected, long timeMs, List<RadialEffect> effects)
    {
        if (injected) return false;

        // 面板、预览显示或等待释放期间 Esc 仅关闭轮盘，不再传给前台窗口。
        if (down && virtualKey == 0x1B && (_panelVisible || _previewVisible || _pendingWaitingRelease))
        {
            if (_previewVisible) CancelPreview("escape", effects);
            else CancelPanelState("escape", effects, closePanel: _panelVisible);
            return true;
        }

        var side = ControlHoldDetector.ResolveControlSide(virtualKey, extended);
        if (side != 0)
        {
            if (down) _ctrlHeldSides |= side;
            else _ctrlHeldSides &= ~side;
        }

        // 右键候选期间任何其他按键都属于组合键：取消候选，目标可靠时补发一次 Down 交还。
        if (down && _phase == RightPhase.Candidate)
        {
            var cursor = _probe.GetCursorPosition();
            CancelRightCandidateByCombo(cursor.X, cursor.Y, effects);
        }

        var rightBusy = _phase != RightPhase.Idle;
        if (_searchDoubleCtrl)
        {
            if (!rightBusy)
            {
                if (_doubleCtrl.OnKey(virtualKey, down, unchecked((uint)timeMs)))
                    effects.Add(new RadialEffect(RadialEffectKind.ToggleSearch));
            }
            else
            {
                _doubleCtrl.ClearPending();
            }
        }

        if (_config.Enabled && !RadialMenuItems.IsMouseControl(_config.ControlKey) && !IsPaused)
        {
            var wasCandidate = _ctrlHold.CandidateActive;
            _ctrlHold.OnKey(virtualKey, extended, down, timeMs);
            // 候选建立时记录原前台，到期复核与显示都使用该快照。
            if (!wasCandidate && _ctrlHold.CandidateActive) _ctrlForeground = _probe.GetForegroundWindow();
            if (_ctrlHold.CandidateActive &&
                (_panelVisible || _previewVisible || _phase != RightPhase.Idle || _probe.IsAnyOtherMouseButtonDown()))
            {
                // 轮盘已显示、右键序列占用或正在拖动鼠标时不启动第二次触发。
                _ctrlHold.Cancel();
                _doubleCtrl.MarkCurrentChord();
            }
        }
        else if (_ctrlHold.CandidateActive)
        {
            _ctrlHold.Cancel();
            _doubleCtrl.MarkCurrentChord();
        }

        // 等待释放期间：Ctrl 触发来源以全部 Ctrl 抬起作为有效释放。
        if (_pendingWaitingRelease && _sessionSource != RadialTriggerSource.RightMouse && _ctrlHeldSides == 0)
            CompletePendingOnRelease(timeMs, effects);
        return false;
    }

    /// <summary>处理鼠标按键；返回 true 表示消费该事件（暂存的右键按下/抬起）。</summary>
    public bool OnMouseButton(RadialMouseButton button, bool down, int x, int y, bool injected, long timeMs,
        List<RadialEffect> effects)
    {
        // 注入事件（含自有回放）全程放行且不重新识别，避免递归与重复触发。
        if (injected) return false;

        if (button == RadialMouseButton.Right)
            return down ? HandleRightDown(x, y, timeMs, effects) : HandleRightUp(x, y, timeMs, effects);

        if (down)
        {
            if (_panelVisible || _previewVisible)
            {
                // 面板可见时外部点击取消，不穿透也不吞掉点击本身。
                if (!_probe.IsPointInsideRadialPanel(x, y))
                    CancelPanelOrPreview("outside-click", effects);
                return false;
            }
            if (_phase == RightPhase.Candidate)
            {
                CancelRightCandidateByCombo(x, y, effects);
                return false;
            }
            if (_ctrlHold.CandidateActive) CancelCtrlCandidateByInterference(effects);
        }
        return false;
    }

    public void OnMouseMove(int x, int y, bool injected, long timeMs, List<RadialEffect> effects)
    {
        if (injected) return;
        // Ctrl 候选期间拖动鼠标（其他键按住）属于组合操作，立即取消候选。
        if (_ctrlHold.CandidateActive && _probe.IsAnyOtherMouseButtonDown())
        {
            CancelCtrlCandidateByInterference(effects);
            return;
        }
        if (_phase != RightPhase.Candidate) return;
        var dx = Math.Abs(x - _rightDownX);
        var dy = Math.Abs(y - _rightDownY);
        // 抖动容差为 X/Y 各 2 物理像素，并限制在系统拖动阈值以内，超过即判定拖动意图。
        var limitX = Math.Max(1, Math.Min(_jitterTolerance, _dragThresholdX));
        var limitY = Math.Max(1, Math.Min(_jitterTolerance, _dragThresholdY));
        if (dx <= limitX && dy <= limitY) return;
        if (IsRightTargetReliable(x, y))
        {
            // 原命中对象仍有效：只补发一次 Down，后续移动与真实 Up 放行。
            _phase = RightPhase.HandbackPending;
            RequestReplay(RadialReplayKind.RightDownOnly, effects);
        }
        else
        {
            // 指针已跳到其他对象或目标不可信：不向新窗口补点，稍后吞掉对应 Up。
            _phase = RightPhase.DiscardUntilUp;
        }
    }

    public void OnMouseWheel(bool injected, int x, int y, long timeMs, List<RadialEffect> effects)
    {
        if (injected) return;
        if (_phase == RightPhase.Candidate)
        {
            CancelRightCandidateByCombo(x, y, effects);
            return;
        }
        if (_ctrlHold.CandidateActive) CancelCtrlCandidateByInterference(effects);
    }

    /// <summary>原始鼠标输入辅助校验：钩子漏收抬起时取消会话并使旧令牌失效；确认已释放后重新允许候选。</summary>
    public void OnAuxiliaryRightState(bool available, bool down, long timeMs, List<RadialEffect> effects)
    {
        _auxAvailable = available;
        if (!available)
        {
            _auxRightDown = false;
            return;
        }
        if (down)
        {
            _auxRightDown = true;
            return;
        }
        _auxRightDown = false;
        // 忽略与钩子抬起几乎同时到达的原始事件，避免与正常 Up 处理竞态。
        if (timeMs - _lastRightHookEventMs < AuxiliaryRaceGuardMs) return;
        if (_phase == RightPhase.Idle) return;
        CancelPanelState("aux-release", effects, closePanel: _panelVisible);
        CancelPreview("aux-release", effects);
        _phase = RightPhase.Idle;
        _pendingReplayKind = RadialReplayKind.None;
        _pendingWaitingRelease = false;
        _pendingDeadline = 0;
    }

    /// <summary>回放结果必须由协调器在 SendInput 后回传实际插入数量，不能把请求当作成功。</summary>
    public void OnReplayResult(long sequenceId, RadialReplayKind kind, int inserted, long timeMs, List<RadialEffect> effects)
    {
        if (sequenceId != _activeSeqId || _pendingReplayKind != kind) return;
        _pendingReplayKind = RadialReplayKind.None;
        switch (kind)
        {
            case RadialReplayKind.RightDownUp:
                if (inserted >= 2)
                {
                    _phase = RightPhase.Idle;
                    return;
                }
                if (inserted == 1)
                {
                    // 短按只成功插入 Down：仅在仍为原目标和同一序列时立即尝试一次配对 Up。
                    var cursor = _probe.GetCursorPosition();
                    if (!_rightRetriedUp && IsRightTargetReliable(cursor.X, cursor.Y))
                    {
                        _rightRetriedUp = true;
                        RequestReplay(RadialReplayKind.RightUpOnly, effects);
                        return;
                    }
                    _phase = RightPhase.Idle;
                    PauseRightForSession("右键回放未完整送达", effects);
                    return;
                }
                _phase = RightPhase.Idle;
                PauseRightForSession("右键回放失败", effects);
                return;
            case RadialReplayKind.RightDownOnly:
                if (inserted == 1)
                {
                    _phase = RightPhase.Delivered;
                    return;
                }
                // 补发失败：Down 未交付，后续吞掉真实 Up 并停止本会话接管。
                _phase = RightPhase.DiscardUntilUp;
                PauseRightForSession("右键回放失败", effects);
                return;
            case RadialReplayKind.RightUpOnly:
                _phase = RightPhase.Idle;
                if (inserted != 1) PauseRightForSession("右键抬起补发失败", effects);
                return;
        }
    }

    public void OnTimer(long timeMs, List<RadialEffect> effects)
    {
        // 1. 右键候选到期转为长按；目标或焦点已变则丢弃暂存 Down。
        if (_phase == RightPhase.Candidate && timeMs >= _rightDownTime + _rightHoldMs)
        {
            var cursor = _probe.GetCursorPosition();
            if (IsRightTargetReliable(cursor.X, cursor.Y))
            {
                _phase = RightPhase.Held;
                ShowPanelFromRight(effects);
            }
            else
            {
                _phase = RightPhase.DiscardUntilUp;
            }
        }

        // 2. 候选期间轮询前台与指针命中对象，焦点切换或目标销毁立即取消。
        if (_phase == RightPhase.Candidate)
        {
            var cursor = _probe.GetCursorPosition();
            if (!IsRightTargetReliable(cursor.X, cursor.Y)) _phase = RightPhase.DiscardUntilUp;
        }
        if (_ctrlHold.CandidateActive)
        {
            var fg = _probe.GetForegroundWindow();
            if (fg == 0 || fg != _ctrlForeground || !_probe.IsWindow(fg) || !_probe.IsTargetEligible(fg) || IsPaused)
            {
                _ctrlHold.Cancel();
                _doubleCtrl.MarkCurrentChord();
            }
            else if (timeMs >= _ctrlHold.CandidateStart + _ctrlHold.HoldMilliseconds)
            {
                var sameForeground = _probe.IsWindow(fg) && _probe.IsTargetEligible(fg);
                var candidateControl = _ctrlHold.CandidateControl;
                if (!IsPaused && !_probe.IsShiftAltWinDown() && !_probe.IsAnyOtherMouseButtonDown() &&
                    _ctrlHeldSides == candidateControl &&
                    _ctrlHold.TryComplete(timeMs, true, sameForeground, !IsPaused))
                {
                    // 长按成功后清除双击候选，避免随后松开 Ctrl 被当作双击搜索。
                    _doubleCtrl.MarkCurrentChord();
                    ShowPanelFromCtrl(candidateControl == ControlHoldDetector.LeftControl
                        ? RadialTriggerSource.ControlLeft : RadialTriggerSource.ControlRight, effects);
                }
                else
                {
                    _ctrlHold.Cancel();
                    _doubleCtrl.MarkCurrentChord();
                }
            }
        }

        // 3. 预览与面板会话：前台变化、目标销毁、禁用、暂停均取消。
        if (_previewVisible && _probe.GetForegroundWindow() != _previewTarget)
            CancelPreview("foreground", effects);

        if (_sessionActive)
        {
            if (!SessionMatchesConfig() || IsPaused || !IsSessionTargetValid())
            {
                CancelPanelState("session-invalid", effects, closePanel: _panelVisible);
            }
            else if (_pendingWaitingRelease && _pendingDeadline > 0 && timeMs >= _pendingDeadline)
            {
                // 2 秒硬截止到期：使令牌失效并取消待执行，绝不超时自动执行。
                CancelPanelState("timeout", effects, closePanel: _panelVisible);
            }
        }
    }

    /// <summary>返回距离下一次计时器回调的毫秒数；无待处理计时返回 null。</summary>
    public int? NextTimerDelay(long nowMs)
    {
        long? next = null;
        void Consider(long at)
        {
            if (next == null || at < next) next = at;
        }
        if (_phase == RightPhase.Candidate)
        {
            Consider(_rightDownTime + _rightHoldMs);
            Consider(nowMs + PollIntervalMs);
        }
        if (_ctrlHold.CandidateActive)
        {
            Consider(_ctrlHold.CandidateStart + _ctrlHold.HoldMilliseconds);
            Consider(nowMs + PollIntervalMs);
        }
        if (_pendingWaitingRelease && _pendingDeadline > 0)
        {
            Consider(_pendingDeadline);
            Consider(nowMs + PollIntervalMs);
        }
        if (_panelVisible || _sessionActive || _previewVisible) Consider(nowMs + PollIntervalMs);
        if (next == null) return null;
        var delay = next.Value - nowMs;
        if (delay < 1) delay = 1;
        if (delay > 1000) delay = 1000;
        return (int)delay;
    }

    private bool HandleRightDown(int x, int y, long timeMs, List<RadialEffect> effects)
    {
        _lastRightHookEventMs = timeMs;
        // 轮盘或预览显示期间，右键按外部取消规则处理，不启动第二次候选。
        if (_panelVisible || _previewVisible)
        {
            if (!_probe.IsPointInsideRadialPanel(x, y)) CancelPanelOrPreview("outside-right-click", effects);
            return false;
        }
        if (_phase != RightPhase.Idle)
        {
            // 上一轮未收到抬起（丢失 Up 或重复 Down）：先取消旧会话并使旧令牌失效。
            var releaseConfirmed = _auxAvailable && !_auxRightDown;
            CancelPanelState("duplicate-down", effects, closePanel: _panelVisible);
            _phase = RightPhase.Idle;
            _pendingReplayKind = RadialReplayKind.None;
            if (!releaseConfirmed)
            {
                // 状态无法确认：不接管本次按下，进入原生直通并提示。
                PauseRightForSession("右键抬起事件丢失", effects);
                return false;
            }
            // 已确认上一轮释放：按全新按下继续处理，不受上一轮残留状态污染。
        }
        if (!CanStartRightCandidate(x, y, out var foreground, out var hitWindow)) return false;
        if (_ctrlHold.CandidateActive) CancelCtrlCandidateByInterference(effects);

        _activeSeqId = ++_sequence;
        _rightDownTime = timeMs;
        _rightDownX = x;
        _rightDownY = y;
        _rightHoldMs = _config.HoldMilliseconds;
        _rightForeground = foreground;
        _rightHitWindow = hitWindow;
        _pendingReplayKind = RadialReplayKind.None;
        _rightRetriedUp = false;
        _phase = RightPhase.Candidate;
        return true;
    }

    private bool HandleRightUp(int x, int y, long timeMs, List<RadialEffect> effects)
    {
        _lastRightHookEventMs = timeMs;
        switch (_phase)
        {
            case RightPhase.Candidate:
            {
                // 按事件时间判定：即使延迟计时器尚未回调，Up 晚于阈值仍按长按处理，早于阈值按短按处理。
                if (timeMs - _rightDownTime >= _rightHoldMs)
                {
                    _phase = RightPhase.Idle;
                    if (IsRightTargetReliable(x, y)) ShowPanelFromRight(effects);
                    return true;
                }
                if (IsRightTargetReliable(x, y))
                {
                    // 短按：消费物理 Up，立即请求一次 Down+Up 批量回放，不等待长按时长。
                    _phase = RightPhase.HandbackPending;
                    RequestReplay(RadialReplayKind.RightDownUp, effects);
                }
                else
                {
                    // Down 未交付：丢弃暂存并消费对应 Up，不给新窗口补点。
                    _phase = RightPhase.Idle;
                }
                return true;
            }
            case RightPhase.Held:
            {
                // 长按后的物理 Up 仅结束配对，面板保留；等待释放的待执行动作在此刻只执行一次。
                _phase = RightPhase.Idle;
                if (_pendingWaitingRelease && _sessionActive && _sessionSource == RadialTriggerSource.RightMouse)
                    CompletePendingOnRelease(timeMs, effects);
                return true;
            }
            case RightPhase.Delivered:
                _phase = RightPhase.Idle;
                return false; // 补发 Down 已交付，真实 Up 必须放行
            case RightPhase.DiscardUntilUp:
                _phase = RightPhase.Idle;
                return true; // 未交付 Down，吞掉对应 Up
            default:
                return false;
        }
    }

    private bool CanStartRightCandidate(int x, int y, out nint foreground, out nint hitWindow)
    {
        foreground = 0;
        hitWindow = 0;
        if (!_config.Enabled || _config.ControlKey != RadialMenuItems.ControlRightMouse) return false;
        if (_rightPausedForSession || IsPaused) return false;
        if (_probe.IsRightButtonSwapped()) return false;
        if (_probe.IsAnyModifierDown() || _probe.IsAnyOtherMouseButtonDown()) return false;
        if (_probe.HasMouseCapture()) return false;
        foreground = _probe.GetForegroundWindow();
        hitWindow = _probe.HitTestWindow(x, y);
        if (foreground == 0 || hitWindow == 0) return false;
        if (!_probe.IsWindow(foreground) || !_probe.IsWindow(hitWindow)) return false;
        return _probe.IsTargetEligible(foreground) && _probe.IsTargetEligible(hitWindow);
    }

    private bool IsRightTargetReliable(int x, int y)
    {
        if (IsPaused || _rightPausedForSession) return false;
        if (!_probe.IsWindow(_rightForeground) || !_probe.IsWindow(_rightHitWindow)) return false;
        if (_probe.GetForegroundWindow() != _rightForeground) return false;
        if (_probe.HitTestWindow(x, y) != _rightHitWindow) return false;
        return _probe.IsTargetEligible(_rightHitWindow) && _probe.IsTargetEligible(_rightForeground);
    }

    private void CancelRightCandidateByCombo(int x, int y, List<RadialEffect> effects)
    {
        if (_phase != RightPhase.Candidate) return;
        _doubleCtrl.ClearPending();
        if (IsRightTargetReliable(x, y))
        {
            // 目标可靠：补发一次 Down 交还原生右键，其他输入不吞。
            _phase = RightPhase.HandbackPending;
            RequestReplay(RadialReplayKind.RightDownOnly, effects);
        }
        else
        {
            _phase = RightPhase.DiscardUntilUp;
        }
    }

    private void CancelCtrlCandidateByInterference(List<RadialEffect> effects)
    {
        if (_ctrlHold.CandidateActive) _ctrlHold.Cancel();
        _doubleCtrl.MarkCurrentChord();
    }

    private void CancelForInterference(List<RadialEffect> effects)
    {
        // 右键候选：丢弃暂存 Down，不补点，等待吞掉对应 Up；Held 保留配对责任。
        if (_phase == RightPhase.Candidate) _phase = RightPhase.DiscardUntilUp;
        if (_ctrlHold.CandidateActive) _ctrlHold.Cancel();
        _doubleCtrl.MarkCurrentChord();
        CancelPreview("paused", effects);
        if (_panelVisible || _sessionActive) CancelPanelState("paused", effects, closePanel: _panelVisible);
    }

    private void ShowPanelFromRight(List<RadialEffect> effects)
    {
        _sessionId = _activeSeqId;
        Volatile.Write(ref _activeSessionToken, _sessionId);
        _sessionActive = true;
        _sessionSource = RadialTriggerSource.RightMouse;
        _sessionTarget = _rightForeground;
        _panelVisible = true;
        _pendingActionId = null;
        _pendingWaitingRelease = false;
        _pendingDeadline = 0;
        effects.Add(new RadialEffect(RadialEffectKind.ShowPanel, _sessionId, _sessionSource, _sessionTarget,
            Generation: CurrentGeneration));
    }

    private void ShowPanelFromCtrl(RadialTriggerSource source, List<RadialEffect> effects)
    {
        _sessionId = ++_sequence;
        Volatile.Write(ref _activeSessionToken, _sessionId);
        _sessionActive = true;
        _sessionSource = source;
        _sessionTarget = _ctrlForeground;
        _panelVisible = true;
        _pendingActionId = null;
        _pendingWaitingRelease = false;
        _pendingDeadline = 0;
        effects.Add(new RadialEffect(RadialEffectKind.ShowPanel, _sessionId, _sessionSource, _sessionTarget,
            Generation: CurrentGeneration));
    }

    private void RequestReplay(RadialReplayKind kind, List<RadialEffect> effects)
    {
        _pendingReplayKind = kind;
        effects.Add(new RadialEffect(RadialEffectKind.ReplayRight, _activeSeqId, ReplayKind: kind));
    }

    private bool IsTriggerHeld()
    {
        // 依据会话记录的触发来源判断，不读取最新配置倒推触发键。
        return _sessionSource switch
        {
            RadialTriggerSource.RightMouse => _phase == RightPhase.Held,
            RadialTriggerSource.ControlLeft or RadialTriggerSource.ControlRight => _ctrlHeldSides != 0,
            _ => false
        };
    }

    private bool SessionMatchesConfig()
    {
        if (!_config.Enabled) return false;
        var configRight = _config.ControlKey == RadialMenuItems.ControlRightMouse;
        var sessionRight = _sessionSource == RadialTriggerSource.RightMouse;
        return configRight == sessionRight;
    }

    private bool IsSessionTargetValid()
    {
        if (_sessionTarget == 0) return false;
        var foreground = _probe.GetForegroundWindow();
        return foreground != 0 && foreground == _sessionTarget && _probe.IsWindow(_sessionTarget) &&
               _probe.IsTargetEligible(_sessionTarget);
    }

    private void CompletePendingOnRelease(long timeMs, List<RadialEffect> effects)
    {
        if (_pendingActionId == null) return;
        var actionId = _pendingActionId;
        var sequenceId = _sessionId;
        var source = _sessionSource;
        var target = _sessionTarget;
        var deadline = _pendingDeadline;
        _pendingActionId = null;
        _pendingWaitingRelease = false;
        _pendingDeadline = 0;
        _sessionActive = false;
        _sessionId = 0;
        Volatile.Write(ref _activeSessionToken, 0);
        if (timeMs >= deadline || !IsSessionTargetValid())
        {
            effects.Add(new RadialEffect(RadialEffectKind.CancelPending, sequenceId, source, target, "release-invalid"));
            return;
        }
        effects.Add(new RadialEffect(RadialEffectKind.ExecuteAction, sequenceId, source, target, actionId,
            CurrentGeneration, DeadlineMs: deadline));
    }

    private void CancelPanelState(string reason, List<RadialEffect> effects, bool closePanel)
    {
        var hadPending = _pendingActionId != null || _pendingWaitingRelease;
        var sequenceId = _sessionId;
        var source = _sessionSource;
        var target = _sessionTarget;
        _pendingActionId = null;
        _pendingWaitingRelease = false;
        _pendingDeadline = 0;
        if (closePanel && _panelVisible)
            effects.Add(new RadialEffect(RadialEffectKind.ClosePanel, sequenceId, source, target, reason));
        if (hadPending)
            effects.Add(new RadialEffect(RadialEffectKind.CancelPending, sequenceId, source, target, reason));
        _panelVisible = false;
        _sessionActive = false;
        _sessionId = 0;
        Volatile.Write(ref _activeSessionToken, 0);
    }

    private void CancelPreview(string reason, List<RadialEffect> effects)
    {
        if (!_previewVisible) return;
        _previewVisible = false;
        _previewTarget = 0;
        effects.Add(new RadialEffect(RadialEffectKind.ClosePanel, 0, Text: reason));
    }

    private void CancelPanelOrPreview(string reason, List<RadialEffect> effects)
    {
        if (_previewVisible)
        {
            CancelPreview(reason, effects);
            return;
        }
        if (_panelVisible || _sessionActive) CancelPanelState(reason, effects, closePanel: true);
        // 若右键仍按住，Held 阶段继续承担吞掉真实 Up 的配对责任；会话令牌已失效。
    }

    private void PauseRightForSession(string reason, List<RadialEffect> effects)
    {
        if (_panelVisible || _sessionActive) CancelPanelState(reason, effects, closePanel: _panelVisible);
        if (_rightPausedForSession) return;
        _rightPausedForSession = true;
        _rightPauseNotice = reason;
        Interlocked.Increment(ref _epoch);
        effects.Add(new RadialEffect(RadialEffectKind.StopRightTakeover, Text: reason));
    }
}
