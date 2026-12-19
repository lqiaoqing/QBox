using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using QBox.Core.Updates;

namespace QBox.Desktop;

public partial class MainWindow
{
    private UpdateNotesWindow? _updateNotesWindow;
    private ProductUpdateInfo? _pendingUpdatePrompt;
    private DispatcherTimer? _updatePromptTimer;

    /// <summary>后台检测到更新后按策略排队提醒；每个更高正式版本自动弹出一次。</summary>
    private void HandleBackgroundUpdatePrompt(ProductUpdateInfo? latest)
    {
        if (_quitting) return;
        if (latest == null || latest.Version <= InstalledProductVersion)
        {
            ClearPendingUpdatePrompt();
            DismissObsoleteUpdateNotes();
            return;
        }
        if (!UpdatePromptPolicy.ShouldAutoPrompt(InstalledProductVersion, latest.Version,
                _settings.LastPromptedUpdateVersion)) return;
        QueueUpdatePrompt(latest);
    }

    private void QueueUpdatePrompt(ProductUpdateInfo update)
    {
        _pendingUpdatePrompt = update;
        if (_updatePromptTimer == null)
        {
            _updatePromptTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(1.5)
            };
            _updatePromptTimer.Tick += (_, _) => TryShowPendingUpdatePrompt();
        }
        _updatePromptTimer.Start();
        TryShowPendingUpdatePrompt();
    }

    /// <summary>忙碌状态结束后尝试展示待提醒的更新弹窗；锁屏、全屏、截图、轮盘、录键与模态操作期间继续延迟。</summary>
    internal void TryShowPendingUpdatePrompt()
    {
        if (_pendingUpdatePrompt == null)
        {
            _updatePromptTimer?.Stop();
            return;
        }
        if (_quitting)
        {
            ClearPendingUpdatePrompt();
            return;
        }
        if (UpdatePromptPolicy.IsBlocked(CurrentUpdatePromptBlockers())) return;
        var update = _pendingUpdatePrompt;
        _pendingUpdatePrompt = null;
        _updatePromptTimer?.Stop();
        ShowUpdateNotes(update, manual: false);
    }

    /// <summary>显示或激活更新说明弹窗；同一时间只保留一个弹窗，手动检查可重新打开并激活到前台。</summary>
    internal void ShowUpdateNotes(ProductUpdateInfo update, bool manual)
    {
        if (_quitting) return;
        if (_updateNotesWindow is { IsVisible: true } existing)
        {
            if (existing.UpdateVersion == update.Version)
            {
                if (manual) existing.ActivateFromUser();
                return;
            }
            // 检测到更高的新版本时关闭旧说明弹窗，改为展示新版本内容。
            existing.Close();
            _updateNotesWindow = null;
        }
        UpdateNotesWindow? window = null;
        window = new UpdateNotesWindow(update, InstalledProductVersion, GetUpdateDialogState,
            () => _ = RunProductUpdateAsync(),
            uri => OpenProductLink(uri.ToString()),
            () => { if (ReferenceEquals(_updateNotesWindow, window)) _updateNotesWindow = null; });
        _updateNotesWindow = window;
        try
        {
            window.ShowActivated = manual;
            window.Show();
            if (window.Visibility != Visibility.Visible)
            {
                _updateNotesWindow = null;
                return;
            }
            if (manual) window.ActivateFromUser();
            else window.BringToFrontWithoutActivation();
            // 仅在弹窗实际成功显示后记录版本号，避免显示失败导致后续不再提醒。
            RecordPromptedUpdateVersion(update.Version);
        }
        catch (Exception error)
        {
            _store.Log(error);
            _updateNotesWindow = null;
            try { window.Close(); }
            catch { /* 退出或资源异常时忽略关闭错误 */ }
        }
    }

    private UpdateDialogState GetUpdateDialogState() =>
        new(_productUpdatePhase, _productUpdatePercent, _productUpdateStatus);

    private void RecordPromptedUpdateVersion(Version version)
    {
        var text = version.ToString();
        if (string.Equals(_settings.LastPromptedUpdateVersion, text, StringComparison.Ordinal)) return;
        _settings = _settings with { LastPromptedUpdateVersion = text };
        SaveSettings();
    }

    private UpdatePromptBlockers CurrentUpdatePromptBlockers()
    {
        var blockers = UpdatePromptBlockers.None;
        if (_hotkey?.SessionLocked == true) blockers |= UpdatePromptBlockers.Locked;
        if (_capture?.HasActiveOverlay == true) blockers |= UpdatePromptBlockers.Screenshot;
        if (_radialWindow?.IsVisible == true || _radialPreviewMode) blockers |= UpdatePromptBlockers.RadialMenu;
        if (_hotkeyCaptureHandler != null) blockers |= UpdatePromptBlockers.HotkeyCapture;
        if (IsForegroundFullscreen()) blockers |= UpdatePromptBlockers.FullScreen;
        if (IsModalOperationActive()) blockers |= UpdatePromptBlockers.ModalOperation;
        return blockers;
    }

    private bool IsModalOperationActive()
    {
        if (!IsEnabled) return true;
        var windows = Application.Current?.Windows;
        if (windows != null)
        {
            foreach (Window window in windows)
            {
                if (!window.IsVisible || ReferenceEquals(window, this) || ReferenceEquals(window, _updateNotesWindow)) continue;
                // 带 Owner 的对话框处于激活状态时视为已有模态操作。
                if (window.Owner != null && window.IsActive) return true;
            }
        }
        var foreground = GetForegroundWindow();
        if (foreground == 0 || foreground == new WindowInteropHelper(this).Handle) return false;
        GetWindowThreadProcessId(foreground, out var processId);
        if (processId != (uint)Environment.ProcessId) return false;
        return GetWindowClassName(foreground) == "#32770";
    }

    private static bool IsForegroundFullscreen()
    {
        var foreground = GetForegroundWindow();
        if (foreground == 0 || !IsWindowVisible(foreground) || IsIconic(foreground)) return false;
        GetWindowThreadProcessId(foreground, out var processId);
        if (processId == (uint)Environment.ProcessId) return false;
        var className = GetWindowClassName(foreground);
        if (!GetWindowRect(foreground, out var rect)) return false;
        var monitor = MonitorFromWindow(foreground, 2);
        if (monitor == 0) return false;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(monitor, ref info)) return false;
        return UpdatePromptPolicy.IsFullscreenWindow(
            new(rect.Left, rect.Top, rect.Right, rect.Bottom),
            new(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom), className);
    }

    private void DismissObsoleteUpdateNotes()
    {
        if (_updateNotesWindow is not { IsVisible: true } window) return;
        if (_productUpdate != null || _productUpdateRunning) return;
        window.Close();
    }

    private void ClearPendingUpdatePrompt()
    {
        _pendingUpdatePrompt = null;
        _updatePromptTimer?.Stop();
    }

    /// <summary>用户退出 QBox 时取消尚未展示的提醒并关闭弹窗。</summary>
    internal void ShutdownUpdatePrompt()
    {
        ClearPendingUpdatePrompt();
        var window = _updateNotesWindow;
        _updateNotesWindow = null;
        if (window == null) return;
        try { window.Close(); }
        catch { /* 退出路径忽略关闭错误 */ }
    }

    private static string GetWindowClassName(nint hwnd)
    {
        var buffer = new char[128];
        var length = GetClassNameW(hwnd, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : "";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hwnd, [Out] char[] className, int maxCount);
}
