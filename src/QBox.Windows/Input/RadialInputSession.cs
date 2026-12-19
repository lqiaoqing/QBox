using QBox.Core.Input;

namespace QBox.Windows.Input;

/// <summary>
/// 协调器事件处理核心：把状态机输出效果按序分发给回放器与界面通知。
/// 独立线程钩子回调与自动化检查共用这一路径，回放结果必须回传状态机而非视为成功。
/// </summary>
internal sealed class RadialInputSession
{
    private readonly IRadialTargetProbe _probe;
    private readonly Func<RadialReplayKind, int> _replay;
    private readonly Action<RadialEffect> _effectSink;
    private readonly Action<string>? _trace;
    private readonly List<RadialEffect> _work = new(16);
    private bool _draining;

    public RadialInputSession(IRadialTargetProbe probe, Func<RadialReplayKind, int> replay,
        Action<RadialEffect> effectSink, Action<string>? trace = null)
    {
        _probe = probe;
        _replay = replay;
        _effectSink = effectSink;
        _trace = trace;
        Machine = new RadialInputStateMachine(probe);
    }

    public RadialInputStateMachine Machine { get; }

    public void Configure(bool enabled, string? controlKey, int holdMilliseconds, int dragThresholdX, int dragThresholdY,
        int jitterTolerance = 8)
    {
        var x = dragThresholdX > 0 ? dragThresholdX : 4;
        var y = dragThresholdY > 0 ? dragThresholdY : 4;
        var work = Begin();
        Machine.Configure(new RadialTriggerConfig(enabled, controlKey ?? RadialMenuItems.DefaultControlKey, holdMilliseconds),
            x, y, jitterTolerance, work);
        Drain(work, RadialClock.MonotonicNowMs);
    }

    public void SetSearchDoubleCtrl(bool enabled) => Machine.SetSearchDoubleCtrl(enabled);

    public void SetPause(RadialPauseReason reason, bool paused)
    {
        var work = Begin();
        Machine.SetPause(reason, paused, work);
        Drain(work, RadialClock.MonotonicNowMs);
    }

    public void SetSessionLocked(bool locked)
    {
        var work = Begin();
        Machine.SetLocked(locked, work);
        Drain(work, RadialClock.MonotonicNowMs);
    }

    public void SetPreviewVisible(bool visible, nint target)
    {
        Machine.SetPreviewVisible(visible, target);
    }

    public void CancelPanelRequested(long sequenceId, string reason)
    {
        var work = Begin();
        Machine.OnPanelCancelRequested(sequenceId, reason, work);
        Drain(work, RadialClock.MonotonicNowMs);
    }

    public void SelectRadialItem(long sequenceId, string actionId, long timeMs)
    {
        var work = Begin();
        Machine.OnPanelItemClicked(sequenceId, actionId, timeMs, work);
        Drain(work, timeMs);
    }

    public bool HandleKey(uint virtualKey, bool extended, bool down, bool injected, long timeMs)
    {
        var work = Begin();
        var swallow = Machine.OnKey(virtualKey, extended, down, injected, timeMs, work);
        Drain(work, timeMs);
        return swallow;
    }

    public bool HandleMouseButton(RadialMouseButton button, bool down, int x, int y, bool injected, long timeMs)
    {
        var work = Begin();
        var swallow = Machine.OnMouseButton(button, down, x, y, injected, timeMs, work);
        Drain(work, timeMs);
        return swallow;
    }

    public void HandleMouseMove(int x, int y, bool injected, long timeMs)
    {
        var work = Begin();
        Machine.OnMouseMove(x, y, injected, timeMs, work);
        Drain(work, timeMs);
    }

    public void HandleMouseWheel(bool injected, int x, int y, long timeMs)
    {
        var work = Begin();
        Machine.OnMouseWheel(injected, x, y, timeMs, work);
        Drain(work, timeMs);
    }

    public void HandleTimer(long timeMs)
    {
        var work = Begin();
        Machine.OnTimer(timeMs, work);
        Drain(work, timeMs);
    }

    public void HandleRawRightState(bool available, bool down, long timeMs, nint device = 0)
    {
        var work = Begin();
        Machine.OnAuxiliaryRightState(available, down, timeMs, work, device);
        Drain(work, timeMs);
    }

    public void HandleHookFault(string reason)
    {
        var work = Begin();
        Machine.OnHookFault(reason, work);
        Drain(work, RadialClock.MonotonicNowMs);
    }

    public void HandleMouseHookFault(string reason)
    {
        var work = Begin();
        Machine.OnMouseHookFault(reason, work);
        Drain(work, RadialClock.MonotonicNowMs);
    }

    public void HandleKeyboardFault() => Machine.OnKeyboardFault();

    public int? NextTimerDelay(long nowMs) => Machine.NextTimerDelay(nowMs);

    private List<RadialEffect> Begin()
    {
        // 回放或通知回调若意外重入，使用独立列表，避免清空外层尚未处理完的效果。
        var work = _draining ? new List<RadialEffect>(4) : _work;
        work.Clear();
        return work;
    }

    private void Drain(List<RadialEffect> work, long timeMs)
    {
        var wasDraining = _draining;
        _draining = true;
        try
        {
            // 回放结果可能追加一次配对补发或降级通知，按索引继续处理新追加效果并限制最大深度。
            var guard = 0;
            for (var index = 0; index < work.Count && guard < 64; index++, guard++)
            {
                var effect = work[index];
                if (effect.Kind == RadialEffectKind.ReplayRight)
                {
                    var inserted = _replay(effect.ReplayKind);
                    _trace?.Invoke($"seq={effect.SequenceId} replay={effect.ReplayKind} inserted={inserted}");
                    Machine.OnReplayResult(effect.SequenceId, effect.ReplayKind, inserted, timeMs, work);
                    continue;
                }
                _effectSink(effect);
            }
        }
        finally
        {
            _draining = wasDraining;
            work.Clear();
        }
    }
}
