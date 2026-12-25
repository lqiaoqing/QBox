using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using QBox.Core.Organization;
using QBox.Windows;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer : IDisposable
{
    private readonly MainWindow _owner;
    private readonly string _statePath;
    private readonly Action<Exception> _log;
    private readonly Func<string, bool> _setHotkey;
    private readonly DesktopWindowLayer _layer;
    private readonly ShellIconLoader _icons = new(workers: 3);
    private readonly DesktopItemCommands _fileCommands;
    private readonly DispatcherTimer _desktopDebounce;
    private readonly DispatcherTimer _hostDebounce;
    private readonly DispatcherTimer _imageRefreshTimer;
    private Task<bool>? _takeover;
    private CancellationTokenSource? _takeoverCancellation;
    private readonly List<(string Old, string New)> _renames = [];
    private readonly HashSet<string> _removed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Point> _newIconLocations = new(StringComparer.OrdinalIgnoreCase);
    private DesktopFileWatcher? _watcher;
    private int _refreshRetries;
    private readonly Dictionary<Guid, DesktopBoxWindow> _windows = [];
    private readonly Dictionary<string, DesktopCanvasWindow> _canvases = new(StringComparer.OrdinalIgnoreCase);
    private readonly SnapGuideWindow _guides = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly int _taskbarCreated = DesktopWindowLayer.TaskbarCreatedMessage;
    private HwndSource? _source;
    private DesktopOrganizerState _state = DesktopOrganizerState.Empty;
    private DesktopWallpaperSnapshot? _wallpaper;
    private DesktopIconSnapshot? _snapshot;
    private Button? _inactiveWidgetButton;
    private TextBlock? _message;
    private string? _loadFailure;
    private string _status = "";
    private bool _hidden, _busy, _queued, _disposed, _transferring;
    private bool _readingCatalog, _catalogOutdated;
    private bool _hostInterrupted, _replaceHost;
    private string? _lastTopologySignature;
    private string _hostTrigger = "refresh";
    private int _hostRetries;
    private (DesktopAction Action, bool RestoreOnly)? _queuedAction;
    private nint _interactingHandle;
    private string? _pendingAutoRenameTarget;
    private long _pendingAutoRenameExpiresAt;

    internal DesktopOrganizer(MainWindow owner, string directory, Action<Exception> log, Func<string, bool> setHotkey)
    {
        _owner = owner;
        _statePath = Path.Combine(directory, "desktop-organization.json");
        _log = log;
        _setHotkey = setHotkey;
        _fileCommands = new(Open, RenameDesktopIcon, QueueIconUpdate, Report, PlaceCutIcons)
        {
            NewFolder = CreateFolder, History = ApplyHistory, FilesChanged = _history.FileOperation, Zoom = ZoomDesktop,
            Recycled = paths => PresentFileChange(null, paths)
        };
        _zoomTimer = new(DispatcherPriority.Background, owner.Dispatcher) { Interval = TimeSpan.FromMilliseconds(40) };
        _zoomTimer.Tick += (_, _) => FlushZoom();
        _desktopDebounce = new(DispatcherPriority.Background, owner.Dispatcher) { Interval = TimeSpan.FromMilliseconds(220) };
        _desktopDebounce.Tick += (_, _) => _ = RefreshIconCatalogAsync();
        _hostDebounce = new(DispatcherPriority.Background, owner.Dispatcher) { Interval = TimeSpan.FromMilliseconds(360) };
        _hostDebounce.Tick += (_, _) => _ = RecoverDesktopHostAsync();
        _imageRefreshTimer = new(DispatcherPriority.Background, owner.Dispatcher) { Interval = TimeSpan.FromMilliseconds(32) };
        _imageRefreshTimer.Tick += (_, _) => RefreshImages();
        try { _state = DesktopOrganizerStateFile.Read(_statePath, DesktopStore.WriteJson); }
        catch (Exception error) when (IsFileError(error) || error is JsonException or InvalidOperationException or FormatException)
        {
            _log(error);
            _loadFailure = "桌面整理配置无法读取，原文件已保留。";
        }
        _layer = new();
    }

    internal void Start(bool restoreOnLaunch)
    {
        _source = PresentationSource.FromVisual(_owner) as HwndSource
            ?? HwndSource.FromHwnd(new WindowInteropHelper(_owner).Handle);
        _source?.AddHook(HandleHostMessage);
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        if (!_setHotkey(_state.Hotkey)) Report("桌面整理快捷键不可用。");
        SyncDesktopMenu();
        if (IsRegularState && _loadFailure == null)
        {
            try
            {
                if (InstalledExecutable() is { } installed) WriteStartup(_state.StartWithWindows, installed);
            }
            catch (Exception error) when (IsFileError(error) || error is COMException)
            { _log(error); Report("无法更新 QBox 登录启动入口。"); }
        }
        SyncWidgets();
        if (restoreOnLaunch && _state.Enabled) _ = RunCommandAsync(DesktopAction.Organize, restoreOnly: true);
    }

    internal bool ContextMenuEnabled => _state.DesktopContextMenu;
    internal bool CanUseArrangement(DesktopAction action) => DesktopActions.CanUseArrangement(action, _state.Enabled);
    internal bool ArrangementActive => _state.Enabled;

    internal bool ContextMenuAvailable => _state.Enabled || _state.DesktopContextMenu;

    internal void SyncDesktopMenu() => SyncDesktopMenu(_state.Enabled);

    private void SyncDesktopMenu(bool arrangementActive)
    {
        if (!IsRegularState || _loadFailure != null) return;
        try { DesktopOrganizerMenu.SetEnabled(arrangementActive || _state.DesktopContextMenu, IntegrationExecutable(), arrangementActive); }
        catch (Exception error) when (IsFileError(error) || error is ArgumentException)
        {
            _log(error);
            if (!_disposed) Report("无法更新 QBox 桌面右键入口。");
        }
    }

    internal void SetContextMenu(bool enabled)
    {
        if (!IsRegularState) { Report("独立测试配置不写入系统右键菜单。"); return; }
        try
        {
            var exe = IntegrationExecutable();
            DesktopOrganizerMenu.SetEnabled(enabled || _state.Enabled, exe, _state.Enabled);
            if (!Save(_state with { DesktopContextMenu = enabled }))
                DesktopOrganizerMenu.SetEnabled(ContextMenuAvailable, exe, _state.Enabled);
        }
        catch (Exception error) when (IsFileError(error) || error is ArgumentException)
        {
            _log(error);
            Report(error.Message);
        }
    }

    internal void ToggleArrangement() => _ = RunCommandAsync(DesktopAction.ToggleArrangement);

    internal void ToggleVisibility()
    {
        // 托盘的临时收起命令仍可在当前整理会话中隐藏或显示桌面项目。
        if (_snapshot == null) { _ = RunCommandAsync(DesktopAction.Organize, restoreOnly: _state.Enabled); return; }
        if (!_hidden && _canvases.Count == 0)
        {
            try { CaptureNativeMoves(); }
            catch (Exception error) when (IsFileError(error) || error is COMException or InvalidOperationException)
            { _log(error); Report(error.Message); return; }
        }
        _hidden = !_hidden;
        _ = ApplyDesktopPresentationAsync();
    }

    private void ReleaseDesktopCanvas()
    {
        var cancellation = _takeoverCancellation;
        _takeoverCancellation = null;
        _takeover = null;
        cancellation?.Cancel();
        var canvases = _canvases.Values.ToArray();
        _canvases.Clear();
        foreach (var canvas in canvases)
        {
            if (canvas.IsVisible) canvas.Hide();
            canvas.Close();
        }
    }

    private async Task<bool> SyncNativeOverlayAsync()
    {
        if (_snapshot == null) return false;
        if (!_state.NeedsDesktopCanvas(_hidden))
        {
            ReleaseDesktopCanvas();
            return true;
        }
        if (_takeover is { } active) return await active;
        if (_canvases.Count != 0) return true;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _takeoverCancellation = cancellation;
        var takeover = StartDesktopCanvasAsync(_snapshot.NativeView, cancellation.Token);
        if (ReferenceEquals(_takeoverCancellation, cancellation)) _takeover = takeover;
        try { return await takeover; }
        finally
        {
            if (ReferenceEquals(_takeoverCancellation, cancellation))
            {
                _takeoverCancellation = null;
                _takeover = null;
            }
        }
    }

    private async Task<bool> StartDesktopCanvasAsync(nint nativeView, CancellationToken cancellation)
    {
        try
        {
            _wallpaper = DesktopWallpaperProvider.Capture();
            foreach (var screen in Screen.AllScreens)
            {
                var canvas = new DesktopCanvasWindow(screen, _fileCommands, Open, HandleCanvasDrop, PlanCanvasDrop,
                    ShowBackgroundMenu, () => _ = RefreshIconCatalogAsync(manual: true));
                canvas.SetWallpaper(_wallpaper);
                _canvases.Add(screen.DeviceName, canvas);
            }

            // Windows 继续显示旧桌面，待所有屏幕共享的预热预算用完再交接。
            await Task.WhenAll(ImageRequests(looseOnly: true).GroupBy(item => item.PixelSize).Select(group =>
                _icons.PreloadBatchAsync(group.Select(item => item.Target), group.Key, true, TimeSpan.FromMilliseconds(350), cancellation)));
            cancellation.ThrowIfCancellationRequested();
            LoadMissingImages();
            PresentCanvases();
            foreach (var canvas in _canvases.Values)
            {
                canvas.Show();
                canvas.UpdateLayout();
            }
            if (!Arrange()) throw new IOException("无法挂载桌面画布。");
            await _owner.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, cancellation);
            if (NativeDesktopGuard.FindIconList() != nativeView) throw new IOException("Explorer 已更换桌面视图。");
            // 对齐元气桌面：保持原生 SysListView32 可见，由不透明壁纸画布直接覆盖其上，不再启动 Guard 隐藏原生桌面。
            return true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return false; }
        catch (Exception error) when (IsFileError(error) || error is Win32Exception or InvalidOperationException)
        {
            ReleaseDesktopCanvas();
            _log(error);
            Report(error.Message);
            return false;
        }
    }

    private async Task<bool> ApplyDesktopPresentationAsync(bool refreshImages = false)
    {
        var ready = await SyncNativeOverlayAsync();
        if (_disposed || _snapshot == null) return false;
        LoadMissingImages(refreshImages);
        Present();
        Arrange();
        return ready;
    }

    private void ShowBackgroundMenu(HwndSource source, Point point)
    {
        if (_snapshot == null) return;
        var size = _state.LooseIconSize ?? (int)Math.Round(_snapshot.Metrics.IconSize / _snapshot.Metrics.Scale);
        var canvas = _canvases.Values.First(item => item.Handle == source.Handle);
        DesktopFileContextMenu.ShowDesktopBackground(source, (int)point.X, (int)point.Y,
            () => _ = RefreshIconCatalogAsync(manual: true, refreshExplorer: true),
            create => CreateFromShellMenu(create, point),
            action => _ = RunCommandAsync(action), IsWidgetEnabled, SortLooseIcons, _state.LooseSortMode, ResizeLooseIcons, ToggleLooseIcons,
            _state.LooseIconsVisible && !_hidden, size, () => _fileCommands.Paste(canvas),
            () => RememberNewIcon(_fileCommands.Create(true), point, autoRename: true), () => RememberNewIcon(_fileCommands.Create(false), point, autoRename: true),
            _fileCommands.DisplaySettings,
            _fileCommands.PersonalizationSettings, AddNote, AddTodo, _fileCommands.HasCut);
    }

    private void CreateFromShellMenu(Func<bool> create, Point point)
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var before = ReadDesktopEntries(desktop);
        if (!create()) return;

        // Shell 不返回新建路径。只认领命令执行期间唯一出现的项目，避免移动同时写入桌面的其它文件。
        var added = before == null ? null : ReadDesktopEntries(desktop)?.Except(before, StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        RememberNewIcon(added is [var path] ? path : null, point, autoRename: true);
    }

    private string[]? ReadDesktopEntries(string directory)
    {
        if (string.IsNullOrEmpty(directory)) return null;
        try { return Directory.GetFileSystemEntries(directory); }
        catch (Exception error) when (IsFileError(error)) { _log(error); return null; }
    }

    private void RememberNewIcon(string? path, Point point, bool autoRename = false)
    {
        if (path != null)
        {
            _history.FileOperation();
            _newIconLocations[path] = point;
            if (autoRename)
            {
                _pendingAutoRenameTarget = path;
                _pendingAutoRenameExpiresAt = Environment.TickCount64 + 10_000;
            }
            PresentFileChange(path, []);
        }
        QueueIconUpdate();
    }

    internal async Task RunCommandAsync(DesktopAction action, bool restoreOnly = false)
    {
        if (_disposed) return;
        if (_loadFailure is { } failure)
        {
            if (!restoreOnly) _owner.ShowDesktopOrganizerError(failure);
            return;
        }
        if (_busy || _transferring)
        {
            // Shell 文件操作可能弹出对话框并派发快捷键，等传输回调结束再切换桌面。
            if (!restoreOnly || _queuedAction == null) _queuedAction = (action, restoreOnly);
            return;
        }
        if (restoreOnly && !_state.Enabled) return;
        // 等排队中的命令执行时再判断模式，避免快速按两次都启动整理。
        if (action == DesktopAction.ToggleArrangement) action = _state.Enabled ? DesktopAction.Restore : DesktopAction.Organize;
        var widgetAction = DesktopActions.WidgetCommands.FirstOrDefault(command => command.Action == action);
        if (widgetAction.Argument != null) { ToggleWidget(widgetAction.Widget); return; }
        if (!CanUseArrangement(action))
        {
            Report("请先开启桌面整理。");
            return;
        }
        _busy = true;
        try
        {
            if (action == DesktopAction.Restore)
            {
                if (!Save(_state.WithArrangementEnabled(false))) return;
                _hostInterrupted = false;
                Detach();
                SyncDesktopMenu();
                UpdateProjectControls();
                SyncWidgets();
                Report("已恢复 Windows 桌面，整理布局已保存。");
                return;
            }

            var collect = !restoreOnly && action is (DesktopAction.Organize or DesktopAction.ResetInitial);
            var snapshot = !collect && _snapshot is { } cached ? cached :
                await ReadSettledIconCatalogAsync(_snapshot, DesktopIconCatalog.ReadWithPendingFiles, _lifetime.Token);
            if (_disposed) return;
            var next = _state;
            var renames = collect ? ReadPendingRenames(snapshot.Icons) : [];
            foreach (var (before, after) in renames) next = DesktopItemOrganizer.RenameTarget(next, before, after);
            var assignmentsBeforeCollect = next.Assignments.Length;
            var screen = action == DesktopAction.NewBox
                ? Screen.FromPoint(System.Windows.Forms.Cursor.Position) : Screen.PrimaryScreen!;
            Guid? newBox = null;

            if (action == DesktopAction.ResetInitial)
            {
                next = next with { Fences = [], Assignments = [], LooseLayout = [] };
                next = CollectFiles(next, snapshot.Icons, screen, createEmpty: true);
            }
            else if (collect)
            {
                if (next.HasLayout)
                    next = DesktopAutoSnapshotPolicy.TryCaptureAutoSnapshot(next, "整理前", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(2));
                next = CollectFiles(next, snapshot.Icons, screen, createEmpty: !next.HasLayout || next.Fences.Length == 0);
            }
            else if (action == DesktopAction.NewBox)
            {
                var nameIndex = 1;
                while (next.Fences.Any(item => item.Name.Equals($"新建格子{nameIndex}", StringComparison.OrdinalIgnoreCase)))
                    nameIndex++;
                var fence = PlaceNewFence(next, screen, $"新建格子{nameIndex}", fileBox: false);
                if (fence == null) { Report("当前屏幕没有可用格位，请先移动或删除格子。"); return; }
                newBox = fence.Id;
                next = next with { Fences = [.. next.Fences, fence] };
            }

            next = next.WithArrangementEnabled(true);
            if (newBox == null || _snapshot == null)
                next = next with { LooseLayout = CompleteLooseLayout(next, snapshot) };

            if (!restoreOnly) _hidden = false;

            if (_snapshot == null)
            {
                _watcher = new((before, after) => _owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (_disposed || _snapshot == null) return;
                    if (before != null && after != null) _renames.Add((before, after));
                    else if (before != null) _removed.Add(before);
                    QueueIconUpdate();
                }));
            }

            var newlyEnabled = !_state.Enabled;
            if (!Save(next))
            {
                if (_snapshot == null) Detach(resetVisibility: !restoreOnly);
                return;
            }
            _renames.RemoveRange(0, renames.Length);
            _snapshot = snapshot;
            if (newlyEnabled) SyncDesktopMenu();
            var presented = await ApplyDesktopPresentationAsync();
            if (newBox is { } id && _windows.TryGetValue(id, out var window))
                window.BeginRename();
            _hostInterrupted = false;
            if (!presented) return;
            var count = _state.Assignments.Length - assignmentsBeforeCollect;
            Report(action == DesktopAction.Organize && collect ?
                (count == 0 ? "没有待收纳的文件或文件夹。" : $"已收纳 {count} 项到「最近」格。") :
                $"已整理桌面 · {_state.Fences.Length} 个格子");
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (DesktopPlacementException error)
        {
            Report(error.Message);
            if (!restoreOnly) _owner.ShowDesktopOrganizerError(error.Message);
        }
        catch (Exception error) when (IsFileError(error) || error is COMException or InvalidOperationException or Win32Exception or TimeoutException)
        {
            _log(error);
            if (_snapshot == null) Detach(resetVisibility: !restoreOnly);
            Report(error.Message);
            if (!restoreOnly) _owner.ShowDesktopOrganizerError(error.Message);
        }
        finally { FinishActivity(); }
    }

    private sealed class DesktopPlacementException(string message) : Exception(message);

    private DesktopFence? PlaceNewFence(DesktopOrganizerState state, Screen screen, string name, bool fileBox)
    {
        if (!fileBox)
            return FindProjectPlacement(state, screen) is { } placement
                ? new(Guid.NewGuid(), name, Monitor: placement.Monitor, Left: placement.Left, Top: placement.Top,
                    Width: placement.Width, Height: placement.Height, Opacity: .5,
                    MonitorDeviceId: placement.MonitorDeviceId) : null;
        var displays = DesktopDisplay.CaptureSnapshot();
        var area = screen.WorkingArea;
        var dpi = DesktopDisplay.Dpi(screen);
        var width = (int)(area.Width / dpi);
        var height = (int)(area.Height / dpi);
        FenceBounds ToLocal(FenceBounds bounds) => new(
            (int)Math.Floor((bounds.Left - area.Left) / dpi), (int)Math.Floor((bounds.Top - area.Top) / dpi),
            (int)Math.Ceiling((bounds.Right - area.Left) / dpi), (int)Math.Ceiling((bounds.Bottom - area.Top) / dpi));
        var occupied = state.Fences.Where(fence =>
                displays.Match(fence.Monitor, fence.MonitorDeviceId, out _) is { } matched &&
                string.Equals(matched.Screen.DeviceName, screen.DeviceName, StringComparison.OrdinalIgnoreCase))
            .Select(fence =>
            {
                // 按实际显示时的夹取规则投影，避免拔屏或缩放后在可见格子上新建。
                var w = Math.Min(fence.Width, width);
                var h = Math.Min(fence.Height, height);
                var x = Math.Clamp(fence.Left, 0, width - w);
                var y = Math.Clamp(fence.Top, 0, height - h);
                return new FenceBounds((int)Math.Floor(x), (int)Math.Floor(y),
                    (int)Math.Ceiling(x + w), (int)Math.Ceiling(y + h));
            }).Concat(_widgetWindows.Values.Where(window => Screen.FromHandle(window.Handle).DeviceName == screen.DeviceName)
                .Select(window => ToLocal(DesktopDisplay.Bounds(window.Handle)))).ToArray();
        if (DesktopBoxLayout.FindSlot(width, height, occupied, fileBox: true) is not { } slot) return null;
        return new(Guid.NewGuid(), name, DesktopFenceKind.RecentFiles, screen.DeviceName,
            slot.Left, slot.Top, slot.Width, slot.Height, SortMode: DesktopFenceSortMode.TimeGrouped,
            MonitorDeviceId: displays.DeviceIdFor(screen));
    }

    private DesktopOrganizerState CollectFiles(DesktopOrganizerState state, DesktopIcon[] icons, Screen screen, bool createEmpty = false)
    {
        var targets = DesktopItemOrganizer.PendingCollection(state, icons);
        if (targets.Length == 0 && !createEmpty) return state;
        var fence = state.Fences.FirstOrDefault(item => item.Kind == DesktopFenceKind.RecentFiles);
        if (fence == null)
        {
            fence = PlaceNewFence(state, screen, DesktopBoxLayout.RecentName, fileBox: true);
            if (fence == null) throw new DesktopPlacementException("当前屏幕没有可放置「最近」格的空位。");
            state = state with { Fences = [.. state.Fences, fence] };
        }
        return state.Assign(targets, fence.Id);
    }

    private void PresentCanvases()
    {
        if (_snapshot == null || _canvases.Count == 0) return;
        var assigned = _state.Assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var icons = _snapshot.Icons.Where(icon => !assigned.Contains(icon.Target)).ToDictionary(icon => icon.Target, StringComparer.OrdinalIgnoreCase);
        foreach (var screen in Screen.AllScreens)
        {
            if (!_canvases.TryGetValue(screen.DeviceName, out var canvas)) continue;
            canvas.SetWallpaper(_wallpaper);
            var entries = !_hidden && _state.LooseIconsVisible
                ? _state.LooseLayout.Where(item => item.Monitor == screen.DeviceName && icons.ContainsKey(item.Target))
                    .Select(item => (icons[item.Target], item)) : [];
            canvas.Present(entries, ScreenMetrics(screen, _snapshot, _state.LooseIconSize), _images);
        }
    }

    private void Present()
    {
        if (_snapshot == null) { SyncWidgets(); return; }
        var displays = DesktopDisplay.CaptureSnapshot();
        _lastTopologySignature = displays.TopologySignature;
        PresentCanvases();
        var assigned = _state.Assignments.ToDictionary(item => item.Target, item => item.BoxId, StringComparer.OrdinalIgnoreCase);
        var items = _snapshot.Icons;
        var active = _hidden ? [] : _state.Fences;
        foreach (var id in _windows.Keys.Where(id => !active.Any(fence => fence.Id == id)).ToArray())
        {
            if (_windows.Remove(id, out var removed)) removed.Close();
        }
        foreach (var fence in active)
        {
            if (!_windows.TryGetValue(fence.Id, out var window))
            {
                window = new(fence, SaveFence, SaveFenceSilent, HandleFenceDrop, Open, ReleaseFromFence, Dissolve, DeleteEmpty, _fileCommands,
                    id => _windows.Where(entry => entry.Key != id).Select(entry => DesktopDisplay.Bounds(entry.Value.Handle))
                        .Concat(_widgetWindows.Values.Select(item => DesktopDisplay.Bounds(item.Handle))).ToArray(),
                    action => _ = RunCommandAsync(action), AddNote, AddTodo, _guides, SetInteractingFence);
                _windows.Add(fence.Id, window);
                window.Show();
            }
            window.Present(fence, DesktopItemOrganizer.Sort(items.Where(item =>
                assigned.TryGetValue(item.Target, out var id) && id == fence.Id), fence), _images);
        }
        SyncWidgets();
    }

    private void SetInteractingFence(Guid id, bool active)
    {
        _interactingHandle = active && _windows.TryGetValue(id, out var window) ? window.Handle : 0;
    }

    private void SaveFence(DesktopFence fence)
    {
        if (!_state.Enabled || !_state.Fences.Any(item => item.Id == fence.Id)) return;
        // 只更新格子本身，不重建散放图标画布，避免调整格子配置时桌面闪跳。
        if (Save(_state with { Fences = _state.Fences.Select(item => item.Id == fence.Id ? fence : item).ToArray() }))
        {
            LoadMissingImages();
            Present();
        }
    }

    private void SaveFenceSilent(DesktopFence fence)
    {
        if (!_state.Enabled || !_state.Fences.Any(item => item.Id == fence.Id)) return;
        // 拖动位置、缩放尺寸或滑块调节透明度后仅持久化，不再重复刷新窗体或 Z-Order。
        if (Save(_state with { Fences = _state.Fences.Select(item => item.Id == fence.Id ? fence : item).ToArray() }))
        {
            LoadMissingImages();
            UpdateProjectControls();
        }
    }

    private string[] AvailableTargets(string[] targets)
    {
        var available = _snapshot?.Icons.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return targets.Where(target => available?.Contains(target) == true).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private bool DropOnFence(Guid fence, string[] targets, string? insertTarget = null, bool insertAfter = false)
    {
        var accepted = AvailableTargets(targets);
        if (accepted.Length == 0 || !_state.Fences.Any(item => item.Id == fence)) return false;
        var next = _state.Assign(accepted, fence);
        next = next with { Fences = next.Fences.Select(item =>
        {
            if (item.Id != fence) return item;
            var acceptedSet = accepted.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var existing = (item.ManualOrder ?? []).Where(path => !acceptedSet.Contains(path)).ToList();
            if (insertTarget != null)
            {
                var idx = existing.FindIndex(path => path.Equals(insertTarget, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    existing.InsertRange(insertAfter ? idx + 1 : idx, accepted);
                    return item with { ManualOrder = [.. existing] };
                }
            }
            existing.AddRange(accepted);
            return item with { ManualOrder = [.. existing] };
        }).ToArray() };
        if (_snapshot != null) next = next with { LooseLayout = CompleteLooseLayout(next, _snapshot) };
        if (!SaveMovement(next)) return false;
        _ = ApplyDesktopPresentationAsync();
        return true;
    }

    private void ReleaseFromFence(Guid fence, string[] targets)
    {
        var screen = _windows.TryGetValue(fence, out var window) ? Screen.FromHandle(window.Handle) : Screen.PrimaryScreen!;
        DropOnCanvas(targets, new(screen.WorkingArea.Left, screen.WorkingArea.Top));
    }

    private bool PlaceCutIcons(Window window, string[] paths)
    {
        if (AvailableTargets(paths).Length != paths.Distinct(StringComparer.OrdinalIgnoreCase).Count()) return false;
        // 同桌面的放置失败不能降级为物理搬移，保留剪切数据供用户重试。
        var placed = window switch
        {
            DesktopBoxWindow fence => DropOnFence(fence.FenceId, paths),
            DesktopCanvasWindow => DropOnCanvas(paths, window.PointToScreen(new Point(50, 50))),
            _ => false
        };
        if (!placed) throw new IOException("当前无法放置这些图标，文件未移动。");
        return true;
    }

    private void DeleteEmpty(Guid id)
    {
        if (_snapshot == null) return;
        var paths = _snapshot.Icons.Select(icon => icon.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_state.Assignments.Any(item => item.BoxId == id &&
            (paths.Contains(item.Target) || File.Exists(item.Target) || Directory.Exists(item.Target)))) return;
        Dissolve(id);
    }

    private void Dissolve(Guid id)
    {
        if (!_state.Fences.Any(fence => fence.Id == id)) return;
        var next = DesktopProjects.Remove(_state, DesktopProjectKind.Fence, id);
        if (_snapshot != null) next = next with { LooseLayout = CompleteLooseLayout(next, _snapshot) };
        if (!Save(next)) return;
        if (_snapshot != null) _ = ApplyDesktopPresentationAsync();
        else UpdateProjectControls();
    }

    private void RenameDesktopIcon(string before, string after)
    {
        _renames.Add((before, after));
        foreach (var canvas in _canvases.Values) canvas.NotifyRenamed(before, after);
        foreach (var window in _windows.Values) window.NotifyRenamed(before, after);
        QueueIconUpdate();
        // 先让原位编辑退出。批量改名继续由目录刷新一次合并，避免每个文件都重排。
        if (_renames.Count == 1)
            _owner.Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
            {
                if (_renames.Count == 1 && _renames[0] == (before, after))
                    PresentFileChange(after, [before]);
            });
    }

    private void PresentFileChange(string? path, string[] previous)
    {
        if (_disposed || _snapshot is not { } snapshot || _canvases.Count == 0 || _hidden || _transferring ||
            (_busy && !_readingCatalog)) return;
        try
        {
            // 只合并本次 Shell 已确认的变更。外部写入、重名冲突和目录重建仍由原刷新链路处理。
            var removed = previous.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var icons = snapshot.Icons.Where(icon => !removed.Contains(icon.Target)).ToList();
            if (icons.Count + removed.Count != snapshot.Icons.Length) return;
            var next = _state;
            if (path != null)
            {
                if (icons.Any(icon => icon.Target.Equals(path, StringComparison.OrdinalIgnoreCase)) ||
                    (!File.Exists(path) && !Directory.Exists(path))) return;
                icons.Add(DesktopIconCatalog.ReadPendingIcon(path, snapshot.Metrics));
                if (previous.Length == 1) next = DesktopItemOrganizer.RenameTarget(next, previous[0], path);
            }
            else
            {
                next = next.Assign(removed, null) with
                {
                    LooseLayout = next.LooseLayout.Where(p => !removed.Contains(p.Target)).ToArray()
                };
            }
            var updated = snapshot with { Icons = [.. icons] };
            if (path != null && previous.Length == 0 && _newIconLocations.TryGetValue(path, out var point))
            {
                var covered = _windows.Values.Where(w => w.IsVisible).Select(w => DesktopDisplay.Bounds(w.Handle))
                    .Concat(_widgetWindows.Values.Where(w => w.IsVisible).Select(w => DesktopDisplay.Bounds(w.Handle))).ToArray();
                next = next with { LooseLayout = CompleteLooseLayout(next, updated,
                    new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase) { [path] = point }, covered) };
            }
            if (!ReferenceEquals(next, _state) && !Save(next)) return;
            if (path != null) _newIconLocations.Remove(path);
            _snapshot = updated;
            LoadMissingImages();
            Present();
            TryStartPendingAutoRename();
        }
        catch (Exception error) when (IsFileError(error) || error is COMException or InvalidOperationException)
        {
            _log(error);
        }
    }

    private void TryStartPendingAutoRename()
    {
        var target = _pendingAutoRenameTarget;
        if (target == null) return;
        if (Environment.TickCount64 > _pendingAutoRenameExpiresAt)
        {
            _pendingAutoRenameTarget = null;
            return;
        }
        var canvas = _canvases.Values.FirstOrDefault(item => item.ContainsTarget(target));
        if (canvas != null)
        {
            _pendingAutoRenameTarget = null;
            canvas.BeginItemRename(target);
            return;
        }
        foreach (var box in _windows.Values)
        {
            if (box.BeginItemRename(target))
            {
                _pendingAutoRenameTarget = null;
                return;
            }
        }
    }

    private void QueueIconUpdate()
    {
        if (_disposed || _snapshot == null) return;
        _refreshRetries = 0;
        _desktopDebounce.Stop();
        _desktopDebounce.Start();
    }

    private async Task RefreshIconCatalogAsync(bool manual = false, bool refreshExplorer = false)
    {
        if (_disposed || _snapshot == null) return;
        if (_busy || _transferring) return;
        _desktopDebounce.Stop();
        var priorSnapshot = _snapshot;
        var pendingRemovals = _removed.ToArray();
        var pendingLocations = new Dictionary<string, Point>(_newIconLocations, StringComparer.OrdinalIgnoreCase);
        _busy = true;
        try
        {
            if (manual)
            {
                _refreshRetries = 0;
                _wallpaper = DesktopWallpaperProvider.Capture();
            }
            if (refreshExplorer)
            {
                try { DesktopFileContextMenu.RefreshNativeDesktop(); }
                catch (Exception error) when (IsFileError(error) || error is COMException or InvalidCastException)
                { _log(error); }
            }
            if (manual)
                foreach (var canvas in _canvases.Values) canvas.FlashRefresh();
            _catalogOutdated = false;
            _readingCatalog = !manual;
            var current = await ReadSettledIconCatalogAsync(priorSnapshot, DesktopIconCatalog.ReadWithPendingFiles, _lifetime.Token);
            _readingCatalog = false;
            if (_catalogOutdated) { QueueIconUpdate(); return; }
            if (_disposed || _snapshot == null) return;
            if (current.NativeView != priorSnapshot.NativeView) { ScheduleHostRefresh(replace: true); return; }
            if (!ReferenceEquals(priorSnapshot, _snapshot)) { QueueIconUpdate(); return; }
            var renames = ReadPendingRenames(current.Icons);
            var live = current.Icons.Select(icon => icon.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var removed = pendingRemovals.Where(path => !live.Contains(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var newLocations = new Dictionary<string, Point>(pendingLocations, StringComparer.OrdinalIgnoreCase);

            // 图标读取期间用户仍可拖放和改尺寸，合并事件时以最新布局为准。
            var next = _state;
            foreach (var (before, after) in renames)
            {
                next = DesktopItemOrganizer.RenameTarget(next, before, after);
                if (newLocations.Remove(before, out var point)) newLocations[after] = point;
            }
            if (removed.Count != 0) next = next.Assign(removed, null) with
            {
                LooseLayout = next.LooseLayout.Where(position => !removed.Contains(position.Target)).ToArray()
            };
            var identical = newLocations.Count == 0 && renames.Length == 0 && ReferenceEquals(next, _state) &&
                current.Metrics == priorSnapshot.Metrics && current.NativeItemCount == priorSnapshot.NativeItemCount &&
                current.Icons.SequenceEqual(priorSnapshot.Icons);
            if (identical && !manual)
            {
                _removed.ExceptWith(pendingRemovals);
                if ((_canvases.Count != 0) != _state.NeedsDesktopCanvas(_hidden)) _ = ApplyDesktopPresentationAsync();
                return;
            }

            var covered = newLocations.Count == 0 ? null : _windows.Values.Where(window => window.IsVisible)
                .Select(window => DesktopDisplay.Bounds(window.Handle)).Concat(_widgetWindows.Values.Where(window => window.IsVisible)
                    .Select(window => DesktopDisplay.Bounds(window.Handle))).ToArray();
            next = next with { LooseLayout = CompleteLooseLayout(next, current, newLocations, covered) };
            if (!next.LooseLayout.SequenceEqual(_state.LooseLayout) || renames.Length != 0 ||
                !next.Assignments.SequenceEqual(_state.Assignments))
            {
                if (!Save(next)) throw new IOException("刷新后未能保存桌面布局。");
            }
            _removed.ExceptWith(pendingRemovals);
            _renames.RemoveRange(0, renames.Length);
            foreach (var (path, point) in pendingLocations)
                if (_newIconLocations.TryGetValue(path, out var latest) && latest == point) _newIconLocations.Remove(path);
            _snapshot = current;
            await ApplyDesktopPresentationAsync(refreshImages: manual);
            TryStartPendingAutoRename();
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception error) when (IsFileError(error) || error is COMException or TimeoutException or InvalidOperationException)
        {
            // Explorer 和文件监听器没有固定的派发先后，仅对本次事件做有限重试。
            if (!_disposed && _snapshot == priorSnapshot && ++_refreshRetries <= 3) _desktopDebounce.Start();
            else _log(error);
        }
        finally { _readingCatalog = false; FinishActivity(); }
    }

    private static async Task<DesktopIconSnapshot> ReadSettledIconCatalogAsync(DesktopIconSnapshot? prior,
        Func<DesktopIconSnapshot> read, CancellationToken cancellation)
    {
        var current = await Task.Run(read, cancellation).ConfigureAwait(false);
        // Explorer 刷新时会先清空原生视图。磁盘扫描能补普通文件，虚拟图标只能等原生视图重建。
        foreach (var delay in new[] { 220, 350 })
        {
            if (!IsPossiblyRebuilding(prior, current)) break;
            await Task.Delay(delay, cancellation).ConfigureAwait(false);
            current = await Task.Run(read, cancellation).ConfigureAwait(false);
        }
        return current;
    }

    private static bool IsPossiblyRebuilding(DesktopIconSnapshot? prior, DesktopIconSnapshot current)
    {
        if (prior == null) return current.NativeItemCount == 0 && current.Icons.Length != 0;
        if (prior.NativeView != current.NativeView) return false;
        if (prior.NativeItemCount > 0 && current.NativeItemCount == 0) return true;
        var currentShellItems = current.Icons.Where(icon => icon.IsShellItem)
            .Select(icon => icon.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return prior.Icons.Any(icon => icon.IsShellItem && !currentShellItems.Contains(icon.Target));
    }

    private (string Old, string New)[] ReadPendingRenames(DesktopIcon[] icons)
    {
        var renames = _renames.ToArray();
        // 避免在资源管理器仍返回旧路径时，重复收纳同一个改名项目。
        if (renames.Any(rename => (File.Exists(rename.New) || Directory.Exists(rename.New)) &&
            icons.Any(item => item.Target.Equals(rename.Old, StringComparison.Ordinal)) &&
            !icons.Any(item => item.Target.Equals(rename.New, StringComparison.Ordinal))))
            throw new IOException("Explorer 尚未应用桌面重命名通知。");
        return renames;
    }

    private void FinishActivity()
    {
        _busy = false;
        RunQueuedAction();
    }

    private void RunQueuedAction()
    {
        if (_disposed || _busy || _transferring || _queuedAction is not { } action) return;
        _queuedAction = null;
        _ = RunCommandAsync(action.Action, action.RestoreOnly);
    }

    private void Open(DesktopIcon icon)
    {
        try
        {
            using var process = Process.Start(icon.IsShellItem
                ? new ProcessStartInfo("explorer.exe", "shell:" + icon.Target) { UseShellExecute = true }
                : new ProcessStartInfo(icon.Target) { UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException) { _log(error); Report(error.Message); }
    }

    private bool Arrange() => (_windows.Count == 0 && _widgetWindows.Count == 0 && _canvases.Count == 0) || _layer.Arrange(
        _widgetWindows.Values.Select(window => window.Handle).Concat(_windows.Values.Select(window => window.Handle))
            .Concat(_canvases.Values.Select(window => window.Handle)).ToArray(), _interactingHandle);

    private void QueueArrange()
    {
        if (_disposed || _queued) return;
        _queued = true;
        _owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _queued = false;
            if (_disposed || _busy) return;
            if (_snapshot == null)
            {
                if (_hostInterrupted) ScheduleHostRefresh();
                else Arrange();
                return;
            }
            if (_snapshot.NativeView == NativeDesktopGuard.FindIconList()) { Arrange(); return; }
            _hostInterrupted = _state.Enabled;
            Detach(resetVisibility: false);
            ScheduleHostRefresh();
        });
    }

    private nint HandleHostMessage(nint window, int message, nint wp, nint lp, ref bool handled)
    {
        if (message == QBox.Windows.Clipboard.NativeClipboard.WmClipboardUpdate) _fileCommands.ClipboardUpdated();
        if (message == _taskbarCreated) ScheduleHostRefresh(replace: true, trigger: "taskbar-created");
        else if (message is 0x007E or 0x02E0) ScheduleHostRefresh(replace: true, trigger: message == 0x007E ? "display-change" : "dpi-change");
        else if (message == 0x001A && (wp == 0x0014 || wp == 0) && _canvases.Count != 0)
        {
            // 系统切换壁纸或幻灯片轮播时同步更新画布壁纸。
            _owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (_disposed || _canvases.Count == 0) return;
                _wallpaper = DesktopWallpaperProvider.Capture();
                foreach (var canvas in _canvases.Values) canvas.SetWallpaper(_wallpaper);
            });
        }
        return 0;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs args) =>
        _owner.Dispatcher.BeginInvoke(() => ScheduleHostRefresh(replace: true, trigger: "display-settings-changed"));

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs args)
    {
        if (args.Reason == SessionSwitchReason.SessionUnlock)
            _owner.Dispatcher.BeginInvoke(() => ScheduleHostRefresh(replace: false, trigger: "session-unlock"));
    }

    private void ScheduleHostRefresh(bool replace = false, string trigger = "refresh")
    {
        if (_disposed) return;
        _replaceHost |= replace;
        _hostTrigger = trigger;
        if (!_hostDebounce.IsEnabled) _hostRetries = 0;
        // 连续显示变化事件从最后一次起合并处理，复用现有 360 ms 定时器。
        _hostDebounce.Stop();
        _hostDebounce.Start();
    }

    private async Task RecoverDesktopHostAsync()
    {
        _hostDebounce.Stop();
        if (_disposed) return;
        if (_busy || _transferring) { _hostDebounce.Start(); return; }
        var replace = _replaceHost;
        var trigger = _hostTrigger;
        _replaceHost = false;

        var displays = DesktopDisplay.CaptureSnapshot();
        if (displays.Entries.Count == 0)
        {
            LogTopologySummary(trigger, displays, "no-monitor-available");
            if (++_hostRetries < 8 && !_disposed) _hostDebounce.Start();
            return;
        }

        var topologyChanged = _lastTopologySignature != null && _lastTopologySignature != displays.TopologySignature;
        var shouldReplace = topologyChanged || (replace && trigger == "taskbar-created");
        _lastTopologySignature = displays.TopologySignature;

        var target = NativeDesktopGuard.FindIconList();
        var viewChanged = _snapshot != null && _snapshot.NativeView != target;
        if (_snapshot != null && (shouldReplace || viewChanged))
        {
            _hostInterrupted = _state.Enabled;
            Detach(resetVisibility: false);
        }
        if (topologyChanged || replace)
        {
            foreach (var widget in _widgetWindows.Values) widget.PresentPlacement(displays);
            foreach (var box in _windows.Values) box.Place(displays);
        }
        if (topologyChanged || viewChanged)
            LogTopologySummary(trigger, displays, viewChanged ? "view-changed" : "topology-changed");

        if (_state.Enabled && _snapshot == null && (_hostInterrupted || shouldReplace || viewChanged))
        {
            // Explorer 重启后广播可能早于图标视图就绪，只对当前宿主变更做有限重试。
            _hostInterrupted = true;
            if (target != 0) await RunCommandAsync(DesktopAction.Organize, restoreOnly: true);
            if (_hostInterrupted && ++_hostRetries < 8 && !_disposed) _hostDebounce.Start();
        }
        else Arrange();
    }

    private void LogTopologySummary(string trigger, DesktopDisplaySnapshot displays, string eventKind)
    {
        try
        {
            var screens = string.Join(",", displays.Entries.Select(e =>
                $"{e.Screen.DeviceName}({DesktopPlacement.ShortDeviceCode(e.DeviceId)})"));
            var primary = displays.Primary?.Screen.DeviceName ?? "none";
            var fallbackCount = 0;
            var matchedCount = 0;
            var unboundCount = 0;
            foreach (var fence in _state.Fences)
            {
                displays.Match(fence.Monitor, fence.MonitorDeviceId, out var m);
                if (m.IsBoundMatch) matchedCount++;
                else if (m.IsTemporaryFallback) fallbackCount++;
                else unboundCount++;
            }
            var summary = $"[DesktopLayout] trigger={trigger} event={eventKind} primary={primary} " +
                          $"screens=[{screens}] fences(bound={matchedCount},legacy={unboundCount},fallback={fallbackCount})";
            Debug.WriteLine(summary);
            if (eventKind is "no-monitor-available" or "manual-migration" || fallbackCount > 0)
                _log(new InvalidOperationException(summary));
        }
        catch { }
    }

    private void Detach(bool resetVisibility = true)
    {
        _guides.Clear();
        _interactingHandle = 0;
        _desktopDebounce.Stop();
        _watcher?.Dispose();
        _watcher = null;
        _renames.Clear();
        _removed.Clear();
        _zoomTimer.Stop();
        _wheelDelta = 0;
        _wheelSize = null;
        _history.Clear();
        _newIconLocations.Clear();
        _pendingAutoRenameTarget = null;
        ReleaseDesktopCanvas();
        var windows = _windows.Values.ToArray();
        _windows.Clear();
        foreach (var window in windows) window.Close();
        _snapshot = null;
        ResetImages();
        _icons.CancelPending();
        if (resetVisibility) _hidden = false;
    }

    private Button? _organizeButton;
    private Button? _newProjectButton;
    private Button? _restoreButton;
    private TextBlock? _arrangementStatus;
    private TextBlock? _settingsMessage;

    internal FrameworkElement Build()
    {
        var page = new StackPanel { Margin = new Thickness(24, 18, 24, 24) };
        page.Resources[typeof(Button)] = _owner.FindResource("WarmButton");
        page.Resources[typeof(TextBox)] = _owner.FindResource("WarmSettingsTextBox");

        var header = new DockPanel();
        var settings = Button("⚙", _owner.OpenDesktopSettings);
        DescribeButton(settings, "桌面整理设置");
        DockPanel.SetDock(settings, Dock.Right);
        header.Children.Add(settings);
        var title = new TextBlock { Text = "桌面整理", FontSize = 24, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
        header.Children.Add(title);
        page.Children.Add(header);

        _arrangementStatus = new TextBlock { Margin = new(0, 4, 0, 8) };
        _arrangementStatus.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        page.Children.Add(_arrangementStatus);
        _message = CreateStatusMessage(_loadFailure ?? _status);
        page.Children.Add(_message);

        var commands = new WrapPanel { Margin = new(0, 0, 0, 12) };
        _organizeButton = Button("一键整理桌面", () => _ = RunCommandAsync(DesktopAction.Organize));
        _newProjectButton = MenuButton("＋ 新建 ▾", "新建桌面项目", () =>
        [
            MenuAction("新建空白格子", () => _ = RunCommandAsync(DesktopAction.NewBox)),
            MenuAction("新建便签", AddNote),
            MenuAction("新建待办", AddTodo)
        ]);
        foreach (var primary in new[] { _organizeButton, _newProjectButton })
        {
            primary.SetResourceReference(FrameworkElement.StyleProperty, "WarmPrimaryButton");
            commands.Children.Add(primary);
        }
        _restoreButton = Button("恢复桌面", () => _ = RunCommandAsync(DesktopAction.Restore));
        commands.Children.Add(_restoreButton);
        // 关闭整理时仍可编辑已保存的项目，也可直接创建便签或待办。
        _inactiveWidgetButton = MenuButton("新建小组件 ▾", "新建小组件", () =>
            [MenuAction("新建便签", AddNote), MenuAction("新建待办", AddTodo)]);
        commands.Children.Add(_inactiveWidgetButton);
        page.Children.Add(commands);

        AddAssistantSettings(_owner.AddSettingsGroup(page, "桌面助手"));
        _projectCount = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        _projectCount.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        _projectList = new StackPanel();
        _owner.AddSettingsGroup(page, "桌面项目", _projectCount).Children.Add(_projectList);
        _projectRows.Clear();
        _emptyProjects = null;
        _owner.AddSettingsGroup(page, "布局与备份").Children.Add(BuildLayoutControls());
        UpdateProjectControls();
        return new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    internal TextBlock BuildSettingsMessage()
    {
        return _settingsMessage = CreateStatusMessage(_loadFailure ?? "");
    }

    internal string Hotkey => _state.Hotkey;

    internal string? SetHotkey(string value, string registered)
    {
        if (_loadFailure != null) return _loadFailure;
        if (!_setHotkey(value)) return "该快捷键已被占用或与其他功能冲突。";
        if (Save(_state with { Hotkey = value })) return null;
        // 保存失败时恢复此前实际注册的组合，旧设置被占用时可能没有注册任何键。
        return _setHotkey(registered) ? "无法保存快捷键，已恢复先前设置。" : "无法保存快捷键，也无法恢复先前注册。";
    }

    private static TextBlock CreateStatusMessage(string text)
    {
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) };
        message.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        SetStatusText(message, text);
        return message;
    }

    private static void SetStatusText(TextBlock message, string text)
    {
        message.Text = text;
        message.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static void DescribeButton(Button button, string label)
    {
        button.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(button, label);
    }

    private static Button MenuButton(string label, string description, Func<MenuItem[]> buildItems)
    {
        var button = new Button { Content = label, Margin = new(0, 5, 8, 5), Padding = new(10, 4, 10, 4) };
        DescribeButton(button, description);
        // 每次展开读取当前项目与快照，避免菜单引用已被删除的条目。
        button.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = button,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            foreach (var item in buildItems()) menu.Items.Add(item);
            button.ContextMenu = menu;
            menu.IsOpen = true;
        };
        return button;
    }

    private static MenuItem MenuAction(string label, Action action, bool enabled = true)
    {
        var item = new MenuItem { Header = label, IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    private string? AskName(string heading, string label, string initial = "")
    {
        var dialog = new Window { Owner = _owner, Title = heading, Width = 350,
            SizeToContent = SizeToContent.Height, ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(Window.BackgroundProperty, "WarmSurface");
        dialog.SetResourceReference(Window.ForegroundProperty, "WarmInk");
        var panel = new StackPanel { Margin = new(18) };
        panel.Resources[typeof(Button)] = _owner.FindResource("WarmButton");
        panel.Resources[typeof(TextBox)] = _owner.FindResource("WarmSettingsTextBox");
        var input = new TextBox { Text = initial, MaxLength = 80, Margin = new(0, 6, 0, 10) };
        panel.Children.Add(new Label { Content = label, Target = input, Padding = new(0) });
        panel.Children.Add(input);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var save = Button("保存", () => dialog.DialogResult = true);
        save.IsDefault = true;
        actions.Children.Add(save);
        actions.Children.Add(new Button { Content = "取消", IsCancel = true, Margin = new(0, 5, 0, 5) });
        panel.Children.Add(actions);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }

    private static Button Button(string label, Action action)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 5, 8, 5), Padding = new Thickness(10, 4, 10, 4) };
        button.Click += (_, _) => action();
        return button;
    }

    private bool Save(DesktopOrganizerState state)
    {
        if (_loadFailure != null) return false;
        try
        {
            DesktopStore.WriteJson(_statePath, state);
            _state = state;
            return true;
        }
        catch (Exception error) when (IsFileError(error))
        {
            _log(error);
            Report("无法保存桌面整理配置。");
            return false;
        }
    }

    private bool IsRegularState => string.Equals(Path.GetDirectoryName(_statePath),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DesktopDefaults.StateFolder),
        StringComparison.OrdinalIgnoreCase);

    internal bool StartsWithWindows => _state.StartWithWindows;

    internal string? SetStartup(bool enabled)
    {
        if (!IsRegularState) return "独立测试配置不写入 Windows 启动项。";
        if (_loadFailure != null) return _loadFailure;
        var before = _state.StartWithWindows;
        try
        {
            WriteStartup(enabled);
            if (Save(_state with { StartWithWindows = enabled })) return null;
            WriteStartup(before);
            return "无法保存登录启动设置。";
        }
        catch (Exception error) when (IsFileError(error) || error is COMException)
        {
            _log(error);
            return "无法更新 Windows 启动项。 " + error.Message;
        }
    }

    private static string? InstalledExecutable()
    {
        using var install = Registry.CurrentUser.OpenSubKey(@"Software\QBox\Installer");
        if (install?.GetValue("InstallDirectory") is not string directory || !Path.IsPathFullyQualified(directory)) return null;
        var path = Path.Combine(directory, "QBox.exe");
        return File.Exists(path) ? path : null;
    }

    // 两种包共用正式配置，安装版存在时系统入口统一指向安装位置。
    private static string IntegrationExecutable() => InstalledExecutable() ??
        Environment.ProcessPath ?? throw new IOException("无法定位 QBox.exe");

    private static void WriteStartup(bool enabled, string? executable = null)
    {
        const string description = "QBox 桌面整理启动项";
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        if (string.IsNullOrEmpty(folder)) throw new IOException("找不到 Windows 启动目录");
        var path = Path.Combine(folder, DesktopDefaults.StateFolder + ".Organizer.Startup.lnk");
        if (!enabled && !File.Exists(path)) return;
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new IOException("Windows 快捷方式服务不可用");
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic? link = null;
        try
        {
            link = shell.CreateShortcut(path);
            if (File.Exists(path) && (string)link.Description != description) throw new IOException("同名启动快捷方式已存在");
            if (!enabled) { File.Delete(path); return; }
            link.Description = description;
            executable ??= IntegrationExecutable();
            link.TargetPath = executable;
            link.Arguments = "--start-hidden";
            link.WorkingDirectory = Path.GetDirectoryName(executable);
            link.Save();
        }
        finally
        {
            if (link != null) Marshal.FinalReleaseComObject((object)link);
            Marshal.FinalReleaseComObject((object)shell);
        }
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    private void Report(string message)
    {
        _status = message;
        if (_message != null) SetStatusText(_message, message);
        if (_settingsMessage is { IsVisible: true } settingsMessage)
            SetStatusText(settingsMessage, message);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _hostDebounce.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _source?.RemoveHook(HandleHostMessage);
        _layer.Dispose();
        Detach();
        SyncDesktopMenu(arrangementActive: false);
        _guides.Close();
        foreach (var widget in _widgetWindows.Values) widget.Close();
        _widgetWindows.Clear();
        _icons.Dispose();
        _lifetime.Dispose();
    }
}
