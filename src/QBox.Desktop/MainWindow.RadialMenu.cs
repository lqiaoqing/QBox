using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using QBox.Core.Input;
using QBox.Core.Organization;

namespace QBox.Desktop;

public partial class MainWindow
{
    private const int WhMouseLl = 14;
    private const int WmMouseActivate = 0x0021;
    private const uint MonitorDefaultToNearest = 2;

    private RadialMenuWindow? _radialWindow;
    private List<RadialMenuEntry> _radialEntries = [];
    private nint _radialTargetWindow;
    private bool _radialPreviewMode, _radialClosing, _radialExecuting;
    private DispatcherTimer? _radialForegroundTimer;
    private DispatcherTimer? _radialCtrlTimer;
    private nint _radialMouseHook;
    private readonly MouseHookCallback _radialMouseCallback;
    private string? _radialPendingId;

    private void ApplyRadialMenuSettings()
    {
        var (order, hidden) = RadialMenuItems.Normalize(_settings.RadialMenuOrder, _settings.RadialMenuHidden);
        if (_settings.RadialMenuOrder == null || _settings.RadialMenuHidden == null ||
            !_settings.RadialMenuOrder.SequenceEqual(order) || !_settings.RadialMenuHidden.SequenceEqual(hidden))
        {
            _settings = _settings with { RadialMenuOrder = order, RadialMenuHidden = hidden };
        }
        _hotkey?.SetRadialMenu(_settings.RadialMenuEnabled, _settings.RadialMenuControlKey,
            _settings.RadialMenuHoldMilliseconds, ToggleRadialMenu);
        if (!_settings.RadialMenuEnabled && _radialWindow?.IsVisible == true) CancelRadialMenu(animate: false);
    }

    private void ToggleRadialMenu()
    {
        if (_quitting || _radialExecuting) return;
        if (_radialWindow?.IsVisible == true)
        {
            CancelRadialMenu(animate: true);
            return;
        }
        ShowRadialMenu(preview: false);
    }

    internal void ShowRadialMenuPreview() => ShowRadialMenu(preview: true);

    private void ShowRadialMenu(bool preview)
    {
        if (_quitting || _radialExecuting) return;
        if (_radialWindow?.IsVisible == true)
        {
            CancelRadialMenu(animate: true);
            return;
        }
        var entries = BuildRadialEntries();
        if (entries.Count == 0) return;
        _radialEntries = entries;
        _radialPreviewMode = preview;
        _radialClosing = false;
        // 显示前记录目标窗口，执行动作与延迟执行都以该窗口未变更为前提。
        _radialTargetWindow = GetForegroundWindow();
        _radialWindow ??= CreateRadialWindow();
        var window = _radialWindow;
        window.View.SetItems(entries);
        var placement = ComputeRadialPlacement();
        var animate = _settings.RadialMenuAnimationEnabled && SystemParameters.ClientAreaAnimation;
        var hwnd = window.ShowAt(placement.LeftPx, placement.TopPx, placement.SizeDip, placement.FitScale, placement.DpiScale, animate);
        RadialMenuTracker.Attach(hwnd);
        QBoxTheme.Current.PropertyChanged += OnRadialThemeChanged;
        InstallRadialHooks();
    }

    private RadialMenuWindow CreateRadialWindow()
    {
        var window = new RadialMenuWindow();
        window.View.RegionClicked += OnRadialRegionClicked;
        window.View.CancelRequested += () => CancelRadialMenu(animate: true);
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
            CancelRadialMenu(animate: true);
            return;
        }
        if (region == RadialMenuLayout.Outside)
        {
            CancelRadialMenu(animate: true);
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
        ExecuteRadialItem(id);
    }

    private void ExecuteRadialItem(string id)
    {
        if (_radialExecuting || _quitting) return;
        CloseRadialImmediately();
        if (IsRadialTriggerDown())
        {
            // 触发键或右键尚未松开时延后执行，松开后再核对前台窗口。
            _radialExecuting = true;
            _radialPendingId = id;
            _radialCtrlTimer ??= new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(20) };
            _radialCtrlTimer.Tick -= OnRadialCtrlWaitTick;
            _radialCtrlTimer.Tick += OnRadialCtrlWaitTick;
            _radialCtrlTimer.Start();
            return;
        }
        RunRadialItemIfAllowed(id);
    }

    private void OnRadialCtrlWaitTick(object? sender, EventArgs e)
    {
        if (_radialPendingId == null)
        {
            _radialCtrlTimer?.Stop();
            _radialExecuting = false;
            return;
        }
        if (GetForegroundWindow() != _radialTargetWindow)
        {
            CancelPendingRadial();
            return;
        }
        if (IsRadialTriggerDown()) return;
        var id = _radialPendingId;
        _radialPendingId = null;
        _radialCtrlTimer?.Stop();
        _radialExecuting = false;
        RunRadialItemIfAllowed(id);
    }

    private void CancelPendingRadial()
    {
        _radialPendingId = null;
        _radialCtrlTimer?.Stop();
        _radialExecuting = false;
    }

    private void RunRadialItemIfAllowed(string id)
    {
        if (_quitting) return;
        // 前台窗口发生变化时取消执行，避免把回贴内容投给新前台。
        if (GetForegroundWindow() != _radialTargetWindow) return;
        if (id == RadialMenuItems.Capture)
        {
            _ = RunRadialCaptureAsync();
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

    private async Task RunRadialCaptureAsync()
    {
        if (_quitting) return;
        // 等待合成器刷新，确保轮盘与投影已从屏幕移除后再进入截图。
        await Dispatcher.Yield(DispatcherPriority.Render);
        await Task.Run(() => DwmFlush());
        await Task.Delay(30);
        await Task.Run(() => DwmFlush());
        if (!_quitting) StartCapture();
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
        UninstallRadialHooks();
        if (!animate || !_settings.RadialMenuAnimationEnabled || !SystemParameters.ClientAreaAnimation)
        {
            FinishRadialClose();
            return;
        }
        window.PlayCancel(true, FinishRadialClose);
    }

    private void FinishRadialClose()
    {
        _radialWindow?.HideImmediately();
        RadialMenuTracker.Detach();
        _radialClosing = false;
        _radialPreviewMode = false;
        QBoxTheme.Current.PropertyChanged -= OnRadialThemeChanged;
        _hotkey?.SetEscapeHook(false, null);
    }

    private void CloseRadialImmediately()
    {
        UninstallRadialHooks();
        _radialWindow?.HideImmediately();
        RadialMenuTracker.Detach();
        _radialClosing = false;
        _radialPreviewMode = false;
        QBoxTheme.Current.PropertyChanged -= OnRadialThemeChanged;
        _hotkey?.SetEscapeHook(false, null);
    }

    private void InstallRadialHooks()
    {
        UninstallRadialHooks();
        _radialMouseHook = SetWindowsHookExW(WhMouseLl, _radialMouseCallback, GetModuleHandleW(null), 0);
        _radialForegroundTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(80) };
        _radialForegroundTimer.Tick += OnRadialForegroundTick;
        _radialForegroundTimer.Start();
        _hotkey?.SetEscapeHook(true, () => CancelRadialMenu(animate: true));
    }

    private void UninstallRadialHooks()
    {
        if (_radialMouseHook != 0)
        {
            UnhookWindowsHookEx(_radialMouseHook);
            _radialMouseHook = 0;
        }
        if (_radialForegroundTimer != null)
        {
            _radialForegroundTimer.Stop();
            _radialForegroundTimer.Tick -= OnRadialForegroundTick;
            _radialForegroundTimer = null;
        }
    }

    private nint OnRadialMouseHook(int code, nint message, nint data)
    {
        if (code >= 0 && (message == 0x0201 || message == 0x0204 || message == 0x0207) &&
            _radialWindow?.IsVisible == true && !_radialClosing)
        {
            var x = Marshal.ReadInt32(data, 0);
            var y = Marshal.ReadInt32(data, 4);
            if (!RadialMenuTracker.ContainsScreenPoint(x, y))
                Dispatcher.BeginInvoke(() =>
                {
                    if (_radialWindow?.IsVisible == true && !_radialClosing) CancelRadialMenu(animate: true);
                });
        }
        return CallNextHookEx(_radialMouseHook, code, message, data);
    }

    private void OnRadialForegroundTick(object? sender, EventArgs e)
    {
        if (_radialWindow?.IsVisible != true || _radialClosing) return;
        if (GetForegroundWindow() != _radialTargetWindow) CancelRadialMenu(animate: true);
    }

    private void OnRadialThemeChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) =>
        _radialWindow?.View.InvalidateVisual();

    private void ShutdownRadialMenu()
    {
        CancelPendingRadial();
        UninstallRadialHooks();
        _radialWindow?.Close();
        _radialWindow = null;
        RadialMenuTracker.Detach();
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

    private bool IsRadialTriggerDown() =>
        RadialMenuItems.IsMouseControl(_settings.RadialMenuControlKey)
            ? (GetAsyncKeyState(0x02) & 0x8000) != 0
            : (GetAsyncKeyState(0xa2) & 0x8000) != 0 || (GetAsyncKeyState(0xa3) & 0x8000) != 0 || (GetAsyncKeyState(0x11) & 0x8000) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);
}
