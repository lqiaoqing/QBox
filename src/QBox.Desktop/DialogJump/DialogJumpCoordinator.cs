using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using QBox.Core.DialogJump;
using QBox.Core.Search;
using QBox.Windows.DialogJump;

namespace QBox.Desktop.DialogJump;

/// <summary>
/// 协调系统文件对话框探测、上下文专属 Ctrl+G 热键（不占用其他软件快捷键）、
/// 底部吸附轻条以及与主窗口双击 Ctrl 搜索的联动跳转。
/// </summary>
internal sealed class DialogJumpCoordinator : IDisposable
{
    private const int DialogJumpHotkeyId = 0x5199;
    private const int WmHotkey = 0x0312;

    private readonly Window _hostWindow;
    private readonly nint _hostHandle;
    private readonly HwndSource _hostSource;
    private readonly Dispatcher _dispatcher;
    private readonly DialogJumpStore _store;
    private readonly FileDialogDetector _detector;
    private readonly Func<string, FileDialogKind, int, CancellationToken, Task<IReadOnlyList<SearchHit>>> _searchProvider;
    private readonly Func<bool> _isIndexReady;
    private readonly Action<Exception> _log;

    private DialogJumpBarWindow? _bar;
    private DialogJumpTarget? _activeTarget;
    private nint _dismissedDialogHandle;
    private string? _lastTopExplorerFolder;
    private bool _enabled;
    private bool _showBar;
    private string _hotkeySetting = DesktopDefaults.DialogJumpHotkey;
    private DialogJumpFileAction _fileAction = DialogJumpFileAction.FillOnly;
    private bool _hotkeyRegistered;
    private bool _jumping;
    private bool _disposed;

    public DialogJumpCoordinator(
        Window hostWindow,
        string stateDirectory,
        Func<string, FileDialogKind, int, CancellationToken, Task<IReadOnlyList<SearchHit>>> searchProvider,
        Func<bool> isIndexReady,
        Action<Exception> log)
    {
        _hostWindow = hostWindow;
        _dispatcher = hostWindow.Dispatcher;
        _hostHandle = new WindowInteropHelper(hostWindow).EnsureHandle();
        _hostSource = HwndSource.FromHwnd(_hostHandle)!;
        _store = new DialogJumpStore(stateDirectory);
        _searchProvider = searchProvider;
        _isIndexReady = isIndexReady;
        _log = log;

        _detector = new FileDialogDetector(IsCompanionWindow);
        _detector.DialogActivated += target => _dispatcher.BeginInvoke(() => OnDialogActivated(target));
        _detector.DialogBoundsChanged += (hwnd, bounds) => _dispatcher.BeginInvoke(() => OnDialogBoundsChanged(hwnd, bounds));
        _detector.DialogDeactivated += hwnd => _dispatcher.BeginInvoke(() => OnDialogDeactivated(hwnd));
        _detector.DialogClosed += hwnd => _dispatcher.BeginInvoke(() => OnDialogClosed(hwnd));

        _hostSource.AddHook(WndProcHook);
    }

    public string HotkeyDisplay => HotkeyRegistration.FormatClipboardDisplay(_hotkeySetting);

    public void Configure(bool enabled, bool showBar, string hotkeySetting, string fileActionSetting)
    {
        _enabled = enabled;
        _showBar = showBar;
        _hotkeySetting = hotkeySetting ?? "";
        _fileAction = DialogJumpRules.ParseFileAction(fileActionSetting);

        _bar?.UpdatePreferences(
            string.IsNullOrWhiteSpace(_hotkeySetting) ? "" : HotkeyRegistration.FormatClipboardDisplay(_hotkeySetting),
            _fileAction);

        if (!_enabled)
        {
            UnregisterContextHotkey();
            _detector.Stop();
            _activeTarget = null;
            _bar?.HideBar();
            return;
        }

        _detector.Start();
        if (_activeTarget != null)
        {
            SyncContextHotkey(active: true);
            if (_showBar && _dismissedDialogHandle != _activeTarget.Handle)
                EnsureBarShown(_activeTarget);
            else if (!_showBar)
                _bar?.HideBar();
        }
    }

    /// <summary>
    /// 在双击 Ctrl 唤起 QBox 快捷搜索瞬间，捕获当前前台是否处于可跳转的系统文件对话框。
    /// </summary>
    public DialogJumpTarget? TryCaptureActiveDialogForMainSearch()
    {
        if (!_enabled || _disposed) return null;

        DialogJumpTarget? captured = null;
        var foreground = GetForegroundWindow();
        if (foreground != 0)
        {
            if (IsCompanionWindow(foreground))
                captured = _activeTarget;
            else if (FileDialogDetector.TryInspectWindow(foreground, out var inspected))
                captured = inspected;
        }

        if (captured != null)
        {
            // 进入主搜索跳转模式时先收起底部轻条，避免双浮层重叠。
            UnregisterContextHotkey();
            _bar?.HideBar();
        }
        return captured;
    }

    /// <summary>
    /// 当主窗口打开（如工作台或快捷搜索）时收起吸附轻条，防止界面遮挡。
    /// </summary>
    public void OnMainWindowShown()
    {
        UnregisterContextHotkey();
        _bar?.HideBar();
    }

    /// <summary>
    /// 执行向指定文件对话框的路径跳转（供底部轻条、Ctrl+G 菜单和主窗口双击 Ctrl 联动共用）。
    /// </summary>
    public async Task<DialogJumpResult> JumpToPathAsync(DialogJumpTarget target, string path)
    {
        if (_jumping) return new DialogJumpResult(false, false, "正在跳转…");
        _jumping = true;
        try
        {
            var result = await FileDialogNavigator.NavigateAsync(target, path, _fileAction);
            if (result.Succeeded)
            {
                var recordDir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(recordDir))
                    _store.RecordJump(recordDir);
            }
            else if (result.UsedClipboardFallback)
            {
                CopyToClipboardSafe(path);
            }

            if (_bar != null && _bar.IsVisible)
            {
                if (!_showBar) _bar.HideBar();
                else if (!string.IsNullOrEmpty(result.Message)) _bar.ShowToast(result.Message);
            }

            return result;
        }
        catch (Exception error)
        {
            _log(error);
            return new DialogJumpResult(false, false, "跳转失败：" + error.Message);
        }
        finally
        {
            _jumping = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterContextHotkey();
        _hostSource.RemoveHook(WndProcHook);
        _detector.Dispose();
        _bar?.ShutdownClose();
        _bar = null;
    }

    private bool IsCompanionWindow(nint hwnd) => _bar != null && _bar.IsOwnedWindowHandle(hwnd);

    private void OnDialogActivated(DialogJumpTarget target)
    {
        if (_disposed || !_enabled) return;
        // 只有切换到全新的不同对话框时才重置忽略记录，同一对话框失焦再切回保持隐藏。
        if (_dismissedDialogHandle != 0 && _dismissedDialogHandle != target.Handle)
            _dismissedDialogHandle = 0;

        _activeTarget = target;
        SyncContextHotkey(active: true);

        if (_showBar && _dismissedDialogHandle != target.Handle)
            EnsureBarShown(target);
    }

    private void OnDialogBoundsChanged(nint hwnd, DialogJumpRect bounds)
    {
        if (_disposed || !_enabled || _activeTarget == null || _activeTarget.Handle != hwnd) return;
        _activeTarget = _activeTarget with { Bounds = bounds };
        if (_bar != null && _bar.IsVisible)
            _bar.PositionForDialog(hwnd, bounds, showWithoutActivating: false);
    }

    private void OnDialogDeactivated(nint hwnd)
    {
        if (_disposed) return;
        // 跳转执行期间短暂切焦点，保持上下文避免闪屏。
        if (_jumping) return;
        UnregisterContextHotkey();
        if (_activeTarget?.Handle == hwnd)
            _activeTarget = null;
        _bar?.HideBar();
    }

    private void OnDialogClosed(nint hwnd)
    {
        if (_disposed) return;
        UnregisterContextHotkey();
        if (_activeTarget?.Handle == hwnd)
            _activeTarget = null;
        if (_dismissedDialogHandle == hwnd)
            _dismissedDialogHandle = 0;
        _bar?.HideBar();
    }

    private void EnsureBarShown(DialogJumpTarget target)
    {
        var bar = GetOrCreateBar();
        bar.UpdatePreferences(
            string.IsNullOrWhiteSpace(_hotkeySetting) ? "" : HotkeyRegistration.FormatClipboardDisplay(_hotkeySetting),
            _fileAction);
        // 保留上次缓存的资源管理器目录名，避免对话框重新激活时按钮先闪成「常用目录」再闪回。
        bar.UpdateContext(target.Kind, _lastTopExplorerFolder);
        bar.PositionForDialog(target.Handle, target.Bounds, showWithoutActivating: true);

        // 异步刷新顶部资源管理器目录名称，绝不阻塞对话框首次显示。
        _ = RefreshExplorerBadgeAsync(target.Handle, target.Kind);
    }

    private async Task RefreshExplorerBadgeAsync(nint expectedHandle, FileDialogKind kind)
    {
        try
        {
            var openFolders = await ExplorerFolderCatalog.GetOpenFoldersAsync();
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed || _activeTarget == null || _activeTarget.Handle != expectedHandle || _bar == null) return;
                _lastTopExplorerFolder = openFolders.Count > 0 ? openFolders[0] : null;
                _bar.UpdateContext(kind, _lastTopExplorerFolder);
            });
        }
        catch (Exception error)
        {
            _log(error);
        }
    }

    private DialogJumpBarWindow GetOrCreateBar()
    {
        if (_bar != null) return _bar;
        _bar = new DialogJumpBarWindow(
            _searchProvider,
            _isIndexReady,
            path =>
            {
                if (_activeTarget != null) _ = JumpToPathAsync(_activeTarget, path);
            },
            () => _ = TriggerQuickJumpAsync(),
            LoadQuickEntriesAsync,
            path => _store.ToggleFavorite(path),
            () =>
            {
                if (_activeTarget != null) _dismissedDialogHandle = _activeTarget.Handle;
                _bar?.HideBar();
            },
            () =>
            {
                if (_activeTarget != null && IsWindow(_activeTarget.Handle))
                    SetForegroundWindow(_activeTarget.Handle);
            });
        return _bar;
    }

    private async Task<IReadOnlyList<DialogJumpEntry>> LoadQuickEntriesAsync()
    {
        var openFolders = await ExplorerFolderCatalog.GetOpenFoldersAsync();
        return _store.BuildQuickList(openFolders);
    }

    /// <summary>
    /// 处理 Ctrl+G 或点击「切到资源管理器」按钮：单窗口瞬间直达，多窗口/无窗口展开 1-9 快选菜单。
    /// </summary>
    private async Task TriggerQuickJumpAsync()
    {
        var target = _activeTarget;
        if (target == null || !IsWindow(target.Handle))
        {
            if (!FileDialogDetector.TryInspectForeground(out target) || target == null)
                return;
            _activeTarget = target;
        }

        var openFolders = await ExplorerFolderCatalog.GetOpenFoldersAsync();
        if (openFolders.Count == 1)
        {
            await JumpToPathAsync(target, openFolders[0]);
            return;
        }

        // 若有多个资源管理器窗口或没有打开资源管理器，确保吸附条可见并立即弹出 1-9 快选菜单。
        var bar = GetOrCreateBar();
        if (!bar.IsVisible)
        {
            _lastTopExplorerFolder = openFolders.Count > 0 ? openFolders[0] : null;
            bar.UpdatePreferences(
                string.IsNullOrWhiteSpace(_hotkeySetting) ? "" : HotkeyRegistration.FormatClipboardDisplay(_hotkeySetting),
                _fileAction);
            bar.UpdateContext(target.Kind, _lastTopExplorerFolder);
            bar.PositionForDialog(target.Handle, target.Bounds, showWithoutActivating: false);
        }
        await bar.OpenQuickMenuAsync();
    }

    private void SyncContextHotkey(bool active)
    {
        UnregisterContextHotkey();
        if (!active || !_enabled || string.IsNullOrWhiteSpace(_hotkeySetting)) return;
        if (!HotkeyRegistration.TryParseHotkeySetting(_hotkeySetting, out var modifiers, out var vk, out _)) return;

        // 仅在系统文件对话框处于前台时动态注册热键，切回浏览器/IDE 立即释放，零冲突。
        _hotkeyRegistered = RegisterHotKey(_hostHandle, DialogJumpHotkeyId, modifiers | 0x4000, vk);
    }

    private void UnregisterContextHotkey()
    {
        if (!_hotkeyRegistered) return;
        _hotkeyRegistered = false;
        _ = UnregisterHotKey(_hostHandle, DialogJumpHotkeyId);
    }

    private nint WndProcHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam == DialogJumpHotkeyId && _enabled && !_disposed)
        {
            handled = true;
            _ = TriggerQuickJumpAsync();
        }
        return 0;
    }

    private void CopyToClipboardSafe(string text)
    {
        try { System.Windows.Clipboard.SetText(text); }
        catch (COMException error) { _log(error); }
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint handle, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint handle, int id);
}
