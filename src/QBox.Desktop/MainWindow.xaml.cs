using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using QBox.Core.Clipboard;
using QBox.Core.History;
using QBox.Core.Search;
using QBox.Desktop.Capture;
using QBox.Windows;
using QBox.Windows.Indexing;
using QBox.Windows.Shortcuts;
using QBox.Windows.Applications;
using QBox.Windows.Search;

namespace QBox.Desktop;

public partial class MainWindow : Window
{
    private readonly DesktopOptions _options;
    private readonly DesktopStore _store;
    private DesktopSettings _settings;
    private string _indexDirectory;
    private readonly SelectionHistory _history;
    private readonly string? _historyWarning;
    private readonly LatestQueryGate _queries = new(), _loads = new();
    private readonly LatestQueryGate _catalogs = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly bool _rustRequested;
    private RustSearchEngine? _rustEngine;
    private int _rustDisabled;
    private readonly ShellIconLoader _icons = new();
    private VolumeIndex[] _indexes = [];
    private LiveIndexFile[] _liveIndexes = [];
    private ShortcutCatalog _shortcuts = ShortcutCatalog.Empty;
    private PackagedApplicationCatalog _applications = PackagedApplicationCatalog.Empty;
    private ResultRow[] _rows = [];
    private HotkeyRegistration? _hotkey;
    private ClipboardService? _clipboard;
    private ClipboardQuickWindow? _clipboardQuick;
    private CaptureService? _capture;
    private System.Windows.Forms.NotifyIcon? _tray;
    private IndexUpdateJob? _update;
    private CancellationTokenSource? _updateCts;
    private TaskCompletionSource? _updateFinished;
    private bool _changingIndexDirectory;
    private string? _updateText, _notice, _workerWarning, _indexWarning, _monitorWarning, _catalogWarning, _startupWarning;
    private string _snapshotText = "", _resultQuery = "";
    private long _inputVersion, _resultVersion;
    private int _limit = SearchChromeLayout.QuickResultCap, _total;
    private TimeSpan _searchElapsed;
    private bool _loading, _searching, _silentRefresh, _loaded, _quitting, _opening;
    private PathNavigationTarget _activePathTarget = PathNavigationTarget.NotPath;
    private Action<System.Windows.Input.KeyEventArgs>? _hotkeyCaptureHandler;
    private bool _dragging, _activating;
    private nint _outsideMouseHook;
    private readonly MouseHookCallback _outsideMouseCallback;
    private Point _resultPressPosition;
    private ListBoxItem? _resultPressItem;
    private bool _monitorRunning;
    private readonly SemaphoreSlim _monitorWake = new(0, 1);
    private bool _realtime;
    private readonly CatalogRefreshState _catalogState = new(DateTimeOffset.UtcNow);
    private static readonly TimeSpan CatalogRefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly string[] ShortcutRoots = ShortcutCatalog.DefaultRoots();
    private DateTimeOffset _indexRetryAt = DateTimeOffset.MaxValue;
    private int _indexPathCount;
    private HashSet<string> _failedIndexes = new(StringComparer.OrdinalIgnoreCase);
    private const long IndexWorkingSetGrowth = 96L * 1024 * 1024;
    private const long IndexReclaimCooldownMilliseconds = 60_000;
    private long _lastReclaimWorkingSet, _lastReclaimAt;
    private bool _refreshingIndexes;
    private readonly DispatcherTimer _idleReclaim = new() { Interval = IdleWorkingSetReclaim.Delay };
    private readonly DispatcherTimer _deactivatedReclaim = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer _indexReclaim = new(DispatcherPriority.Background);
    private readonly DispatcherTimer _autoFillTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private long _autoFillVersion;
    private string _autoFillQuery = "";
    private readonly SearchHotPathWarmup _searchWarmup = new();
    private readonly SearchChromeState _chrome = new();
    private const double ResultRowHeight = 56;
    private string _page = "Search", _lastPage = "Search";
    private SearchChromeKind _appliedKind = SearchChromeKind.Compact;
    private double _fullWidth = 960, _fullHeight = 640, _quickWidth = 640;
    private bool _applyingChrome;
    private string? _selectionId, _selectionQuery;
    private bool _previewOpen;
    private Button? _previewReturn;



    internal MainWindow(DesktopOptions options, DesktopStore store, DesktopSettings settings)
    {
        _options = options;
        _store = store;
        _settings = settings;
        _outsideMouseCallback = OnGlobalMouse;
        _indexDirectory = store.ResolveIndexDirectory(options, settings);
        try { _history = new(new FileHistoryPersistence(Path.Combine(options.StateDirectory, "history.json"))); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            store.Log(error);
            _historyWarning = "历史无法读取，原文件已保留；当前选择不会保存。";
            _history = new(new UnavailableHistory(_historyWarning));
        }
        InitializeComponent();
        InitializeCategories();
        WindowMaximizeHelper.Attach(this);
        StateChanged += (_, _) => UpdateMaximizedChrome();
#if QBOX_GLOBAL_NAME_SHARING
        Title = "QBox 搜索 · 全局共享试用";
        BrandText.Text = "QBOX · 全局共享试用";
#endif
        IsVisibleChanged += OnVisibilityChanged;
        SizeChanged += OnWindowSizeChanged;
        _idleReclaim.Tick += OnIdleReclaim;
        _deactivatedReclaim.Tick += OnDeactivatedReclaim;
        _indexReclaim.Tick += OnIndexReclaim;
        Activated += (_, _) => _deactivatedReclaim.Stop();
        Deactivated += (_, _) =>
        {
            if (!_quitting && IsVisible)
            {
                _deactivatedReclaim.Stop();
                _deactivatedReclaim.Start();
            }
        };
        _autoFillTimer.Tick += OnAutoFillTick;
        Icon = WindowIconHelper.TaskbarIcon;
        _startupWarning = store.LoadError;
        _rustRequested = options.SearchEngine == "rust";
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => InitializeSession();

    internal void InitializeHidden()
    {
        // 静默命令仍需 HWND 注册热键和接收消息，但无需显示主窗口来触发 Loaded。
        new WindowInteropHelper(this).EnsureHandle();
        InitializeSession();
    }

    private async void InitializeSession()
    {
        if (_loaded) return;
        _loaded = true;
        _clipboard = new ClipboardService(_options.StateDirectory, _settings.ClipboardMaxEntries, _settings.ClipboardRetentionDays, Dispatcher, _store.Log,
            policyAvailable: !_store.SettingsUnavailable);
        _clipboard.UpdatePolicy(_settings.ClipboardMaxEntries, _settings.ClipboardRetentionDays, _settings.ClipboardImageRetentionDays);
        _clipboard.UpdateExcludedApps(_settings.ClipboardExcludedApps);
        _clipboard.Initialize(new WindowInteropHelper(this).Handle);
        InitializeTranslation();
        InitializeNotes();
        InitializeDialogJump();
        QBox.Desktop.Capture.RapidOcrBridge.IsEnabled = _settings.UseEnhancedOcrEngine;
        _capture = new CaptureService(_clipboard, () => _settings.CaptureSaveDirectory, _store.Log,
            _store.SettingsUnavailable ? int.MaxValue : _settings.CaptureHistoryMaxEntries, _options.StateDirectory, OpenTranslateWithText,
            enabled => { _settings = _settings with { UseEnhancedOcrEngine = enabled }; SaveSettings(); },
            TrySaveToNotes);
        _capture.CaptureRendered += () => RecordGraphics("capture-open");
        _capture.CaptureSessionEnded += () => Dispatcher.BeginInvoke(() =>
        {
            RecordGraphics("capture-end");
            if (!_quitting) _hotkey?.EnsureKeyboardHook();
            if (!_quitting && !IsVisible)
            {
                _idleReclaim.Stop();
                _idleReclaim.Start();
            }
        });
        _hotkey = new(this, ToggleSearch, DispatchRadialEffect, ToggleClipboard, StartCapture, PinFromClipboard, ToggleTranslation,
            () => DesktopOrganization.ToggleArrangement(), ToggleNotes, CaptureRegisteredHotkey);
        _capture.OverlayStateChanged += OnCaptureOverlayStateChanged;
        if (!_hotkey.Set(_settings.Hotkey) && !_hotkey.Set("Ctrl+Alt+Space") && !_hotkey.Set("Ctrl+Shift+Space"))
        {
            _startupWarning ??= "快捷键暂不可用，可从托盘或双击程序打开。";
            _store.Log(new Win32Exception(_hotkey.LastError, "全局快捷键注册失败"));
        }
        if (!_hotkey.SetClipboard(_settings.ClipboardHotkey))
            _store.Log(new Win32Exception(_hotkey.LastError, "剪贴板快捷键注册失败"));
        if (!_hotkey.SetCapture(_settings.CaptureHotkey))
            _store.Log(new Win32Exception(_hotkey.LastError, "截图快捷键注册失败"));
        if (!_hotkey.SetPinClipboard(_settings.PinClipboardHotkey))
            _store.Log(new Win32Exception(_hotkey.LastError, "贴图快捷键注册失败"));
        if (!_hotkey.SetTranslate(_settings.TranslateHotkey))
            _store.Log(new Win32Exception(_hotkey.LastError, "翻译快捷键注册失败"));
        if (!_hotkey.SetNotes(_settings.NotesHotkey))
            _store.Log(new Win32Exception(_hotkey.LastError, "速记快捷键注册失败"));
        ApplyRadialMenuSettings();
        HotkeyText.Text = "Enter 打开 · " + _hotkey.Display;
        SetupTray();
        _ = MonitorProductUpdatesAsync(_lifetime.Token);
        DesktopOrganization.Start(_options.OrganizerAction == null);
        if (_options.StartHidden) Hide(); else ShowWorkbench();
        await ReloadAsync();
        // 静默启动时窗口从未显示，Hide 不会产生可见性变化事件。
        if (!_quitting && !IsVisible) _idleReclaim.Start();
        else if (!_quitting && IsVisible && !IsActive) _deactivatedReclaim.Start();
        _ = MonitorIndexesAsync();
        if (_settings.AutoUpdate) await UpdateAsync();
    }

    private void SetupTray()
    {
        _tray = new()
        {
            Icon = WindowIconHelper.CreateTrayIcon(),
            Text = DesktopDefaults.DisplayName + " · " + _hotkey!.Display,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => Dispatcher.BeginInvoke(ShowWorkbench);
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("打开搜索", null, (_, _) => Dispatcher.BeginInvoke(ShowSearch));
        menu.Items.Add("打开剪贴板", null, (_, _) => Dispatcher.BeginInvoke(ToggleClipboard));
        menu.Items.Add("打开速记", null, (_, _) => Dispatcher.BeginInvoke(ToggleNotes));
        menu.Items.Add("截图与贴图", null, (_, _) => Dispatcher.BeginInvoke(StartCapture));
        menu.Items.Add("打开工作台", null, (_, _) => Dispatcher.BeginInvoke(ShowWorkbench));
        var visibility = menu.Items.Add("收起或恢复桌面格子", null, (_, _) => Dispatcher.BeginInvoke(() => DesktopOrganization.ToggleVisibility()));
        menu.Opening += (_, _) => visibility.Available = DesktopOrganization.ArrangementActive;
        foreach (var command in QBox.Core.Organization.DesktopActions.ArrangementCommands)
        {
            var item = menu.Items.Add(command.Label, null, (_, _) => Dispatcher.BeginInvoke(() => DispatchDesktopAction(command.Action)));
            menu.Opening += (_, _) => item.Available = DesktopOrganization.CanUseArrangement(command.Action);
        }
        var assistant = (System.Windows.Forms.ToolStripMenuItem)menu.Items.Add("桌面助手", null,
            (_, _) => Dispatcher.BeginInvoke(() => DispatchDesktopAction(QBox.Core.Organization.DesktopAction.ToggleAssistant)));
        menu.Opening += (_, _) => assistant.Checked =
            DesktopOrganization.IsWidgetEnabled(QBox.Core.Organization.DesktopWidgetKind.Assistant);
        menu.Items.Add("更新索引", null, (_, _) => Dispatcher.BeginInvoke(async () => await UpdateAsync()));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("退出 QBox", null, (_, _) => Dispatcher.BeginInvoke(Quit));
        _tray.ContextMenuStrip = menu;
    }

    internal void ShowDesktopOrganizerError(string message) =>
        _tray?.ShowBalloonTip(5000, "QBox 桌面整理", message, System.Windows.Forms.ToolTipIcon.Warning);

    public void ShowSearch()
    {
        if (_quitting) return;
        var wasVisible = IsVisible;
        if (!wasVisible) { _chrome.ShowFromHidden(); ResetSearchSourceToDefault(); }
        var collapsed = _chrome.TryCollapseFromFull(QueryBox.Text);
        SetPage("Search");
        if (collapsed) ApplyChromeAfterKindChange();
        if (!wasVisible) PlaceWindow(true);
        Show();
        WindowState = WindowState.Normal;
        ActivateWindow();
        FocusQueryBox(selectAll: true);
    }
    public void ShowWorkbench() => ShowWorkbenchPage(_lastPage);

    internal void ShowDesktopOrganization() => ShowWorkbenchPage("Desktop");

    private void ShowWorkbenchPage(string page)
    {
        if (_quitting) return;
        SetDialogJumpSession(null);
        var wasVisible = IsVisible;
        if (!wasVisible) { _chrome.ShowFromHidden(); Show(); }
        _chrome.TryExpandToFull();
        SetPage(page);
        ApplyChromeAfterKindChange();
        if (!wasVisible) PlaceWindow(true);
        WindowState = WindowState.Normal;
        ActivateWindow();
    }
    internal void ShowSearchWithQuery(string query)
    {
        ShowSearch();
        if (query.Length == 0) return;
        QueryBox.Text = query;
        QueryBox.CaretIndex = QueryBox.Text.Length;
    }
    private void ToggleSearch()
    {
        if (!IsVisible) { TryEnterDialogJumpSession(); ShowSearch(); return; }
        if (WindowState == WindowState.Minimized || !IsActive)
        {
            // 即使工作台在后台打开或最小化，只要当前前台是系统文件对话框，双击 Ctrl 仍优先切入快捷跳转模式。
            TryEnterDialogJumpSession();
            if (_dialogJumpSessionTarget != null || _chrome.Kind != SearchChromeKind.Full) { ShowSearch(); return; }
            // 最小化的工作台仍然满足 IsVisible，先恢复窗口，才能激活并聚焦搜索框。
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            SetPage("Search");
            ActivateWindow();
            FocusQueryBox();
            return;
        }
        if (_chrome.Kind == SearchChromeKind.Full && _page != "Search") { SetPage("Search"); ActivateWindow(); FocusQueryBox(); return; }
        if (!_chrome.TryExpandToFull()) { Hide(); return; }
        SetPage("Search");
        ApplyChromeAfterKindChange();
    }
    private void OnExpandToFull(object sender, RoutedEventArgs e) => ExpandToFull();
    private void ExpandToFull()
    {
        SetDialogJumpSession(null);
        if (!_chrome.TryExpandToFull()) return;
        SetPage("Search");
        ApplyChromeAfterKindChange();
    }
    private void OnCollapseToQuick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
        if (!_chrome.TryCollapseFromFull(QueryBox.Text)) return;
        ApplyChromeAfterKindChange();
    }
    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnToggleMaximize(object sender, RoutedEventArgs e) => ToggleFullMaximize();
    private void ToggleFullMaximize()
    {
        if (_chrome.Kind != SearchChromeKind.Full) return;
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }
    private void UpdateMaximizedChrome()
    {
        var max = WindowState == WindowState.Maximized;
        ShellBorder.CornerRadius = max ? new CornerRadius(0) : new CornerRadius(10);
        ShellBorder.BorderThickness = max ? new Thickness(0) : new Thickness(1);
        MaxGlyph.Data = Geometry.Parse(max
            ? "M 3,3.5 H 9.5 V 10 H 3 Z M 4.5,3.5 V 1.5 H 11 V 8 H 9.5"
            : "M 1.5,1.5 H 10.5 V 10.5 H 1.5 Z");
    }
    private void ApplyChromeAfterKindChange()
    {
        ApplyChrome();
        UpdateOutsideMouseHook();
        _limit = SearchChromeLayout.ResultLimit(_chrome.Kind);
        FocusQueryBox();
        if (IsVisible && QueryBox.Text.Length != 0) _ = SearchAsync();
    }

    // 低级键盘钩子回调不自动授予前台激活权限，通过临时挂载当前前台线程输入队列确保窗口置前并接收键盘输入。
    private void ActivateWindow()
    {
        if (!ShowActivated)
        {
            Activate();
            return;
        }
        _activating = true;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
            {
                var foreground = GetForegroundWindow();
                var currentThread = GetCurrentThreadId();
                var foregroundThread = foreground != 0 && foreground != hwnd ? GetWindowThreadProcessId(foreground, out _) : 0;
                if (foregroundThread != 0 && foregroundThread != currentThread && AttachThreadInput(currentThread, foregroundThread, true))
                {
                    try
                    {
                        BringWindowToTop(hwnd);
                        SetForegroundWindow(hwnd);
                    }
                    finally { AttachThreadInput(currentThread, foregroundThread, false); }
                }
                else
                {
                    BringWindowToTop(hwnd);
                    SetForegroundWindow(hwnd);
                }
            }
            Activate();
            Topmost = true;
            Topmost = false;
        }
        finally { _activating = false; }
    }

    private void FocusQueryBox(bool selectAll = false)
    {
        if (_quitting || !IsVisible || _chrome.Kind == SearchChromeKind.Full && _page != "Search") return;
        QueryBox.Focus();
        Keyboard.Focus(QueryBox);
        if (selectAll && QueryBox.Text.Length != 0) QueryBox.SelectAll();
        // 窗口刚显示或布局切换时，同步聚焦可能早于输入/渲染管线就绪；在 Input 优先级兜底确保光标进入输入框。
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (_quitting || !IsVisible || _chrome.Kind == SearchChromeKind.Full && _page != "Search") return;
            if (!IsActive && ShowActivated) ActivateWindow();
            if (!QueryBox.IsKeyboardFocused)
            {
                QueryBox.Focus();
                Keyboard.Focus(QueryBox);
                if (selectAll && QueryBox.Text.Length != 0) QueryBox.SelectAll();
            }
        });
    }
    private void OnHide(object sender, RoutedEventArgs e) => Hide();
    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_quitting) return;
        if (IsVisible)
        {
            _dialogJump?.OnMainWindowShown();
            _idleReclaim.Stop();
            _indexReclaim.Stop();
            _update?.SetIdle(false);
            if (_monitorWake.CurrentCount == 0)
            {
                try { _monitorWake.Release(); }
                catch (SemaphoreFullException) { }
            }
            _chrome.ShowFromHidden();
            ApplyChrome();
            UpdateOutsideMouseHook();
            // 仅在搜索页可见时预热全盘 NTFS 索引；直接打开速记等工具页时不白白拉高 300MB+ 搜索工作集。
            if (_page == "Search")
            {
                StartSearchWarmup();
                if (_loaded) _ = SearchAsync();
            }
            return;
        }
        // 结束前台请求而不停止索引监测；下次显示从最新视图重查，旧结果不可打开。
        // 隐藏后不保留输入，下次唤起是空的紧凑搜索框；同一次显示中切完整/快捷界面不走这里。
        UninstallOutsideMouseHook();
        SetDialogJumpSession(null);
        _hotkey?.EnsureKeyboardHook();
        _chrome.Reset();
        _category = _displayedCategory = SearchCategory.All;
        _categoryCounts = null;
        QueryBox.Text = "";
        _resultQuery = "";
        _selectionId = null; _selectionQuery = null;
        _notice = null;
        _autoFillTimer.Stop();
        _searchWarmup.Cancel();
        _inputVersion = _queries.Cancel();
        _icons.CancelPending();
        _searching = false;
        _silentRefresh = false;
        _rows = [];
        _total = 0;
        Results.ItemsSource = _rows;
        Results.IsEnabled = false;
        _update?.SetIdle(true);
        _idleReclaim.Stop();
        _idleReclaim.Start();
    }

    private void OnIdleReclaim(object? sender, EventArgs e)
    {
        if (_quitting || IsVisible)
        {
            _idleReclaim.Stop();
            return;
        }
        // 剪贴板面板可见或前台任务正在执行时延后裁剪，保留定时器等待下一轮重试。
        if (_clipboardQuick?.IsVisible == true || _notesQuick?.IsVisible == true ||
            _capture?.HasActiveOverlay == true || _searching || _loading || _opening) return;
        _idleReclaim.Stop();
        ReclaimIdleMemory();
    }

    private void OnDeactivatedReclaim(object? sender, EventArgs e)
    {
        if (_quitting || !IsVisible || IsActive)
        {
            _deactivatedReclaim.Stop();
            return;
        }
        if (_clipboardQuick?.IsVisible == true || _notesQuick?.IsVisible == true ||
            _capture?.HasActiveOverlay == true || _searching || _loading || _opening) return;
        _deactivatedReclaim.Stop();
        ReclaimIdleMemory();
    }

    private void ScheduleIndexReclaim()
    {
        if (_quitting || IsVisible || _idleReclaim.IsEnabled || _indexReclaim.IsEnabled || _lastReclaimWorkingSet == 0 ||
            Environment.WorkingSet - _lastReclaimWorkingSet < IndexWorkingSetGrowth) return;

        // 后续增量共用已有请求，持续写入也不会把回收时间不断推迟。
        var remaining = _lastReclaimAt + IndexReclaimCooldownMilliseconds - Environment.TickCount64;
        _indexReclaim.Interval = TimeSpan.FromMilliseconds(Math.Max(IdleWorkingSetReclaim.Delay.TotalMilliseconds, remaining));
        _indexReclaim.Start();
    }

    private void OnIndexReclaim(object? sender, EventArgs e)
    {
        _indexReclaim.Stop();
        if (_quitting || IsVisible || Environment.WorkingSet - _lastReclaimWorkingSet < IndexWorkingSetGrowth) return;
        if (_refreshingIndexes || _loading || _searching || _opening || _clipboardQuick?.IsVisible == true ||
            _notesQuick?.IsVisible == true || _capture?.HasActiveOverlay == true)
        {
            _indexReclaim.Interval = IdleWorkingSetReclaim.Delay;
            _indexReclaim.Start();
            return;
        }
        // 索引进程单独在合并或重建完成后回收，主进程的增量不向它重复发请求。
        ReclaimIdleMemory(requestWorker: false);
    }

    private readonly Dictionary<string, long> _lastGraphicsSample = new();

    private void RecordGraphics(string stage)
    {
        var at = Environment.TickCount64;
        if (_quitting || (_lastGraphicsSample.TryGetValue(stage, out var last) && at - last < 10000)) return;
        _lastGraphicsSample[stage] = at;
        var windows = Application.Current.Windows;
        var counts = $"windows={windows.Count} visible={windows.OfType<Window>().Count(w => w.IsVisible)} " +
            $"pins={_capture?.ActivePins.Count ?? 0} editors={Notes.NoteWebEditorHost.ActiveViews} thumbs={_clipboard?.ThumbnailCount ?? 0}";
        // 首次初始化 GPU 性能计数器可能超过一秒，不能阻塞截图或持有日志锁。
        _ = Task.Run(() =>
        {
            var memory = IndexMetrics.Snapshot();
            var graphics = GraphicsMetrics.Sample();
            IndexMetrics.Write(_options.StateDirectory, "ui", $"{stage} {counts} {graphics}", at, memory);
        });
    }

    private void LogWatch(string stage)
    {
        var at = Environment.TickCount64;
        _ = Task.Run(() => IndexMetrics.Write(_options.StateDirectory, "ui", stage, at, ""));
    }

    private void ReclaimIdleMemory(bool requestWorker = true)
    {
        _indexReclaim.Stop();
        _searchWarmup.Cancel();
        foreach (var live in _liveIndexes) live.View.ReleaseIdleCaches();
        _icons.ReleaseIdleCache();
        _clipboard?.ReleaseIdleCache();
        IdleWorkingSetReclaim.TrimCurrentProcess();
        _lastReclaimWorkingSet = Environment.WorkingSet;
        _lastReclaimAt = Environment.TickCount64;
        RecordGraphics(requestWorker ? "idle" : "idle-index");
        if (requestWorker) _update?.RequestReclaim();
    }

    private void StartSearchWarmup()
    {
        if (_quitting || !IsVisible) return;
        // 只有查询进程需要预热，共享映射不再由后台进程重复读入。
        if (IndexPressure.Load() >= 75) return;
        _searchWarmup.Begin(_liveIndexes.Select(source => source.View));
    }
    private void OnFocus(object sender, RoutedEventArgs e) => FocusQueryBox();
    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (ShouldIgnoreDrag(e.OriginalSource as DependencyObject)) return;
        // 阻止事件从 TitleBar / SearchBar 冒泡到 ShellBorder 导致双击触发两次 ToggleFullMaximize
        e.Handled = true;
        if (e.ClickCount == 2 && _chrome.Kind == SearchChromeKind.Full)
        {
            ToggleFullMaximize();
            return;
        }
        if (WindowState == WindowState.Maximized) return;
        _dragging = true;
        try { DragMove(); }
        catch (InvalidOperationException) { }
        finally { _dragging = false; }
    }

    // 只从空白窗框、搜索行背景和完整界面标题栏拖动，避免抢走按钮、结果行和输入框选区。
    private static bool ShouldIgnoreDrag(DependencyObject? item)
    {
        for (; item != null; item = item is Visual ? VisualTreeHelper.GetParent(item) : LogicalTreeHelper.GetParent(item))
        {
            if (item is ButtonBase or TextBoxBase or ListBox or ListBoxItem or ScrollBar or Thumb) return true;
        }
        return false;
    }

    // 快捷窗口在失活时收起；拖动、上下文菜单或拖出屏幕时的短暂失活不算点到窗外。
    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (_quitting || _activating || !IsVisible || _dragging || !SearchChromeLayout.HideOnDeactivation(_chrome.Kind)) return;
        if (HasOpenContextMenu()) return;
        Hide();
    }

    private void UpdateOutsideMouseHook()
    {
        if (!_quitting && IsVisible && SearchChromeLayout.HideOnDeactivation(_chrome.Kind))
        {
            if (_outsideMouseHook == 0)
                // 仅在快捷搜索浮窗可见期间挂载全局鼠标监听，弥补高权限窗口或未夺焦时 Deactivated 不触发的问题。
                _outsideMouseHook = SetWindowsHookExW(14, _outsideMouseCallback, GetModuleHandleW(null), 0);
        }
        else
        {
            UninstallOutsideMouseHook();
        }
    }

    private void UninstallOutsideMouseHook()
    {
        if (_outsideMouseHook == 0) return;
        UnhookWindowsHookEx(_outsideMouseHook);
        _outsideMouseHook = 0;
    }

    private nint OnGlobalMouse(int code, nint message, nint data)
    {
        if (code >= 0 && (message == 0x0201 || message == 0x0204 || message == 0x0207) &&
            !_quitting && !_activating && IsVisible && !_dragging && SearchChromeLayout.HideOnDeactivation(_chrome.Kind))
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0 && GetWindowRect(hwnd, out var rect))
            {
                var x = System.Runtime.InteropServices.Marshal.ReadInt32(data, 0);
                var y = System.Runtime.InteropServices.Marshal.ReadInt32(data, 4);
                if ((x < rect.Left || x >= rect.Right || y < rect.Top || y >= rect.Bottom) &&
                    !RadialMenuTracker.ContainsScreenPoint(x, y))
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_quitting || _activating || !IsVisible || _dragging || !SearchChromeLayout.HideOnDeactivation(_chrome.Kind)) return;
                        if (HasOpenContextMenu()) return;
                        Hide();
                    });
                }
            }
        }
        return CallNextHookEx(_outsideMouseHook, code, message, data);
    }

    private bool HasOpenContextMenu()
    {
        if (_tray?.ContextMenuStrip?.Visible == true) return true;
        return IsContextMenuOpen(this);
    }

    private static bool IsContextMenuOpen(DependencyObject root)
    {
        if (root is FrameworkElement element && element.ContextMenu?.IsOpen == true) return true;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (IsContextMenuOpen(VisualTreeHelper.GetChild(root, i))) return true;
        return false;
    }

    private async Task ReloadAsync(bool background = false)
    {
        var started = Environment.TickCount64;
        var memoryBefore = IndexMetrics.Snapshot();
        using var request = _loads.Begin();
        _loading = !background || _indexes.Length == 0;
        if (_loading) Results.IsEnabled = false;
        RefreshStatus();
        if (_indexes.Length == 0) SetEmpty("正在载入索引", "载入完成后，输入即可搜索。", false);
        try
        {
            var directory = _indexDirectory;
            var previous = _liveIndexes.ToDictionary(source => source.Path, StringComparer.OrdinalIgnoreCase);
            var snapshot = await Task.Run(() =>
            {
                var paths = Directory.Exists(directory) ? Directory.GetFiles(directory, "*.qbi").Order(StringComparer.Ordinal).ToArray() : [];
                var loaded = new List<LiveIndexFile>(); var failures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var warnings = new List<string>();
                foreach (var path in paths)
                {
                    try
                    {
                        previous.TryGetValue(path, out var saved);
                        var source = background && saved != null && saved.Warning == null && !saved.NeedsReload()
                            ? saved.Refresh(request.Token)
                            : LiveIndexFile.Load(path, request.Token, saved);
                        loaded.Add(source);
                        if (source.Warning != null) { warnings.Add(source.Warning); failures.Add(path); }
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        warnings.Add(Path.GetFileName(path) + "：" + error.Message); failures.Add(path);
                        // 单卷损坏不拖垮其他卷和系统应用；已有完整视图继续提供搜索，后台定期重试。
                        if (previous.TryGetValue(path, out var saved)) loaded.Add(saved);
                    }
                }
                var live = loaded.ToArray();
                var result = live.Select(source => source.View.Base).ToArray();
                if (result.Select(i => i.Geometry.Serial).Distinct().Count() != result.Length)
                    throw new InvalidDataException("同一个磁盘存在重复索引，请选择正确的索引目录");
                var shortcuts = ShortcutCatalog.Load(live.Select(source => source.View).ToArray(), request.Token);
                var applications = PackagedApplicationCatalog.Load(request.Token);
                RustSearchEngine? rust = null;
                string? rustWarning = null;
                if (_rustRequested)
                {
                    try
                    {
                        var engine = RustSearchEngine.Open(directory);
                        try
                        {
                            var refresh = engine.Refresh(EngineCatalogSnapshot.Create(applications, shortcuts));
                            if (refresh == RustRefreshResult.BaseChanged)
                                throw new InvalidDataException("Rust 引擎基础索引已变化");
                        }
                        catch { engine.Dispose(); throw; }
                        rust = engine;
                    }
                    catch (Exception error) when (IsRustError(error))
                    {
                        _store.Log(error);
                        rustWarning = "Rust 引擎加载失败，使用 C# 引擎：" + error.Message;
                    }
                }
                return (Indexes: result, Live: live, Failures: failures, PathCount: paths.Length,
                    Warning: warnings.Count == 0 ? null : "部分索引暂不可用：" + string.Join("；", warnings),
                    Shortcuts: shortcuts, Applications: applications, Rust: rust, RustWarning: rustWarning);
            }, request.Token);
            if (!_loads.IsCurrent(request))
            {
                // 过期重载新建的引擎不会挂到 _rustEngine 上，必须就地释放，否则原生句柄与索引映射永久泄漏。
                if (snapshot.Rust is { } stale) _ = Task.Run(stale.Dispose);
                return;
            }
            var indexes = snapshot.Indexes;
            MigrateHistory(_liveIndexes.Length == 0 ? snapshot.Live.Select(source => new LiveVolumeIndex(source.View.Base)).ToArray() :
                _liveIndexes.Select(source => source.View).ToArray(), snapshot.Live.Select(source => source.View).ToArray());
            _indexes = indexes;
            _liveIndexes = snapshot.Live;
            _ = Task.Run(() => IndexMetrics.Write(_options.StateDirectory, "ui", $"reload volumes={snapshot.Live.Length}", started, memoryBefore));
            _failedIndexes = snapshot.Failures; _indexPathCount = snapshot.PathCount;
            _indexRetryAt = _failedIndexes.Count == 0 ? DateTimeOffset.MaxValue : DateTimeOffset.UtcNow.AddSeconds(30);
            _shortcuts = snapshot.Shortcuts;
            _catalogState.MarkReloaded(DateTimeOffset.UtcNow);
            if (snapshot.Applications.Warning == null || _applications.Count == 0) _applications = snapshot.Applications;
            var previousRust = _rustEngine;
            _rustEngine = snapshot.Rust;
            if (previousRust != null) _ = Task.Run(previousRust.Dispose);
            Interlocked.Exchange(ref _rustDisabled, 0);
            _indexWarning = snapshot.RustWarning ?? snapshot.Warning ?? snapshot.Applications.Warning ?? snapshot.Live.Select(source => source.Warning).FirstOrDefault(w => w != null);
            _monitorWarning = null;
            _catalogWarning = null;
            _notice = null;
            if (indexes.Length != 0)
            {
                var volumes = string.Join(" · ", indexes.Select(i => i.Geometry.Root[..2]));
                var oldest = indexes.Min(i => i.CreatedAt).ToLocalTime();
                _snapshotText = $"{volumes} · {indexes.Sum(i => (long)i.FileCount):N0} 项 · 快照 {oldest:MM-dd HH:mm}";
            }
            else _snapshotText = _applications.Count == 0 ? "尚未建立索引" : "已载入系统应用 · 尚未建立文件索引";
            if (background) ScheduleIndexReclaim();
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            if (!_loads.IsCurrent(request)) return;
            _store.Log(error);
            _indexWarning = "索引载入失败：" + error.Message;
        }
        finally
        {
            if (_loads.IsCurrent(request))
            {
                _loading = false;
                if (IsVisible && (_chrome.Kind != SearchChromeKind.Full || _page == "Search")) StartSearchWarmup();
                if (_indexes.Length == 0 && _applications.Count == 0) SetEmpty("还没有可用索引", _notice ?? _indexWarning ?? "点击建立索引，收录磁盘上的文件、文件夹和应用。", true);
                else await SearchAsync();
                RefreshStatus();
            }
        }
    }

    private async void OnQueryChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loaded || _quitting) return;
        // 用户输入新查询时清除一次性操作提示，避免旧通知长期遮挡搜索耗时。
        _notice = null;
        _autoFillTimer.Stop();
        _limit = SearchChromeLayout.ResultLimit(_chrome.Kind);
        if (QueryBox.Text.Length == 0) { _category = SearchCategory.All; ResetSearchSourceToDefault(); }
        UpdateSourceBarVisibility();
        _categoryCounts = null;
        if (IsVisible && _chrome.OnQueryText(QueryBox.Text)) ApplyChrome();
        else RefreshCategories();
        await SearchAsync();
    }

    private async Task SearchAsync()
    {
        if (_quitting || !IsVisible || _chrome.Kind == SearchChromeKind.Full && _page != "Search") return;
        var query = QueryBox.Text;
        if (_selectionQuery != query) { _selectionId = null; _selectionQuery = query; }
        if (_resultQuery == query && _resultSource == _searchSource && Results.SelectedItem is ResultRow selectedRow)
            _selectionId = selectedRow.Hit.Candidate.Id;
        // 已有当前查询的展示结果时静默换新视图，避免实时更新把底栏闪成「正在搜索…」。
        var silent = SearchProgress.SilentRefresh(query, _resultQuery, Results.IsEnabled);
        _icons.CancelPending();
        using var request = _queries.Begin();
        _inputVersion = request.Version;
        if (!silent)
        {
            Results.IsEnabled = false;
            RefreshFilePreview();
        }
        if (_searchSource != SearchSourceKind.FilesAndApps)
        {
            _activePathTarget = PathNavigationTarget.NotPath;
            await SearchUnifiedSourceAsync(query, _searchSource, request.Version, request.Token);
            return;
        }
        if (_loading || _indexes.Length == 0 && _applications.Count == 0)
        { _searching = false; _silentRefresh = false; return; }
        if (query.Length == 0)
        {
            _activePathTarget = PathNavigationTarget.NotPath;
            _rows = [];
            _total = 0;
            Results.ItemsSource = _rows;
            _searching = false;
            _silentRefresh = false;
            SetEmpty("输入名称，开始搜索", "支持名称片段、首字母和大小写混合输入。", false);
            RefreshStatus();
            return;
        }
        var pathTarget = PathNavigationParser.TryParse(query);
        _activePathTarget = pathTarget;
        if (pathTarget.IsPathQuery)
        {
            await SearchPathModeAsync(pathTarget, query, request.Version, request.Token);
            return;
        }
        _searching = true;
        _silentRefresh = silent;
        if (!silent)
        {
            // 查询已输入时收起空查询占位，避免完整界面在长搜索期间一直停在「输入名称，开始搜索」。
            if (!SearchProgress.ShowStartPrompt(query, _searching))
                EmptyPanel.Visibility = Visibility.Collapsed;
            RefreshStatus();
        }
        var indexes = _liveIndexes;
        var shortcuts = _shortcuts;
        var applications = _applications;
        var rustEngine = _rustEngine;
        if (rustEngine != null && Volatile.Read(ref _rustDisabled) == 0) _category = SearchCategory.All;
        var category = _category;
        var counts = new SearchCategories(category);
        var limit = _limit;
        var history = _history.ForQuery(query);
        try
        {
            var started = Stopwatch.GetTimestamp();
            var response = await Task.Run(() =>
            {
                if (rustEngine != null && Volatile.Read(ref _rustDisabled) == 0)
                {
                    try { return rustEngine.Search(query, limit, history, request.Token); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error) when (IsRustError(error))
                    {
                        if (Interlocked.Exchange(ref _rustDisabled, 1) == 0) _store.Log(error);
                    }
                }
                var collector = new SearchCollector(query, limit, request.Token, counts);
                applications.SearchInto(collector, history, request.Token);
                shortcuts.SearchInto(collector, history, request.Token);
                var replaced = shortcuts.ReplacedIds(query);
                var representedExecutables = shortcuts.MatchedExecutableTargets(query);
                foreach (var index in indexes) index.View.SearchInto(collector, history, request.Token, replaced, representedExecutables);
                return collector.Finish();
            }, request.Token);
            if (Volatile.Read(ref _rustDisabled) != 0) _indexWarning ??= "Rust 搜索引擎出错，已回退 C# 引擎。";
            // UI 线程上的版本复核同时约束展示和打开，取消来不及的旧查询也不能抢回结果。
            if (!_queries.IsCurrent(request) || _loading) return;
            // 续填期间用户仍可移动选中项，替换列表前读取最新选择。
            if (_resultQuery == query && Results.SelectedItem is ResultRow currentSelection)
                _selectionId = currentSelection.Hit.Candidate.Id;
            _resultVersion = request.Version;
            _resultQuery = query;
            var categoryChanged = _displayedCategory != category;
            _displayedCategory = category;
            _categoryCounts = counts;
            _searchElapsed = Stopwatch.GetElapsedTime(started);
            _total = response.TotalMatches;
            _rows = response.Items.Select((hit, i) =>
            {
                var placeholder = (ImageSource)FindResource(hit.Candidate.Kind == SearchItemKind.Directory ? "FolderIcon" :
                    hit.Candidate.Kind is SearchItemKind.Shortcut or SearchItemKind.Application ? "AppIcon" : "FileIcon");
                var row = new ResultRow(hit, i, placeholder, _settings.ResultShortcuts);
                if (_icons.TryGetCached(hit.Candidate.Target, out var cached) && cached != null)
                {
                    row.Icon = cached;
                    row.TryMarkIconRequested();
                }
                return row;
            }).ToArray();
            _resultSource = SearchSourceKind.FilesAndApps;
            PublishSearchRows();
            if (categoryChanged && Results.SelectedItem != null) Results.ScrollIntoView(Results.SelectedItem);
            EmptyPanel.Visibility = _rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_rows.Length == 0)
            {
                if (category != SearchCategory.All && counts[SearchCategory.All] > 0)
                    SetEmpty("当前分类没有匹配项", $"选择「全部」查看 {counts[SearchCategory.All]:N0} 项匹配结果。", false);
                else SetEmpty("没有找到匹配项", "可以尝试名称片段，或在菜单中更新索引。", false);
            }
            // 仅预取首屏前 16 条图标，其余行在虚拟化滚动进入视口时按需加载，避免大结果集阻塞队列与 UI。
            var preloadCount = Math.Min(_rows.Length, 16);
            for (var i = 0; i < preloadCount; i++) RequestRowIcon(_rows[i], _resultVersion);
            if (_chrome.Kind != SearchChromeKind.Compact) ApplyChrome();
            ScheduleFullAutoFill();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!_queries.IsCurrent(request)) return;
            _store.Log(error);
            _notice = "搜索未完成：" + error.Message;
            SetEmpty("搜索未完成", "请重新输入或重新载入索引。", false);
        }
        finally
        {
            if (_queries.IsCurrent(request)) { _searching = false; _silentRefresh = false; RefreshStatus(); }
        }
    }

    private void PublishSearchRows()
    {
        // 替换 ItemsSource 时 WPF 会先清空选择，预览只处理恢复选择后的最终状态。
        Results.SelectionChanged -= OnPreviewSelectionChanged;
        try
        {
            Results.ItemsSource = _rows;
            Results.IsEnabled = true;
            var selected = _selectionId == null ? -1 : Array.FindIndex(_rows, row => row.Hit.Candidate.Id == _selectionId);
            Results.SelectedIndex = _rows.Length == 0 ? -1 : selected >= 0 ? selected : 0;
            _selectionId = (Results.SelectedItem as ResultRow)?.Hit.Candidate.Id;
        }
        finally { Results.SelectionChanged += OnPreviewSelectionChanged; }
        RefreshFilePreview();
    }

    private void OnResultRowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ResultRow row }) RequestRowIcon(row, _resultVersion);
    }

    private void OnResultRowDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is ResultRow row) RequestRowIcon(row, _resultVersion);
    }

    private void RequestRowIcon(ResultRow row, long resultVersion)
    {
        if (_quitting || !row.TryMarkIconRequested()) return;
        if (_icons.TryGetCached(row.Hit.Candidate.Target, out var cached))
        {
            if (cached != null) row.Icon = cached;
            return;
        }
        _icons.Load(row.Hit.Candidate.Target, image =>
        {
            if (image == null || _lifetime.IsCancellationRequested) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (!_quitting && _resultVersion == resultVersion) row.Icon = image;
            });
        });
    }

    // 完整界面在首屏结果已经画出且输入停顿后，再按安全上限续填，避免连续打字时每键重扫 2000 条。
    private void ScheduleFullAutoFill()
    {
        _autoFillTimer.Stop();
        if (!SearchChromeLayout.ShouldAutoFill(_chrome.Kind, _rows.Length, _total, _limit)) return;
        _autoFillVersion = _resultVersion;
        _autoFillQuery = _resultQuery;
        _autoFillTimer.Start();
    }

    private void OnAutoFillTick(object? sender, EventArgs e)
    {
        _autoFillTimer.Stop();
        if (_quitting || !IsVisible || _searching || _loading) return;
        if (_resultVersion != _autoFillVersion || _resultQuery != _autoFillQuery) return;
        if (!SearchChromeLayout.ShouldAutoFill(_chrome.Kind, _rows.Length, _total, _limit)) return;
        _limit = SearchChromeLayout.NextLimit(_chrome.Kind, _limit, _total);
        _ = SearchAsync();
    }

    // 切换分类时保留原预览，直到新结果就绪；期间不能打开上一个分类中的条目。
    private bool CurrentResults =>
        _searchSource == _resultSource &&
        (_searchSource != SearchSourceKind.FilesAndApps || _category == _displayedCategory) &&
        SearchResultActivation.CanActivateDisplayed(
            _loading, _searching, _silentRefresh, Results.IsEnabled, _resultQuery, QueryBox.Text, _resultVersion, _inputVersion,
            allowEmptyQuery: _searchSource != SearchSourceKind.FilesAndApps,
            requiresIndexReady: _searchSource == SearchSourceKind.FilesAndApps);
    private async Task OpenAsync(int index)
    {
        if (_opening || !CurrentResults || (uint)index >= _rows.Length) return;
        await OpenCandidateAsync(_rows[index].Hit.Candidate, _resultQuery);
    }

    private async Task OpenCandidateAsync(SearchCandidate candidate, string query)
    {
        if (_opening) return;
        _opening = true;
        var jumpTarget = _dialogJumpSessionTarget;
        Hide();
        try
        {
            // 对话框跳转模式下，只允许跳转到本地文件夹或文件（含 .lnk 解包），绝不误启动应用程序。
            if (jumpTarget != null && _dialogJump != null)
            {
                var jumpPath = ResolveDialogJumpCandidatePath(candidate);
                if (jumpPath == null)
                {
                    SetDialogJumpSession(jumpTarget);
                    ShowSearch();
                    _notice = "对话框跳转模式仅支持选择文件夹或本地文件";
                    return;
                }
                var jump = await _dialogJump.JumpToPathAsync(jumpTarget, jumpPath);
                if (!jump.Succeeded && !jump.UsedClipboardFallback)
                {
                    ShowSearch();
                    _notice = jump.Message ?? "对话框跳转失败";
                }
                else if (jump.UsedClipboardFallback && !string.IsNullOrEmpty(jump.Message))
                {
                    _tray?.ShowBalloonTip(3000, "QBox 文件对话框跳转", jump.Message, System.Windows.Forms.ToolTipIcon.Info);
                }
                return;
            }
            if (TryActivateUnifiedCandidate(candidate))
            {
                return;
            }
            if (_activePathTarget is { IsPathQuery: true, LineNumber: > 0 } && candidate.Kind == SearchItemKind.File)
            {
                var line = _activePathTarget.LineNumber!.Value;
                if (TryOpenFileAtLine(candidate.Target, line, _activePathTarget.ColumnNumber))
                {
                    _notice = null;
                    return;
                }
            }
            var result = await new SearchActions(_history).ActivateAsync(candidate, query,
                (target, token) => Task.Run(() => ShellTargetLauncher.OpenIndexed(target, token), token), _lifetime.Token);
            if (!result.Opened)
            {
                ShowSearch();
                _notice = "打开失败：" + result.Error;
            }
            else
            {
                _notice = result.HistoryError == null ? null : "已打开，历史未保存：" + result.HistoryError;
                await SearchAsync();
                if (result.HistoryError != null) ShowSearch();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _store.Log(error); ShowSearch(); _notice = "打开失败：" + error.Message; }
        finally { _opening = false; RefreshStatus(); }
    }

    private async void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_hotkeyCaptureHandler != null)
        {
            _hotkeyCaptureHandler(e);
            return;
        }
        if (e.Key == Key.ImeProcessed) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        if (key == Key.Escape && _previewOpen) { ClosePreview(); e.Handled = true; }
        else if (key == Key.Escape) { Hide(); e.Handled = true; }
        else if (key == Key.F11 && _chrome.Kind == SearchChromeKind.Full) { ToggleFullMaximize(); e.Handled = true; }
        else if (_chrome.Kind == SearchChromeKind.Full && _page != "Search") return;
        else if (key == Key.F4 && modifiers == ModifierKeys.None)
        { e.Handled = true; ToggleFilePreview(); }
        else if (modifiers == ModifierKeys.Control && key == Key.K && CurrentResults && Results.SelectedItem is ResultRow actionRow)
        { e.Handled = true; ShowResultActionPanel(actionRow.Hit.Candidate, _resultQuery, _resultVersion); }
        else if (modifiers == ModifierKeys.Control && key == Key.R) { e.Handled = true; await ReloadAsync(); }
        // 本机数字组合键已与截图工具冲突；只有用户启用后才提供 Alt 数字入口。
        else if (_settings.ResultShortcuts && modifiers == ModifierKeys.Alt && key >= Key.D1 && key <= Key.D9)
        { e.Handled = true; await OpenAsync((int)key - (int)Key.D1); }
        else if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.C && CurrentResults && Results.SelectedItem is ResultRow selected)
        {
            if (IsUnifiedCandidate(selected.Hit.Candidate)) { CopyUnifiedCandidate(selected.Hit.Candidate); e.Handled = true; return; }
            try { System.Windows.Clipboard.SetText(selected.Hit.Candidate.Target); _notice = selected.Hit.Candidate.AppUserModelId == null ? "已复制路径" : "已复制应用入口"; RefreshStatus(); }
            catch (System.Runtime.InteropServices.COMException error) { _store.Log(error); _notice = "剪贴板暂时不可用"; RefreshStatus(); }
            e.Handled = true;
        }
        else if (key == Key.Tab && modifiers == ModifierKeys.None && _activePathTarget.IsPathQuery && CurrentResults && Results.SelectedItem is ResultRow pathRow)
        {
            e.Handled = true;
            var completed = pathRow.Hit.Candidate.Kind == SearchItemKind.Directory && !pathRow.Target.EndsWith('\\')
                ? pathRow.Target + "\\"
                : pathRow.Target;
            QueryBox.Text = completed;
            QueryBox.CaretIndex = completed.Length;
        }
        else if (key == Key.Back && modifiers == ModifierKeys.None && _activePathTarget.IsPathQuery &&
                 QueryBox.SelectionLength == 0 && QueryBox.CaretIndex == QueryBox.Text.Length &&
                 QueryBox.Text.EndsWith('\\'))
        {
            var parent = PathNavigationParser.GetParentDirectory(QueryBox.Text);
            if (parent != null)
            {
                e.Handled = true;
                QueryBox.Text = parent;
                QueryBox.CaretIndex = parent.Length;
            }
        }
        else if (key == Key.Enter && modifiers == ModifierKeys.None) { e.Handled = true; await OpenAsync(Results.SelectedIndex); }
        else if ((key == Key.Down || key == Key.Up) && modifiers == ModifierKeys.None && QueryBox.Text.Length != 0 && _rows.Length != 0)
        {
            if (_chrome.Kind != SearchChromeKind.Full && _chrome.OnQueryText(QueryBox.Text)) ApplyChrome();
            if (!CurrentResults) { e.Handled = true; return; }
            Results.SelectedIndex = (Results.SelectedIndex + (key == Key.Down ? 1 : -1) + _rows.Length) % _rows.Length;
            Results.ScrollIntoView(Results.SelectedItem);
            e.Handled = true;
        }
    }
    private void OnResultPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _resultPressItem = null;
        if (e.ChangedButton != MouseButton.Left || e.ClickCount != 1) return;
        if (e.OriginalSource is not DependencyObject source || IsScrollChrome(source)) return;
        if (ItemsControl.ContainerFromElement(Results, source) is ListBoxItem item)
        {
            // 结果行不接收键盘焦点，显式选中才能让预览跟随鼠标，同时保留搜索框输入。
            if (FilePreviewEnabled)
            {
                item.IsSelected = true;
                return;
            }
            _resultPressItem = item;
            _resultPressPosition = e.GetPosition(Results);
        }
    }

    private async void OnResultPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var item = _resultPressItem;
        _resultPressItem = null;
        // 仅预览开启时单击改为选中，双击与 Enter 仍沿用原来的身份校验。
        if (FilePreviewEnabled) return;
        if (item == null || e.OriginalSource is not DependencyObject source) return;
        var delta = e.GetPosition(Results) - _resultPressPosition;
        var sameItem = ReferenceEquals(ItemsControl.ContainerFromElement(Results, source), item);
        if (!SearchResultActivation.ShouldOpenOnRelease(
            e.ChangedButton == MouseButton.Left, e.ClickCount, IsScrollChrome(source), sameItem,
            delta.X, delta.Y, SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance))
            return;
        if (item.DataContext is not ResultRow row) return;
        e.Handled = true;
        await OpenAsync(Array.IndexOf(_rows, row));
    }

    private static bool IsScrollChrome(DependencyObject? item)
    {
        for (; item != null; item = item is Visual ? VisualTreeHelper.GetParent(item) : LogicalTreeHelper.GetParent(item))
        {
            if (item is ScrollBar or Thumb) return true;
        }
        return false;
    }

    private async void OnResultDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(Results, source) is ListBoxItem item)
            await OpenAsync(Results.ItemContainerGenerator.IndexFromContainer(item));
    }

    private void OnResultPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(Results, source) is ListBoxItem item)
        {
            item.IsSelected = true;
        }
    }

    private sealed record ResultActionItem(string Label, bool Enabled, Action Execute, bool SeparatorBefore = false);
    private System.Windows.Controls.Primitives.Popup? _resultActionPopup;

    private List<ResultActionItem> BuildResultActions(SearchCandidate candidate, string query)
    {
        if (TryBuildUnifiedResultActions(candidate) is { } unifiedActions) return unifiedActions;
        var actions = new List<ResultActionItem>(12);
        var target = candidate.Target;
        var isApp = candidate.AppUserModelId != null;
        var isExistingFile = !isApp && File.Exists(target);
        var isExistingDir = !isApp && Directory.Exists(target);

        actions.Add(new("打开 (Enter)", true, () => _ = OpenCandidateAsync(candidate, query)));
        actions.Add(new(FilePreviewEnabled ? "关闭预览 (F4)" : "预览 (F4)", true, ToggleFilePreview));
        actions.Add(new("打开所在文件夹", !isApp && (isExistingFile || isExistingDir), () => RevealResultInExplorer(target)));
        if (!isApp && (isExistingFile || isExistingDir))
        {
            var folder = isExistingDir ? target : Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(folder))
                actions.Add(new("在终端中打开", true, () => OpenInTerminal(folder)));
        }

        var ext = isApp ? "" : Path.GetExtension(target).ToLowerInvariant();
        if (ext is ".exe" or ".lnk" or ".bat" or ".cmd" or ".ps1")
            actions.Add(new("以管理员身份运行", isExistingFile, () => RunResultAsAdmin(target)));

        if (isExistingFile || isExistingDir)
            actions.Add(new("复制文件", true, () => CopyFileToClipboard(target), SeparatorBefore: true));
        actions.Add(new(isApp ? "复制应用入口" : "复制完整路径 (Ctrl+Shift+C)", true,
            () => CopyTextNotice(target, isApp ? "已复制应用入口" : "已复制路径"),
            SeparatorBefore: !(isExistingFile || isExistingDir)));
        actions.Add(new("复制名称", true, () => CopyTextNotice(candidate.Name, "已复制名称")));

        if (isExistingFile)
        {
            actions.Add(new("使用记事本编辑", true, () => LaunchWithEditor("notepad.exe", target), SeparatorBefore: true));
            var codeExe = FindVsCodeExecutable();
            if (codeExe != null)
                actions.Add(new("使用 VS Code 编辑", true, () => LaunchWithEditor(codeExe, target)));
            actions.Add(new("属性", true, () => ShowShellProperties(target)));
        }
        return actions;
    }

    private void OnResultContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (!CurrentResults || Results.SelectedItem is not ResultRow row || Results.ContextMenu is not { } menu)
        {
            e.Handled = true;
            return;
        }

        menu.Items.Clear();
        foreach (var action in BuildResultActions(row.Hit.Candidate, _resultQuery))
        {
            if (action.SeparatorBefore && menu.Items.Count > 0) menu.Items.Add(new Separator());
            var mi = new MenuItem { Header = action.Label, IsEnabled = action.Enabled };
            mi.Click += (_, _) => action.Execute();
            menu.Items.Add(mi);
        }
    }

    /// <summary>
    /// Ctrl+K 键盘结果操作面板：与右键菜单共用动作定义，执行前复核结果版本与目标身份。
    /// </summary>
    private void ShowResultActionPanel(SearchCandidate candidate, string query, long version)
    {
        if (_resultActionPopup != null) _resultActionPopup.IsOpen = false;
        var actions = BuildResultActions(candidate, query).Where(a => a.Enabled).ToList();
        if (actions.Count == 0) return;

        var list = new ListBox
        {
            MinWidth = 240,
            MaxHeight = 320,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            DisplayMemberPath = nameof(ResultActionItem.Label),
            ItemsSource = actions,
            SelectedIndex = 0
        };
        var border = new Border
        {
            Background = (Brush)FindResource("WarmSurface"),
            BorderBrush = (Brush)FindResource("WarmBorder"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(6),
            Child = list
        };
        var popup = new System.Windows.Controls.Primitives.Popup
        {
            PlacementTarget = Results,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Center,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = System.Windows.Controls.Primitives.PopupAnimation.Fade,
            Child = border
        };
        _resultActionPopup = popup;

        void ExecuteSelected()
        {
            if (list.SelectedItem is not ResultActionItem chosen) return;
            popup.IsOpen = false;
            // 结果已刷新或目标变化时放弃执行，避免对错误行触发操作。
            if (_resultVersion != version || !CurrentResults ||
                Results.SelectedItem is not ResultRow current || current.Hit.Candidate.Id != candidate.Id)
            {
                _notice = "搜索结果已更新，请重新选择后再操作";
                RefreshStatus();
                return;
            }
            if (!IsUnifiedCandidate(candidate) && candidate.AppUserModelId == null && !File.Exists(candidate.Target) && !Directory.Exists(candidate.Target))
            {
                _notice = "目标已移动或删除，无法执行操作";
                RefreshStatus();
                return;
            }
            chosen.Execute();
        }

        list.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                popup.IsOpen = false;
                FocusQueryBox();
            }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
                ExecuteSelected();
            }
        };
        list.MouseDoubleClick += (_, _) => ExecuteSelected();
        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_resultActionPopup, popup)) _resultActionPopup = null;
            if (IsVisible) FocusQueryBox();
        };
        popup.IsOpen = true;
        Dispatcher.BeginInvoke(() => list.Focus());
    }

    private void OpenInTerminal(string directory)
    {
        try
        {
            var wt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", "wt.exe");
            var hasWt = File.Exists(wt);
            var psi = hasWt
                ? new ProcessStartInfo(wt) { UseShellExecute = false }
                : new ProcessStartInfo("powershell.exe") { UseShellExecute = true, WorkingDirectory = directory };
            if (hasWt)
            {
                psi.ArgumentList.Add("-d");
                psi.ArgumentList.Add(directory);
            }
            using var p = Process.Start(psi);
        }
        catch (Exception error)
        {
            _store.Log(error);
            _notice = "打开终端失败：" + error.Message;
            RefreshStatus();
        }
    }

    private void CopyTextNotice(string text, string notice)
    {
        try
        {
            System.Windows.Clipboard.SetText(text);
            _notice = notice;
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            _store.Log(error);
            _notice = "剪贴板暂时不可用";
        }
        RefreshStatus();
    }

    private void CopyFileToClipboard(string path)
    {
        try
        {
            var list = new System.Collections.Specialized.StringCollection { path };
            System.Windows.Clipboard.SetFileDropList(list);
            _notice = "已复制文件到剪贴板";
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            _store.Log(error);
            _notice = "剪贴板暂时不可用";
        }
        RefreshStatus();
    }

    private void RevealResultInExplorer(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                using var p = Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else if (Directory.Exists(path))
            {
                using var p = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
        }
        catch (Exception error) { _store.Log(error); _notice = "打开文件夹失败：" + error.Message; RefreshStatus(); }
    }

    private void RunResultAsAdmin(string path)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "runas" });
        }
        catch (Exception error) { _store.Log(error); _notice = "管理员启动失败：" + error.Message; RefreshStatus(); }
    }

    private async Task SearchPathModeAsync(PathNavigationTarget target, string query, long version, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        var items = new List<SearchHit>();
        string? emptyMessage = null;
        try
        {
            await Task.Run(() =>
            {
                if (target.ExistsAsFile)
                {
                    var name = Path.GetFileName(target.ExpandedPath);
                    var candidate = new SearchCandidate("path:" + target.ExpandedPath, name, target.ExpandedPath, SearchItemKind.File);
                    items.Add(new SearchHit(candidate, new QBox.Core.Matching.MatchResult(true, 1000, []), RankGroup.Ordinary, default));
                    return;
                }
                if (target.DirectoryToList == null)
                {
                    emptyMessage = "路径不存在";
                    return;
                }
                var prefix = target.FilterPrefix ?? "";
                foreach (var entry in Directory.EnumerateFileSystemEntries(target.DirectoryToList))
                {
                    token.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(entry);
                    if (prefix.Length > 0 && !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var isDir = Directory.Exists(entry);
                    var candidate = new SearchCandidate("path:" + entry, name, entry,
                        isDir ? SearchItemKind.Directory : SearchItemKind.File);
                    items.Add(new SearchHit(candidate, new QBox.Core.Matching.MatchResult(true, 100, []), RankGroup.Ordinary, default));
                    if (items.Count >= 200) break;
                }
            }, token);
        }
        catch (OperationCanceledException) { return; }
        catch (UnauthorizedAccessException) { emptyMessage = "无权限访问该目录"; }
        catch (IOException ex) { emptyMessage = "无法读取目录：" + ex.Message; }

        if (version != _inputVersion || token.IsCancellationRequested) return;
        _resultVersion = version;
        _resultQuery = query;
        _searchElapsed = Stopwatch.GetElapsedTime(started);
        _total = items.Count;
        _rows = items.Select((hit, i) =>
        {
            var placeholder = (ImageSource)FindResource(hit.Candidate.Kind == SearchItemKind.Directory ? "FolderIcon" : "FileIcon");
            return new ResultRow(hit, i, placeholder, _settings.ResultShortcuts);
        }).ToArray();
        _searching = false;
        _silentRefresh = false;
        _notice = target.LineNumber is > 0 && target.ExistsAsFile
            ? $"Enter 使用编辑器定位至第 {target.LineNumber} 行（未配置时普通打开）"
            : null;
        _resultSource = SearchSourceKind.FilesAndApps;
        PublishSearchRows();
        EmptyPanel.Visibility = _rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_rows.Length == 0) SetEmpty(emptyMessage ?? "当前目录为空", "支持 Tab 补全，尾部为空时 Backspace 返回上一层。", false);
        for (var i = 0; i < Math.Min(_rows.Length, 16); i++) RequestRowIcon(_rows[i], _resultVersion);
        if (_chrome.Kind != SearchChromeKind.Compact) ApplyChrome();
        RefreshStatus();
    }

    private bool TryOpenFileAtLine(string filePath, int line, int? column)
    {
        var editor = !string.IsNullOrWhiteSpace(_settings.PreferredEditorPath) && File.Exists(_settings.PreferredEditorPath)
            ? _settings.PreferredEditorPath
            : FindVsCodeExecutable();
        if (string.IsNullOrWhiteSpace(editor)) return false;
        try
        {
            var psi = new ProcessStartInfo(editor) { UseShellExecute = false };
            var name = Path.GetFileNameWithoutExtension(editor);
            if (name.Contains("code", StringComparison.OrdinalIgnoreCase) || name.Contains("cursor", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add("-g");
                psi.ArgumentList.Add(column is > 0 ? $"{filePath}:{line}:{column}" : $"{filePath}:{line}");
            }
            else if (name.Contains("notepad++", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add($"-n{line}");
                psi.ArgumentList.Add(filePath);
            }
            else
            {
                psi.ArgumentList.Add(filePath);
            }
            using var p = Process.Start(psi);
            return true;
        }
        catch (Exception error)
        {
            _store.Log(error);
            return false;
        }
    }

    private void LaunchWithEditor(string editorExe, string filePath)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(editorExe, $"\"{filePath}\"") { UseShellExecute = true });
        }
        catch (Exception error) { _store.Log(error); _notice = "打开编辑器失败：" + error.Message; RefreshStatus(); }
    }

    private void ShowShellProperties(string path)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "properties" });
        }
        catch (Exception error) { _store.Log(error); _notice = "打开属性失败：" + error.Message; RefreshStatus(); }
    }

    private static string? FindVsCodeExecutable()
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Microsoft VS Code", "Code.exe");
        if (File.Exists(local)) return local;
        var prog = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft VS Code", "Code.exe");
        return File.Exists(prog) ? prog : null;
    }
    private void ApplyChrome()
    {
        if (!IsInitialized || _applyingChrome) return;
        _applyingChrome = true;
        try
        {
            var kind = _chrome.Kind;
            var full = kind == SearchChromeKind.Full;
            var search = !full || _page == "Search";
            ExpandFullButton.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
            CollapseQuickButton.Visibility = full && search ? Visibility.Visible : Visibility.Collapsed;
            TitleBar.Visibility = full ? Visibility.Visible : Visibility.Collapsed;
            Navigation.Visibility = full ? Visibility.Visible : Visibility.Collapsed;
            NavColumn.Width = full ? new GridLength(Width < 700 ? 64 : 170) : new GridLength(0);
            SearchBar.Visibility = search ? Visibility.Visible : Visibility.Collapsed;
            StatusBar.Visibility = full && search ? Visibility.Visible : Visibility.Collapsed;
            ResultsPane.Visibility = search && kind != SearchChromeKind.Compact ? Visibility.Visible : Visibility.Collapsed;
            RefreshCategories();
            ToolHost.Visibility = full && !search ? Visibility.Visible : Visibility.Collapsed;
            ResizeMode = full ? ResizeMode.CanResizeWithGrip : ResizeMode.NoResize;
            // 配合 WindowStyle="None" 移除完整可缩放模式下系统保留的顶部非客户区边框，消除双层横条。
            System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
            {
                CaptionHeight = 0,
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                ResizeBorderThickness = full ? new Thickness(6) : new Thickness(0),
                UseAeroCaptionButtons = false
            });
            var work = SystemParameters.WorkArea;
            MinHeight = 56; MinWidth = Math.Min(480, work.Width);
            if (full)
            {
                MaxWidth = double.PositiveInfinity;
                MaxHeight = double.PositiveInfinity;
                MinHeight = Math.Min(360, work.Height);
                if (_appliedKind != SearchChromeKind.Full && WindowState != WindowState.Maximized)
                {
                    Width = Math.Clamp(_fullWidth, MinWidth, Math.Max(MinWidth, work.Width - 24));
                    Height = Math.Clamp(_fullHeight, MinHeight, Math.Max(MinHeight, work.Height - 24));
                    NavColumn.Width = new GridLength(Width < 700 ? 64 : 170);
                    UpdateNavigation();
                }
            }
            else
            {
                if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
                MaxWidth = Math.Max(MinWidth, work.Width - 24);
                MaxHeight = Math.Max(56, work.Height - 24);
                Width = Math.Clamp(_quickWidth, MinWidth, MaxWidth);
                UpdateLayout();
                Height = Math.Min(Math.Max(PreferredHeight(kind), 56), MaxHeight);
                MinHeight = MaxHeight = Height;
            }
            _appliedKind = kind;
            RefreshFilePreview();
            if (WindowState != WindowState.Maximized) PlaceWindow(false);
        }
        finally { _applyingChrome = false; }
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_applyingChrome || !IsInitialized) return;
        if (_chrome.Kind == SearchChromeKind.Full)
        {
            _fullWidth = ActualWidth; _fullHeight = ActualHeight;
            NavColumn.Width = new GridLength(ActualWidth < 700 ? 64 : 170);
            UpdateNavigation();
        }
        else _quickWidth = ActualWidth;
    }

    private double PreferredHeight(SearchChromeKind kind)
    {
        var border = ShellBorder.BorderThickness.Top + ShellBorder.BorderThickness.Bottom;
        var jumpBanner = DialogJumpBanner.Visibility == Visibility.Visible
            ? Math.Max(DialogJumpBanner.ActualHeight, 30) + DialogJumpBanner.Margin.Top + DialogJumpBanner.Margin.Bottom : 0;
        var search = Math.Max(SearchBar.ActualHeight, 44) + SearchBar.Margin.Top + SearchBar.Margin.Bottom;
        var title = TitleBar.Visibility == Visibility.Visible
            ? Math.Max(TitleBar.ActualHeight, 36) + TitleBar.Margin.Top + TitleBar.Margin.Bottom : 0;
        var status = StatusBar.Visibility == Visibility.Visible ? Math.Max(StatusBar.ActualHeight, 32) : 0;
        if (kind == SearchChromeKind.Compact) return border + jumpBanner + search;
        // 快捷窗口高度按 8 行固定，多出的条目用右侧滚动条翻看；完整界面初始也按 8 行视口，并可再拉高。
        var list = ResultRowHeight * SearchChromeLayout.WindowListRows(kind) + ResultsPane.Margin.Top + ResultsPane.Margin.Bottom;
        var categories = CategoryBar.Visibility == Visibility.Visible ? CategoryBar.Height + CategoryBar.Margin.Bottom : 0;
        return border + title + jumpBanner + search + categories + list + status;
    }

    private void PlaceWindow(bool resetTop)
    {
        if (!IsInitialized) return;
        var work = SystemParameters.WorkArea;
        if (resetTop || !IsVisible)
        {
            Left = work.Left + Math.Max(0, (work.Width - Width) / 2);
            Top = work.Top + Math.Max(16, Math.Min(work.Height * 0.16, work.Height - Height - 16));
            return;
        }
        if (Left + Width > work.Left + work.Width - 8)
            Left = Math.Max(work.Left + 8, work.Left + work.Width - 8 - Width);
        if (Left < work.Left + 8) Left = work.Left + 8;
        if (Top + Height > work.Top + work.Height - 8)
            Top = Math.Max(work.Top + 8, work.Top + work.Height - Height - 8);
        if (Top < work.Top + 8) Top = work.Top + 8;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (IsVisible) ApplyChrome();
    }

    private void SetEmpty(string title, string detail, bool canBuild)
    {
        _rows = [];
        Results.ItemsSource = _rows;
        EmptyTitle.Text = title;
        EmptyDetail.Text = detail;
        EmptyPanel.Visibility = Visibility.Visible;
        BuildButton.Visibility = canBuild ? Visibility.Visible : Visibility.Collapsed;
    }
    private void RefreshStatus()
    {
        if (!IsInitialized) return;
        var syncWarning = StatusBarText.FirstNonEmpty(_workerWarning, _monitorWarning, _indexWarning);
        var snapshot = _snapshotText + (_realtime && syncWarning == null ? " · 实时更新" : "");
        var persistentWarning = StatusBarText.FirstNonEmpty(_indexWarning, _monitorWarning, _catalogWarning, _historyWarning, _workerWarning, _startupWarning);
        var hasCurrentResult = QueryBox.Text.Length != 0 && _resultQuery == QueryBox.Text;
        var summary = $"{_searchElapsed.TotalMilliseconds:0} ms · {_total:N0} 项 · 显示 {_rows.Length} · {snapshot}";
        StatusText.Text = StatusBarText.Format(
            _updateText,
            _loading,
            _notice,
            SearchProgress.ShowSearching(_searching, _silentRefresh),
            hasCurrentResult,
            syncWarning == null ? summary : $"{syncWarning} · {summary}",
            persistentWarning,
            snapshot);
        StatusText.ToolTip = StatusText.Text;
    }

    private void OnMenu(object sender, RoutedEventArgs e)
    {
        var menu = MenuButton.ContextMenu ??= BuildGlobalMenu();
        menu.IsOpen = true;
    }

    private ContextMenu BuildGlobalMenu()
    {
        var menu = new ContextMenu
        {
            PlacementTarget = MenuButton, Placement = PlacementMode.Custom,
            // 菜单向左展开，靠右的工作台也能完整显示进度卡片。
            CustomPopupPlacementCallback = (popup, button, _) =>
                [new CustomPopupPlacement(new Point(button.Width - popup.Width, button.Height), PopupPrimaryAxis.Horizontal)]
        };
        void Item(string text, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = text, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        AddProductUpdateMenuItems(menu);
        Item("打开设置", () => SetPage("Settings"));
        Item("打开数据目录", OpenDataDirectory);
        menu.Items.Add(new Separator());
        Item("退出 QBox", Quit);
        return menu;
    }

    private async Task ChooseIndexDirectoryAsync()
    {
        var picker = new OpenFolderDialog { Title = "选择 QBox 索引目录", Multiselect = false };
        if (Directory.Exists(_indexDirectory)) picker.InitialDirectory = _indexDirectory;
        if (_changingIndexDirectory || picker.ShowDialog(this) != true ||
            string.Equals(_indexDirectory, picker.FolderName, StringComparison.OrdinalIgnoreCase)) return;
        _changingIndexDirectory = true;
        ++_watchGeneration;
        try
        {
            if (_update != null)
            {
                _update.Cancel();
                _updateCts?.Cancel();
                if (_updateFinished != null) await _updateFinished.Task;
            }
            _workerWarning = null;
            _indexDirectory = picker.FolderName;
            _settings = _settings with { IndexDirectory = _indexDirectory };
            SaveSettings();
            await ReloadAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _store.Log(error);
            _notice = "无法切换索引目录：" + error.Message;
            RefreshStatus();
        }
        finally { _changingIndexDirectory = false; }
        if (_settings.AutoUpdate && !_quitting) _ = UpdateAsync();
    }
    private void SaveSettings()
    {
        try { _store.Save(_settings); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _store.Log(error); _notice = "设置未保存：" + error.Message; }
    }
    private async void OnUpdate(object sender, RoutedEventArgs e) => await UpdateAsync();
    private int _watchGeneration;
    private readonly Func<ProcessStartInfo, Process?> _launchIndexWorker = Process.Start;
    private long _lastWatchRetry = -1;

    private async Task RecoverIndexAsync(int generation, string directory)
    {
        if (!_settings.AutoUpdate || _quitting || _changingIndexDirectory || generation != _watchGeneration) return;
        // 重新提权可能触发 UAC。短时间内连续退出只尝试一次，取消授权后不再自动弹窗。
        if (_lastWatchRetry >= 0 && Environment.TickCount64 - _lastWatchRetry < 1_800_000)
        {
            _notice = null;
            LogWatch("watch-retry limited");
            _workerWarning = "实时索引已停止，请点击“更新索引”恢复";
            RefreshStatus();
            return;
        }
        _notice = null;
        _workerWarning = "实时索引意外停止，10 秒后尝试恢复";
        LogWatch("watch-retry pending");
        RefreshStatus();
        try { await Task.Delay(TimeSpan.FromSeconds(10), _lifetime.Token); }
        catch (OperationCanceledException) { return; }
        if (_quitting || !_settings.AutoUpdate || _changingIndexDirectory || directory != _indexDirectory ||
            generation != _watchGeneration || _update != null) return;
        _lastWatchRetry = Environment.TickCount64;
        LogWatch("watch-retry start");
        await UpdateAsync();
    }

    private async Task UpdateAsync()
    {
        if (_update != null || _quitting || _changingIndexDirectory) return;
        _notice = null;
        try { _update = new(_options, _indexDirectory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { _store.Log(error); _notice = "无法准备索引更新：" + error.Message; RefreshStatus(); return; }
        var job = _update;
        var generation = ++_watchGeneration;
        var directory = _indexDirectory;
        var started = Environment.TickCount64;
        _workerWarning = null;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _updateCts = cancellation;
        _updateFinished = finished;
        _updateText = "正在等待 Windows 管理员授权…";
        BuildButton.IsEnabled = false;
        RefreshStatus();
        try
        {
            await Task.Run(() => job.Start(_launchIndexWorker), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!IsVisible)
            {
                job.SetIdle(true);
                _idleReclaim.Start();
            }
            var exitedPolls = 0;
            while (!cancellation.IsCancellationRequested)
            {
                var status = job.Read();
                if (job.HasExited && (status == null || status.State is "Running" or "Watching"))
                {
                    if (++exitedPolls >= 3) throw new IOException("索引更新进程提前退出，请查看数据目录中的日志");
                }
                if (status != null)
                {
                    var current = status.Drives.LastOrDefault();
                    _updateText = status.State == "Watching" ? null : current == null ? "正在准备更新…" : $"{current.Drive} {current.Stage} · {current.Files:N0} 项";
                    if (status.State == "Watching")
                    {
                        _workerWarning = StatusBarText.IndexWarning(status.Error,
                            status.Drives.Select(d => (d.Drive, d.Error)), _indexes.Select(i => i.Geometry.Root));
                        var healthy = _workerWarning == null && status.Drives.Length != 0;
                        if (healthy && !_realtime) LogWatch("watch-ready");
                        _realtime = healthy;
                    }
                    RefreshStatus();
                    if (status.State is not ("Running" or "Watching"))
                    {
                        _notice = status.State switch
                        {
                            "Completed" => null,
                            "Cancelled" => "索引更新已取消，保留上次完成的快照。",
                            _ => status.Error ?? string.Join("；", status.Drives.Where(d => d.Error != null).Select(d => d.Drive + " " + d.Error))
                        };
                        var notice = _notice;
                        if (job.CancelRequested && !_changingIndexDirectory && !_quitting) await ReloadAsync(true);
                        _notice = notice;
                        break;
                    }
                }
                await Task.Delay(400, cancellation.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { _notice = "已取消管理员授权。"; _workerWarning = "实时索引未启动，请点击“更新索引”恢复"; }
        catch (Exception error) { _store.Log(error); _notice = "索引更新未完成：" + error.Message; }
        finally
        {
            try
            {
                // 切换目录前等提权进程读到取消文件并释放旧目录。
                if (_changingIndexDirectory && cancellation.IsCancellationRequested) await job.WaitForExitAsync();
            }
            finally
            {
                var unexpected = job.Started && !job.CancelRequested && !cancellation.IsCancellationRequested;
                var reason = job.CancelRequested ? "requested" : unexpected ? "unexpected" : "stopped";
                var stage = $"watch-exit reason={reason} code={job.ExitCode?.ToString() ?? "unknown"}";
                _ = Task.Run(() => IndexMetrics.Write(_options.StateDirectory, "ui", stage, started, ""));
                job.Dispose();
                _update = null;
                _updateCts = null;
                _updateFinished = null;
                _updateText = null;
                _realtime = false;
                BuildButton.IsEnabled = true;
                RefreshStatus();
                finished.TrySetResult();
                if (unexpected) _ = RecoverIndexAsync(generation, directory);
            }
        }
    }

    private async Task MonitorIndexesAsync()
    {
        if (_monitorRunning) return;
        _monitorRunning = true;
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                // 窗口隐藏时放宽增量检查周期至 10 秒，唤出时由信号量立即唤醒同步。
                await _monitorWake.WaitAsync(!IsVisible ? 10_000 : IndexPressure.Load() >= 75 ? 1500 : 500, _lifetime.Token);
                if (_loading) continue;
                var before = _liveIndexes; var directory = _indexDirectory;
                var failed = _failedIndexes; var pathCount = _indexPathCount; var retryAt = _indexRetryAt;
                _refreshingIndexes = true;
                try
                {
                    var after = await Task.Run(() =>
                    {
                        var count = Directory.Exists(directory) ? Directory.GetFiles(directory, "*.qbi").Length : 0;
                        if (count != pathCount || DateTimeOffset.UtcNow >= retryAt) throw new IndexBaseChangedException();
                        return before.Select(source => failed.Contains(source.Path) ? source : source.Refresh(_lifetime.Token)).ToArray();
                    }, _lifetime.Token);
                    if (!ReferenceEquals(before, _liveIndexes) || directory != _indexDirectory) continue;
                    _monitorWarning = null;
                    if (after.Where((source, i) => !ReferenceEquals(source, before[i])).Any())
                    {
                        var contentChanged = after.Where((source, i) => !source.View.HasSameSearchContent(before[i].View)).Any();
                        if (after.Where((source, i) => source.View.HasShortcutChangesFrom(before[i].View, ShortcutRoots)).Any())
                            _catalogState.MarkShortcutSourceChanged();
                        if (contentChanged) MigrateHistory(before.Select(source => source.View).ToArray(), after.Select(source => source.View).ToArray());
                        _liveIndexes = after;
                        if (contentChanged && _rustRequested && _rustEngine is { } rust)
                        {
                            try
                            {
                                var refresh = await Task.Run(() => rust.Refresh(null), _lifetime.Token);
                                if (refresh == RustRefreshResult.BaseChanged)
                                {
                                    await ReloadAsync(true);
                                    continue;
                                }
                            }
                            catch (OperationCanceledException) { }
                            catch (Exception error) when (IsRustError(error)) { DisableRust(error); }
                        }
                        // 即使查询文本未变，也取消旧视图的查询，防止更新后又展示已删除项。
                        if (contentChanged)
                        {
                            await SearchAsync();
                            ScheduleIndexReclaim();
                        }
                    }
                    // 窗口隐藏时不做 30 秒周期性全量扫描，仅在快捷方式目录发生实际变更时刷新。
                    var refreshInterval = IsVisible ? CatalogRefreshInterval : (TimeSpan?)null;
                    if (_catalogState.ShouldStart(DateTimeOffset.UtcNow, refreshInterval)) _ = RefreshCatalogsAsync();
                }
                catch (IndexBaseChangedException) { await ReloadAsync(true); }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    _monitorWarning = "实时索引暂不可读，保留上次结果：" + error.Message; RefreshStatus();
                    await Task.Delay(2500, _lifetime.Token);
                }
                finally { _refreshingIndexes = false; }
            }
        }
        catch (OperationCanceledException) { }
        finally { _monitorRunning = false; _monitorWake.Dispose(); }
    }

    private void MigrateHistory(LiveVolumeIndex[] before, LiveVolumeIndex[] after)
    {
        try { _history.ReassignTargets(IndexHistoryMigration.Plan(_history.Snapshot, before, after)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { _store.Log(error); _notice = "索引已更新，历史迁移未保存：" + error.Message; }
    }

    private static bool IsRustError(Exception error) =>
        error is InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException
            or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException;

    private void DisableRust(Exception error)
    {
        if (Interlocked.Exchange(ref _rustDisabled, 1) == 0) _store.Log(error);
    }

    private async Task RefreshCatalogsAsync()
    {
        if (!_catalogState.TryBegin(out var capturedVersion)) return;
        using var request = _catalogs.Begin();
        var indexes = _indexes;
        var liveSources = _liveIndexes;
        var live = liveSources.Select(source => source.View).ToArray();
        var succeeded = false;
        try
        {
            var result = await Task.Run(() => (Shortcuts: ShortcutCatalog.Load(live, request.Token),
                Applications: PackagedApplicationCatalog.Load(request.Token)), request.Token);
            // 采集期间若基础索引或实时索引（快捷方式来源）已更新，丢弃本次陈旧结果并等待立即重刷。
            if (!_catalogs.IsCurrent(request) || !ReferenceEquals(indexes, _indexes) ||
                !ReferenceEquals(liveSources, _liveIndexes) || !_catalogState.CanPublish(capturedVersion))
                return;
            var changed = !_shortcuts.HasSameSearchContent(result.Shortcuts);
            if (changed) _shortcuts = result.Shortcuts;
            if (result.Applications.Warning == null)
            {
                _catalogWarning = null;
                if (!_applications.HasSameSearchContent(result.Applications)) { _applications = result.Applications; changed = true; }
            }
            else _catalogWarning = result.Applications.Warning;
            if (_rustRequested && _rustEngine is { } rust && Volatile.Read(ref _rustDisabled) == 0)
            {
                try
                {
                    var catalogs = EngineCatalogSnapshot.Create(_applications, _shortcuts);
                    var refresh = await Task.Run(() => rust.Refresh(catalogs), request.Token);
                    if (refresh == RustRefreshResult.BaseChanged)
                    {
                        await ReloadAsync(true);
                        succeeded = true;
                        return;
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception error) when (IsRustError(error))
                {
                    DisableRust(error);
                    changed = true;
                }
            }
            if (changed) await SearchAsync();
            else RefreshStatus();
            succeeded = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        { _store.Log(error); _catalogWarning = "应用列表稍后重试：" + error.Message; }
        finally
        {
            if (_catalogState.Complete(capturedVersion, DateTimeOffset.UtcNow, succeeded) && !_quitting && !_lifetime.IsCancellationRequested)
                _ = RefreshCatalogsAsync();
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e) { if (!_quitting) { e.Cancel = true; Hide(); } }
    private bool _quitPreparing;

    private void Quit() => _ = RequestQuitAsync();

    /// <summary>
    /// 所有主动退出入口共用的可失败退出准备流程：确认剪贴板最后一条记录已提交后再执行不可逆资源释放。
    /// </summary>
    internal async Task<bool> RequestQuitAsync(Func<bool>? onReadyBeforeShutdown = null)
    {
        if (_quitting || _quitPreparing) return false;
        _quitPreparing = true;
        try
        {
            if (_clipboard != null)
            {
                while (true)
                {
                    var save = await _clipboard.PrepareShutdownAsync(TimeSpan.FromSeconds(5));
                    if (save.Status == ClipboardSaveStatus.Committed) break;
                    var retry = System.Windows.MessageBox.Show(
                        this,
                        $"{save.ErrorMessage ?? "剪贴板最后一条记录尚未完成保存。"}{Environment.NewLine}{Environment.NewLine}选择「是」继续等待/重试保存，选择「否」取消退出并返回应用。",
                        "QBox 退出前保存确认",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning,
                        MessageBoxResult.Yes);
                    if (retry != MessageBoxResult.Yes)
                    {
                        _clipboard.ResumeAfterCancelledShutdown();
                        return false;
                    }
                }
            }
            if (onReadyBeforeShutdown != null && !onReadyBeforeShutdown())
            {
                _clipboard?.ResumeAfterCancelledShutdown();
                return false;
            }
            FinalizeQuit();
            return true;
        }
        finally
        {
            _quitPreparing = false;
        }
    }

    private void FinalizeQuit()
    {
        if (_quitting) return;
        _quitting = true;
        try { _update?.Cancel(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _store.Log(error); }
        _idleReclaim.Stop();
        _indexReclaim.Stop();
        UninstallOutsideMouseHook();
        ShutdownUpdatePrompt();
        ShutdownRadialMenu();
        _autoFillTimer.Stop();
        _searchWarmup.Cancel();
        _lifetime.Cancel();
        _rustEngine?.Dispose();
        _rustEngine = null;
        _filePreviews.Dispose();
        _queries.Dispose(); _loads.Dispose(); _catalogs.Dispose(); _icons.Dispose(); _hotkey?.Dispose();
        ShutdownTranslation();
        ShutdownNotes();
        ShutdownDialogJump();
        _desktopOrganizer?.Dispose();
        _capture?.Dispose();
        _clipboardQuick?.ShutdownClose();
        _clipboard?.Dispose();
        if (_tray != null) { var icon = _tray.Icon; _tray.Visible = false; _tray.Dispose(); icon?.Dispose(); }
        Close();
        System.Windows.Application.Current.Shutdown();
    }

    private sealed class UnavailableHistory(string message) : IHistoryPersistence
    {
        public HistorySnapshot Read() => HistorySnapshot.Empty;
        public void Write(HistorySnapshot snapshot) => throw new IOException(message);
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] bool attach);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hwnd);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    private delegate nint MouseHookCallback(int code, nint message, nint data);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern nint SetWindowsHookExW(int kind, MouseHookCallback callback, nint module, uint thread);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? name);
}
