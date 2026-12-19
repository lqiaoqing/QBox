using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using QBox.Core.Input;
using QBox.Core.Organization;

namespace QBox.Desktop;

public partial class MainWindow
{
    private const uint MonitorDefaultToNearest = 2;

    private RadialMenuWindow? _radialWindow;
    private List<RadialMenuEntry> _radialEntries = [];
    private nint _radialTargetWindow;
    private long _radialSessionId;
    private bool _radialPreviewMode, _radialClosing;
    private TextBlock? _radialPauseNote;

    private void ApplyRadialMenuSettings()
    {
        var (order, hidden) = RadialMenuItems.Normalize(_settings.RadialMenuOrder, _settings.RadialMenuHidden);
        if (_settings.RadialMenuOrder == null || _settings.RadialMenuHidden == null ||
            !_settings.RadialMenuOrder.SequenceEqual(order) || !_settings.RadialMenuHidden.SequenceEqual(hidden))
        {
            _settings = _settings with { RadialMenuOrder = order, RadialMenuHidden = hidden };
        }
        _hotkey?.SetRadialMenu(_settings.RadialMenuEnabled, _settings.RadialMenuControlKey,
            _settings.RadialMenuHoldMilliseconds);
        if (!_settings.RadialMenuEnabled && _radialWindow?.IsVisible == true)
        {
            if (_radialPreviewMode) _hotkey?.SetRadialPreviewVisible(false);
            CancelRadialMenu(animate: false);
        }
    }

    /// <summary>协调器输入线程投递效果的统一入口：切换到 UI 线程处理，保持效果顺序且不阻塞输入线程。</summary>
    private void DispatchRadialEffect(RadialEffect effect)
    {
        if (_quitting) return;
        var dispatcher = Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
        dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => OnRadialEffect(effect)));
    }

    private void OnRadialEffect(RadialEffect effect)
    {
        if (_quitting) return;
        switch (effect.Kind)
        {
            case RadialEffectKind.ShowPanel:
                ShowRadialPanel(effect.SequenceId, effect.TargetWindow);
                break;
            case RadialEffectKind.ClosePanel:
                if (effect.SequenceId == 0)
                {
                    if (_radialPreviewMode) CancelRadialMenu(animate: true);
                }
                else if (_radialSessionId == effect.SequenceId)
                {
                    CancelRadialMenu(animate: true);
                }
                break;
            case RadialEffectKind.ExecuteAction:
                RunRadialAction(effect);
                break;
            case RadialEffectKind.CancelPending:
                // 等待释放被取消：面板已隐藏，无需保留任何待执行状态。
                break;
            case RadialEffectKind.ToggleSearch:
                ToggleSearch();
                break;
            case RadialEffectKind.StopRightTakeover:
                UpdateRadialPauseNote();
                _tray?.ShowBalloonTip(6000, "QBox 快捷轮盘", RadialPauseMessage(effect.Text),
                    System.Windows.Forms.ToolTipIcon.Warning);
                break;
        }
    }

    internal void ShowRadialMenuPreview()
    {
        if (_quitting) return;
        if (_radialWindow?.IsVisible == true)
        {
            if (_radialPreviewMode) CloseRadialPreview();
            return;
        }
        var entries = BuildRadialEntries();
        if (entries.Count == 0) return;
        _radialEntries = entries;
        _radialPreviewMode = true;
        _radialClosing = false;
        _radialSessionId = 0;
        _radialTargetWindow = GetForegroundWindow();
        _radialWindow ??= CreateRadialWindow();
        var window = _radialWindow;
        window.View.SetItems(entries);
        var placement = ComputeRadialPlacement();
        var animate = _settings.RadialMenuAnimationEnabled && SystemParameters.ClientAreaAnimation;
        var hwnd = window.ShowAt(placement.LeftPx, placement.TopPx, placement.SizeDip, placement.FitScale, placement.DpiScale, animate);
        RadialMenuTracker.Attach(hwnd);
        QBoxTheme.Current.PropertyChanged += OnRadialThemeChanged;
        _hotkey?.SetRadialPreviewVisible(true);
    }

    private void ShowRadialPanel(long sequenceId, nint targetWindow)
    {
        if (_quitting) return;
        // 过期显示请求（目标已变或会话已取消）直接丢弃，避免弹出旧轮盘。
        if (_hotkey?.IsRadialPanelActive(sequenceId) != true) return;
        if (GetForegroundWindow() != targetWindow)
        {
            _hotkey?.CancelRadialPanel(sequenceId, "foreground-changed");
            return;
        }
        if (_radialWindow?.IsVisible == true)
        {
            if (!_radialClosing) return;
            FinishRadialClose();
        }
        var entries = BuildRadialEntries();
        if (entries.Count == 0) return;
        _radialEntries = entries;
        _radialSessionId = sequenceId;
        _radialPreviewMode = false;
        _radialClosing = false;
        _radialTargetWindow = targetWindow;
        _radialWindow ??= CreateRadialWindow();
        var window = _radialWindow;
        window.View.SetItems(entries);
        var placement = ComputeRadialPlacement();
        var animate = _settings.RadialMenuAnimationEnabled && SystemParameters.ClientAreaAnimation;
        var hwnd = window.ShowAt(placement.LeftPx, placement.TopPx, placement.SizeDip, placement.FitScale, placement.DpiScale, animate);
        RadialMenuTracker.Attach(hwnd);
        QBoxTheme.Current.PropertyChanged += OnRadialThemeChanged;
    }

    private RadialMenuWindow CreateRadialWindow()
    {
        var window = new RadialMenuWindow();
        window.View.RegionClicked += OnRadialRegionClicked;
        window.View.CancelRequested += OnRadialCancelRequested;
        return window;
    }

    private List<RadialMenuEntry> BuildRadialEntries()
    {
        var visible = RadialMenuItems.VisibleIds(_settings.RadialMenuOrder, _settings.RadialMenuHidden);
        var entries = new List<RadialMenuEntry>(visible.Length);
        foreach (var id in visible)
        {
            var (label, icon) = RadialMenuVisuals.Describe(id);
            if (id == RadialMenuItems.Desktop)
                label = DesktopOrganization.ArrangementActive ? "恢复桌面" : "桌面整理";
            var (enabled, reason) = RadialAvailability(id);
            entries.Add(new RadialMenuEntry(id, label, icon, enabled, reason));
        }
        return entries;
    }

    private (bool Enabled, string? Reason) RadialAvailability(string id) => id switch
    {
        RadialMenuItems.Clipboard => _clipboard != null ? (true, null) : (false, "剪贴板尚未就绪"),
        RadialMenuItems.Capture => _capture != null ? (true, null) : (false, "截图尚未就绪"),
        RadialMenuItems.Pin => _capture != null ? (true, null) : (false, "贴图尚未就绪"),
        RadialMenuItems.Translate => _translation != null ? (true, null) : (false, "翻译尚未就绪"),
        RadialMenuItems.Notes => _notes != null ? (true, null) : (false, "速记尚未就绪"),
        _ => (true, null)
    };

    private void OnRadialRegionClicked(int region)
    {
        if (_radialPreviewMode)
        {
            // 预览只展示，不执行任何真实命令。
            CloseRadialPreview();
            return;
        }
        if (region == RadialMenuLayout.Outside)
        {
            _hotkey?.CancelRadialPanel(_radialSessionId, "outside");
            return;
        }
        string? id;
        if (region == RadialMenuLayout.Hub) id = "workbench";
        else
        {
            if (region < 0 || region >= _radialEntries.Count) return;
            var entry = _radialEntries[region];
            if (!entry.Enabled) return;
            id = entry.Id;
        }
        var sessionId = _radialSessionId;
        // 左键在同一区域按下并抬起确认后立即隐藏面板，再交由协调器决定立即执行或等待触发键释放。
        CloseRadialImmediately();
        _hotkey?.SelectRadialItem(sessionId, id);
    }

    private void OnRadialCancelRequested()
    {
        if (_radialPreviewMode)
        {
            CloseRadialPreview();
            return;
        }
        _hotkey?.CancelRadialPanel(_radialSessionId, "cancel-requested");
    }

    private void CloseRadialPreview()
    {
        _hotkey?.SetRadialPreviewVisible(false);
        CancelRadialMenu(animate: true);
    }

    private void RunRadialAction(RadialEffect effect)
    {
        var id = effect.Text;
        if (_quitting || id == null) return;
        // 执行令牌在锁屏、禁用、切换触发方式或退出后失效。
        if (_hotkey?.IsRadialExecutionAllowed(effect.Generation) != true) return;
        // 等待释放产生的执行受 2 秒硬截止约束，UI 阻塞恢复后仍需再次检查截止时间。
        if (RadialClock.MonotonicNowMs >= effect.DeadlineMs) return;
        // 前台窗口发生变化时取消执行，避免把动作投给新前台。
        if (GetForegroundWindow() != effect.TargetWindow) return;
        if (id == RadialMenuItems.Capture)
        {
            _ = RunRadialCaptureAsync(effect);
            return;
        }
        switch (id)
        {
            case RadialMenuItems.Search: ToggleSearch(); break;
            case RadialMenuItems.Clipboard: ToggleClipboard(); break;
            case RadialMenuItems.Pin: PinFromClipboard(); break;
            case RadialMenuItems.Translate: ToggleTranslation(); break;
            case RadialMenuItems.Notes: ToggleNotes(); break;
            case RadialMenuItems.Desktop: DesktopOrganization.ToggleArrangement(); break;
            case RadialMenuItems.Settings: ShowSettingsPage(); break;
            case "workbench": ShowWorkbench(); break;
        }
    }

    private async Task RunRadialCaptureAsync(RadialEffect effect)
    {
        if (_quitting) return;
        // 等待合成器刷新，确保轮盘与投影已从屏幕移除后再进入截图。
        await Dispatcher.Yield(DispatcherPriority.Render);
        await Task.Run(() => DwmFlush());
        await Task.Delay(30);
        await Task.Run(() => DwmFlush());
        if (_quitting) return;
        // 异步等待后再次核验会话令牌与前台目标，避免切前台或锁屏后误启动截图。
        if (_hotkey?.IsRadialExecutionAllowed(effect.Generation) != true) return;
        if (GetForegroundWindow() != effect.TargetWindow) return;
        StartCapture();
    }

    internal void ShowSettingsPage()
    {
        _settingsCategory = SettingsCategory.General;
        ShowWorkbenchPage("Settings");
    }

    private void CancelRadialMenu(bool animate)
    {
        var window = _radialWindow;
        if (window == null || !window.IsVisible || _radialClosing) return;
        _radialClosing = true;
        // 指针仍在轮盘上时直接隐藏，防止下一次按下命中即将消失的动画窗口。
        var cursor = System.Windows.Forms.Cursor.Position;
        if (!animate || !_settings.RadialMenuAnimationEnabled || !SystemParameters.ClientAreaAnimation ||
            RadialMenuTracker.ContainsScreenPoint(cursor.X, cursor.Y))
        {
            FinishRadialClose();
            return;
        }
        window.PlayCancel(true, FinishRadialClose);
    }

    private void FinishRadialClose()
    {
        // 迟到的取消动画回调不得隐藏已重新显示的新面板。
        if (!_radialClosing) return;
        _radialWindow?.HideImmediately();
        RadialMenuTracker.Detach();
        _hotkey?.RadialPanelHidden();
        _radialClosing = false;
        _radialPreviewMode = false;
        _radialSessionId = 0;
        QBoxTheme.Current.PropertyChanged -= OnRadialThemeChanged;
        TryShowPendingUpdatePrompt();
    }

    private void CloseRadialImmediately()
    {
        _radialWindow?.HideImmediately();
        RadialMenuTracker.Detach();
        _hotkey?.RadialPanelHidden();
        _radialClosing = false;
        _radialPreviewMode = false;
        _radialSessionId = 0;
        QBoxTheme.Current.PropertyChanged -= OnRadialThemeChanged;
        TryShowPendingUpdatePrompt();
    }

    private void OnRadialThemeChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) =>
        _radialWindow?.View.InvalidateVisual();

    private void ShutdownRadialMenu()
    {
        _radialWindow?.Close();
        _radialWindow = null;
        RadialMenuTracker.Detach();
        _radialClosing = false;
        _radialPreviewMode = false;
        _radialSessionId = 0;
        QBoxTheme.Current.PropertyChanged -= OnRadialThemeChanged;
    }

    /// <summary>本次运行右键暂停提示；双触发模式明确说明 Ctrl 长按仍可使用。</summary>
    private string RadialPauseMessage(string? reason)
    {
        var dual = RadialMenuItems.SupportsControlTrigger(_settings.RadialMenuControlKey) &&
                   RadialMenuItems.SupportsRightMouseTrigger(_settings.RadialMenuControlKey);
        var tail = dual ? "Ctrl 长按仍可使用，重启 QBox 后可重新启用右键。" : "重启 QBox 后可重新启用。";
        return "本次运行中右键轮盘已暂停：" + (reason ?? "无法确认右键状态") + "。右键已恢复原生行为，" + tail;
    }

    /// <summary>更新设置页「快捷轮盘」分组中本次运行右键暂停提示。</summary>
    private void UpdateRadialPauseNote()
    {
        var note = _radialPauseNote;
        if (note == null) return;
        var paused = _hotkey?.RightTakeoverPaused == true;
        note.Text = paused ? RadialPauseMessage(_hotkey?.RightPauseNotice) : "";
        note.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
    }

    private readonly record struct RadialPlacement(double LeftPx, double TopPx, double SizeDip, double FitScale, double DpiScale);

    private static RadialPlacement ComputeRadialPlacement()
    {
        var cursor = System.Windows.Forms.Cursor.Position;
        var screen = System.Windows.Forms.Screen.FromPoint(cursor);
        var area = screen.WorkingArea;
        var dpiScale = MonitorDpiScale(cursor);
        var availableWidth = area.Width / dpiScale;
        var availableHeight = area.Height / dpiScale;
        // 小屏等比缩小，并为阴影保留边界。
        var fit = Math.Min(1.0, Math.Min((availableWidth - 8) / RadialMenuView.BaseSize, (availableHeight - 8) / RadialMenuView.BaseSize));
        fit = Math.Max(0.1, fit);
        var sizeDip = RadialMenuView.BaseSize * fit;
        var sizePx = sizeDip * dpiScale;
        var left = area.Left + (area.Width - sizePx) / 2.0;
        var top = area.Top + (area.Height - sizePx) / 2.0;
        return new(left, top, sizeDip, fit, dpiScale);
    }

    private static double MonitorDpiScale(System.Drawing.Point cursor)
    {
        try
        {
            var monitor = MonitorFromPoint(new NativePoint { X = cursor.X, Y = cursor.Y }, MonitorDefaultToNearest);
            if (monitor != 0 && GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX > 0)
                return dpiX / 96.0;
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return 1.0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);
}
