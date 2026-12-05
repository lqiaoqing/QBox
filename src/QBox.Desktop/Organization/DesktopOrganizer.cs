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
    private readonly ShellIconLoader _icons = new();
    private readonly DesktopItemCommands _fileCommands;
    private readonly DispatcherTimer _desktopDebounce;
    private readonly DispatcherTimer _hostDebounce;
    private readonly DispatcherTimer _nativePoll;
    private readonly List<(string Old, string New)> _renames = [];
    private DesktopFileWatcher? _watcher;
    private int _refreshRetries;
    private readonly Dictionary<Guid, DesktopBoxWindow> _windows = [];
    private readonly SnapGuideWindow _guides = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly int _taskbarCreated = DesktopWindowLayer.TaskbarCreatedMessage;
    private HwndSource? _source;
    private DesktopOrganizerState _state = DesktopOrganizerState.Empty;
    private NativeDesktopGuard? _guard;
    private DesktopBackgroundInput? _backgroundInput;
    private DesktopIconSnapshot? _snapshot;
    private Dictionary<string, ImageSource?> _images = new(StringComparer.OrdinalIgnoreCase);
    private StackPanel? _boxControls;
    private readonly Dictionary<DesktopAction, Button> _arrangementButtons = [];
    private TextBlock? _message;
    private string? _loadFailure;
    private string _status = "";
    private bool _hidden, _busy, _queued, _disposed;
    private bool _hostInterrupted, _replaceHost;
    private int _hostRetries;
    private (DesktopAction Action, bool RestoreOnly)? _queuedAction;
    private nint _interactingHandle;

    internal DesktopOrganizer(MainWindow owner, string directory, Action<Exception> log, Func<string, bool> setHotkey)
    {
        _owner = owner;
        _statePath = Path.Combine(directory, "desktop-organization.json");
        _log = log;
        _setHotkey = setHotkey;
        _fileCommands = new(Open, RenameDesktopIcon, QueueIconUpdate, Report, PlaceCutIcons);
        _desktopDebounce = new(DispatcherPriority.Background, owner.Dispatcher) { Interval = TimeSpan.FromMilliseconds(220) };
        _desktopDebounce.Tick += (_, _) => _ = RefreshIconCatalogAsync();
        _hostDebounce = new(DispatcherPriority.Background, owner.Dispatcher) { Interval = TimeSpan.FromMilliseconds(360) };
        _hostDebounce.Tick += (_, _) => _ = RecoverDesktopHostAsync();
        _nativePoll = new(DispatcherPriority.Background, owner.Dispatcher) { Interval = TimeSpan.FromSeconds(2) };
        _nativePoll.Tick += (_, _) => { if (!_busy && !_desktopDebounce.IsEnabled) _ = RefreshIconCatalogAsync(); };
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
        if (!IsRegularState || _loadFailure != null || Environment.ProcessPath is not { } path) return;
        try { DesktopOrganizerMenu.SetEnabled(arrangementActive || _state.DesktopContextMenu, path, arrangementActive); }
        catch (Exception error) when (IsFileError(error) || error is ArgumentException)
        {
            _log(error);
            if (!_disposed) Report("无法更新 QBox 桌面右键入口。");
        }
    }

    internal void SetContextMenu(bool enabled)
    {
        if (!IsRegularState) { Report("独立测试配置不写入系统右键菜单。"); return; }
        var exe = Environment.ProcessPath ?? "";
        try
        {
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

    internal void Toggle()
    {
        // 快捷键本身也是开启入口，已开启时才切换桌面可见性。
        if (_snapshot == null) { _ = RunCommandAsync(DesktopAction.Organize, restoreOnly: _state.Enabled); return; }
        _hidden = !_hidden;
        SyncNativeOverlay(_state);
        Present();
    }

    private bool NeedsNativeMask(DesktopOrganizerState state) =>
        state.Assignments.Length > 0 || _hidden || !state.LooseIconsVisible;

    private void ReleaseNativeMask()
    {
        _nativePoll.Stop();
        _guard?.Dispose();
        _guard = null;
    }

    private void SyncNativeOverlay(DesktopOrganizerState state)
    {
        if (_snapshot == null) return;
        // 散放图标和空白菜单始终留在 Explorer，仅按实际入格项目更新列表的裁剪区域。
        if (!NeedsNativeMask(state))
        {
            ReleaseNativeMask();
            return;
        }
        try
        {
            _guard ??= NativeDesktopGuard.Start(_snapshot.NativeView);
            var assigned = state.Assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (_guard.ApplyMask(_snapshot, assigned, _hidden || !state.LooseIconsVisible))
            {
                _nativePoll.Start();
                return;
            }
        }
        catch (Exception error) when (IsFileError(error) || error is Win32Exception or InvalidOperationException)
        {
            _log(error);
        }
        ReleaseNativeMask();
        // 下一次完整读取可重新应用裁剪，几何变化时优先让原生图标完整显示。
        _nativePoll.Start();
    }

    internal async Task RunCommandAsync(DesktopAction action, bool restoreOnly = false)
    {
        if (_disposed) return;
        if (_loadFailure is { } failure)
        {
            if (!restoreOnly) _owner.ShowDesktopOrganizerError(failure);
            return;
        }
        if (_busy)
        {
            // 主动整理优先于后台恢复，排队时保留命令来源。
            if (!restoreOnly || _queuedAction == null) _queuedAction = (action, restoreOnly);
            return;
        }
        if (restoreOnly && !_state.Enabled) return;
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
                if (!Save(_state with { Enabled = false })) return;
                _hostInterrupted = false;
                Detach();
                SyncDesktopMenu();
                UpdateBoxControls();
                SyncWidgets();
                Report("已恢复 Windows 桌面，整理布局已保存。");
                return;
            }

            var collect = !restoreOnly && action is (DesktopAction.Organize or DesktopAction.ResetInitial);
            var snapshot = !collect && _snapshot is { } cached ? cached :
                await Task.Run(DesktopIconCatalog.ReadWithPendingFiles, _lifetime.Token);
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

            next = next with { Enabled = true, HasLayout = true };
            if (newBox == null || _snapshot == null)
                next = next with { LooseLayout = CompleteLooseLayout(next, snapshot) };

            if (!restoreOnly) _hidden = false;

            if (_snapshot == null)
            {
                _images = await LoadImagesAsync(snapshot.Icons, next.Assignments);
                if (_disposed) return;
                _watcher = new((before, after) => _owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (_disposed || _snapshot == null) return;
                    if (before != null && after != null) _renames.Add((before, after));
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
            SyncNativeOverlay(_state);
            Present();
            Arrange();
            LoadMissingFenceImages();
            if (newBox is { } id && _windows.TryGetValue(id, out var window))
                window.BeginRename();
            _hostInterrupted = false;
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
        var area = screen.WorkingArea;
        var dpi = DesktopDisplay.Dpi(screen);
        var width = (int)(area.Width / dpi);
        var height = (int)(area.Height / dpi);
        var screens = Screen.AllScreens.Select(item => item.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var primary = Screen.PrimaryScreen!.DeviceName;
        FenceBounds ToLocal(FenceBounds bounds) => new(
            (int)Math.Floor((bounds.Left - area.Left) / dpi), (int)Math.Floor((bounds.Top - area.Top) / dpi),
            (int)Math.Ceiling((bounds.Right - area.Left) / dpi), (int)Math.Ceiling((bounds.Bottom - area.Top) / dpi));
        var occupied = state.Fences.Where(fence => (fence.Monitor is { } monitor && screens.Contains(monitor) ? monitor : primary) == screen.DeviceName)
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
        if (DesktopBoxLayout.FindSlot(width, height, occupied, fileBox) is not { } slot) return null;
        return new(Guid.NewGuid(), name, fileBox ? DesktopFenceKind.RecentFiles : DesktopFenceKind.Custom,
            screen.DeviceName, slot.Left, slot.Top, slot.Width, slot.Height,
            SortMode: fileBox ? DesktopFenceSortMode.TimeGrouped : DesktopFenceSortMode.Manual);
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

    private static DesktopLoosePosition[] CompleteLooseLayout(DesktopOrganizerState state, DesktopIconSnapshot snapshot)
    {
        var assigned = state.Assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var layout = state.LooseLayout.ToDictionary(item => item.Target, StringComparer.OrdinalIgnoreCase);
        var monitors = Screen.AllScreens.Select(DesktopDisplay.Geometry).ToArray();
        var live = snapshot.Icons.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var loose = snapshot.Icons.Where(icon => !assigned.Contains(icon.Target)).ToArray();
        var accepted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in loose.Where(icon => layout.ContainsKey(icon.Target)))
        {
            var p = item.Position;
            var screen = Screen.FromPoint(new(p.X, p.Y));
            var saved = layout[item.Target];
            var found = DesktopPlacement.Project(saved, monitors, DesktopDisplay.Geometry(screen), p.IconSize, p.CellHeight);
            if (accepted.Any(target => layout[target].Monitor == found.Monitor &&
                OverlapsIconCell(layout[target].X, layout[target].Y, found.X, found.Y, snapshot.Metrics)))
            {
                var monitor = Screen.AllScreens.FirstOrDefault(item => item.DeviceName == found.Monitor) ?? screen;
                var spot = FindLooseSlots(monitor, snapshot, accepted.Select(target => layout[target]), new(found.X, found.Y)).FirstOrDefault();
                if (spot != default) found = found with { GridCol = spot.Column, GridRow = spot.Row, X = spot.X, Y = spot.Y };
            }
            layout[item.Target] = found;
            accepted.Add(item.Target);
        }
        foreach (var item in loose.Where(icon => !accepted.Contains(icon.Target)))
        {
            var p = item.Position;
            var screen = Screen.FromPoint(new(p.X, p.Y));
            var captured = DesktopPlacement.Capture(item.Target, DesktopDisplay.Geometry(screen), 0, 0, p.X, p.Y);
            layout[item.Target] = captured;
            if (item.HasNativePosition && !accepted.Any(target => layout[target].Monitor == captured.Monitor &&
                OverlapsIconCell(layout[target].X, layout[target].Y, captured.X, captured.Y, snapshot.Metrics)))
            {
                accepted.Add(item.Target);
                continue;
            }
            var targetScreen = item.HasNativePosition ? screen : Screen.PrimaryScreen!;
            var occupied = layout.Values.Where(entry => entry.Target != item.Target && live.Contains(entry.Target) &&
                !assigned.Contains(entry.Target));
            var slot = FindLooseSlots(targetScreen, snapshot, occupied, item.HasNativePosition ? new(p.X, p.Y) : null).FirstOrDefault();
            if (slot != default)
                layout[item.Target] = DesktopPlacement.Capture(item.Target, DesktopDisplay.Geometry(targetScreen),
                    slot.Column, slot.Row, slot.X, slot.Y);
            accepted.Add(item.Target);
        }
        return [.. layout.Values];
    }

    private async Task<Dictionary<string, ImageSource?>> LoadImagesAsync(DesktopIcon[] items, DesktopIconAssignment[] assignments)
    {
        var assigned = assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // 散放项使用原生图标；格内只请求同实际图标模式匹配的小图。
        var pending = items.Where(item => assigned.Contains(item.Target)).Select(item =>
        {
            var loaded = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _icons.Load(item.Target, image => loaded.TrySetResult(image), 48);
            return (item.Target, loaded.Task);
        }).ToArray();
        await Task.WhenAll(pending.Select(item => item.Task)).WaitAsync(TimeSpan.FromSeconds(12), _lifetime.Token);
        return pending.ToDictionary(item => item.Target, item => item.Task.Result, StringComparer.OrdinalIgnoreCase);
    }

    private void LoadMissingFenceImages()
    {
        if (_snapshot == null) return;
        var assigned = _state.Assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var icon in _snapshot.Icons.Where(item => assigned.Contains(item.Target) && !_images.ContainsKey(item.Target)))
        {
            var generation = _images;
            generation.Add(icon.Target, null);
            _icons.Load(icon.Target, image => _owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (_disposed || !ReferenceEquals(_images, generation) || !generation.ContainsKey(icon.Target)) return;
                generation[icon.Target] = image;
                Present();
            }), 48);
        }
        foreach (var path in _images.Keys.Where(path => !assigned.Contains(path)).ToArray()) _images.Remove(path);
    }

    private void Present()
    {
        if (_snapshot == null) { SyncWidgets(); return; }
        _backgroundInput ??= new(_owner.Dispatcher, IsBlankDesktop, () =>
        {
            if (_state.DoubleClickHideDesktop) Toggle();
        });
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
                window = new(fence, SaveFence, SaveFenceSilent, DropOnFence, Open, ReleaseFromFence, Dissolve, DeleteEmpty, DropOnCanvas, _fileCommands,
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
        UpdateBoxControls();
    }

    private bool IsBlankDesktop(Point point)
    {
        if (_snapshot is not { } snapshot || !DesktopWindowLayer.IsDesktopBackground((int)point.X, (int)point.Y,
            NativeDesktopGuard.FindDefView(), snapshot.NativeView)) return false;
        if (_hidden) return true;
        var assigned = _state.Assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Covers(FenceBounds bounds) => point.X >= bounds.Left && point.X < bounds.Right &&
            point.Y >= bounds.Top && point.Y < bounds.Bottom;
        return !snapshot.Icons.Any(icon => (_guard == null || !assigned.Contains(icon.Target)) &&
            icon.NativeBounds is { } bounds && (Covers(bounds.Icon) || Covers(bounds.Label)));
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
            Present();
    }

    private void SaveFenceSilent(DesktopFence fence)
    {
        if (!_state.Enabled || !_state.Fences.Any(item => item.Id == fence.Id)) return;
        // 拖动位置、缩放尺寸或滑块调节透明度后仅持久化，不再重复刷新窗体或 Z-Order。
        if (Save(_state with { Fences = _state.Fences.Select(item => item.Id == fence.Id ? fence : item).ToArray() }))
            UpdateBoxControls();
    }

    private string[] AvailableTargets(string[] targets)
    {
        var available = _snapshot?.Icons.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return targets.Where(target => available?.Contains(target) == true).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private void DropOnFence(Guid fence, string[] targets)
    {
        var accepted = AvailableTargets(targets);
        if (accepted.Length == 0) return;
        var next = _state.Assign(accepted, fence);
        next = next with { Fences = next.Fences.Select(item => item.Id == fence
            ? item with { ManualOrder = (item.ManualOrder ?? []).Concat(accepted).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() }
            : item).ToArray() };
        if (_snapshot != null) next = next with { LooseLayout = CompleteLooseLayout(next, _snapshot) };
        if (Save(next))
        {
            SyncNativeOverlay(next);
            Present();
            Arrange();
            LoadMissingFenceImages();
        }
    }

    private void ReleaseFromFence(Guid fence, string[] targets)
    {
        var screen = _windows.TryGetValue(fence, out var window) ? Screen.FromHandle(window.Handle) : Screen.PrimaryScreen!;
        DropOnCanvas(targets, new(screen.WorkingArea.Left, screen.WorkingArea.Top));
    }

    private bool PlaceCutIcons(Window window, string[] paths)
    {
        if (AvailableTargets(paths).Length != paths.Distinct(StringComparer.OrdinalIgnoreCase).Count()) return false;
        if (window is DesktopBoxWindow fence) DropOnFence(fence.FenceId, paths);
        else return false;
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
        if (!_state.Enabled) return;
        var next = _state with { Fences = _state.Fences.Where(item => item.Id != id).ToArray(),
            Assignments = _state.Assignments.Where(item => item.BoxId != id).ToArray() };
        if (_snapshot != null) next = next with { LooseLayout = CompleteLooseLayout(next, _snapshot) };
        if (!Save(next)) return;
        SyncNativeOverlay(next);
        Present();
        Arrange();
        UpdateBoxControls();
    }

    private void RenameDesktopIcon(string before, string after)
    {
        _renames.Add((before, after));
        QueueIconUpdate();
    }

    private void QueueIconUpdate()
    {
        if (_disposed || _snapshot == null) return;
        _refreshRetries = 0;
        _desktopDebounce.Stop();
        _desktopDebounce.Start();
    }

    private async Task RefreshIconCatalogAsync()
    {
        _desktopDebounce.Stop();
        if (_disposed || _snapshot == null) return;
        if (_busy) { _desktopDebounce.Start(); return; }
        var guard = _guard;
        var nativeView = _snapshot.NativeView;
        _busy = true;
        try
        {
            var current = await Task.Run(DesktopIconCatalog.ReadWithPendingFiles, _lifetime.Token);
            if (_guard != guard || _disposed || current.NativeView != nativeView) return;
            var renames = ReadPendingRenames(current.Icons);

            // 图标读取期间用户仍可拖放和改尺寸，合并事件时以最新布局为准。
            var next = _state;
            foreach (var (before, after) in renames) next = DesktopItemOrganizer.RenameTarget(next, before, after);
            var identical = renames.Length == 0 && ReferenceEquals(next, _state) &&
                current.Metrics == _snapshot.Metrics && current.NativeItemCount == _snapshot.NativeItemCount &&
                current.Icons.SequenceEqual(_snapshot.Icons);
            if (identical)
            {
                if (_guard == null && NeedsNativeMask(_state)) SyncNativeOverlay(_state);
                return;
            }

            next = next with { LooseLayout = CompleteLooseLayout(next, current) };
            if (!next.LooseLayout.SequenceEqual(_state.LooseLayout) || renames.Length != 0 ||
                !next.Assignments.SequenceEqual(_state.Assignments))
            {
                if (Save(next)) _renames.RemoveRange(0, renames.Length);
            }
            _snapshot = current;
            SyncNativeOverlay(_state);
            Present();
            LoadMissingFenceImages();
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception error) when (IsFileError(error) || error is COMException or TimeoutException or InvalidOperationException)
        {
            // Explorer 和文件监听器没有固定的派发先后，仅对本次事件做有限重试。
            if (!_disposed && _guard == guard && ++_refreshRetries <= 3) _desktopDebounce.Start();
            else _log(error);
        }
        finally { FinishActivity(); }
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
        if (_disposed || _queuedAction is not { } action) return;
        _queuedAction = null;
        _ = RunCommandAsync(action.Action, action.RestoreOnly);
    }

    private async void DropOnCanvas(string[] targets, Point point)
    {
        if (_snapshot == null) return;
        var accepted = AvailableTargets(targets);
        if (accepted.Length == 0) return;
        var screen = Screen.FromPoint(new((int)point.X, (int)point.Y));
        var next = _state.Assign(accepted, null);
        var assigned = next.Assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = accepted.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var layout = next.LooseLayout.Where(item => !changed.Contains(item.Target)).ToList();
        var occupied = _snapshot.Icons.Where(item => item.HasNativePosition && !changed.Contains(item.Target) && !assigned.Contains(item.Target))
            .Select(item => DesktopPlacement.Capture(item.Target, DesktopDisplay.Geometry(Screen.FromPoint(
                new(item.Position.X, item.Position.Y))), 0, 0, item.Position.X, item.Position.Y));
        var placements = FindLooseSlots(screen, _snapshot, occupied, point).Take(accepted.Length).ToArray();
        if (placements.Length != accepted.Length) { Report("当前屏幕可用位置不足。"); return; }
        layout.AddRange(accepted.Zip(placements, (target, slot) =>
            DesktopPlacement.Capture(target, DesktopDisplay.Geometry(screen), slot.Column, slot.Row, slot.X, slot.Y)));
        if (Save(next with { LooseLayout = [.. layout] }))
        {
            var snapshot = _snapshot;
            SyncNativeOverlay(_state);
            Present();
            Arrange();
            try
            {
                var requested = layout.Where(item => changed.Contains(item.Target)).ToDictionary(item => item.Target, StringComparer.OrdinalIgnoreCase);
                await Task.Run(() => DesktopIconCatalog.PositionIcons(snapshot, requested), _lifetime.Token);
            }
            catch (OperationCanceledException) when (_disposed) { }
            catch (Exception error) when (IsFileError(error) || error is COMException or InvalidOperationException)
            {
                _log(error);
            }
            QueueIconUpdate();
        }
    }

    private static IEnumerable<(int Column, int Row, int X, int Y)> FindLooseSlots(Screen screen, DesktopIconSnapshot snapshot,
        IEnumerable<DesktopLoosePosition> occupied, Point? preferred)
    {
        var area = screen.WorkingArea;
        var metrics = snapshot.Metrics;
        var anchors = snapshot.Icons.Where(icon => icon.HasNativePosition && area.Contains(icon.Position.X, icon.Position.Y)).ToArray();
        var originX = anchors.Length == 0 ? area.Left + 15 : anchors.Min(icon => icon.Position.X);
        var originY = anchors.Length == 0 ? area.Top + 2 : anchors.Min(icon => icon.Position.Y);
        var used = occupied.Where(item => item.Monitor == screen.DeviceName).Select(item => (item.X, item.Y)).ToArray();
        var columns = Math.Max(1, (area.Right - originX - metrics.IconSize) / metrics.CellWidth + 1);
        var rows = Math.Max(1, (area.Bottom - originY - metrics.CellHeight) / metrics.CellHeight + 1);
        var slots = from column in Enumerable.Range(0, columns)
                    from row in Enumerable.Range(0, rows)
                    let x = originX + column * metrics.CellWidth
                    let y = originY + row * metrics.CellHeight
                    where !used.Any(item => OverlapsIconCell(item.X, item.Y, x, y, metrics))
                    select (column, row, x, y);
        // 自动排列逐列填空；明确拖出时优先选取最接近鼠标的空位。
        return preferred is not { } point ? slots : slots.OrderBy(slot =>
            Math.Pow(point.X - (slot.x + metrics.IconSize / 2.0), 2) + Math.Pow(point.Y - (slot.y + metrics.IconSize / 2.0), 2));
    }

    // 缩放切换后旧间距可能比新网格小，判重需覆盖图标和两行标题的整个区域。
    private static bool OverlapsIconCell(int firstX, int firstY, int secondX, int secondY, DesktopIconMetrics metrics) =>
        Math.Abs(firstX - secondX) < metrics.CellWidth && Math.Abs(firstY - secondY) < metrics.CellHeight;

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

    private bool Arrange() => (_windows.Count == 0 && _widgetWindows.Count == 0) || _layer.Arrange(
        _widgetWindows.Values.Select(window => window.Handle).Concat(_windows.Values.Select(window => window.Handle))
            .ToArray(), _interactingHandle);

    private void QueueArrange()
    {
        if (_disposed || _queued) return;
        _queued = true;
        _owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _queued = false;
            if (_disposed || _busy) return;
            if (_guard == null)
            {
                if (_hostInterrupted) ScheduleHostRefresh();
                else Arrange();
                return;
            }
            if (_guard.Alive && _guard.Target == NativeDesktopGuard.FindIconList()) { Arrange(); return; }
            _hostInterrupted = _state.Enabled;
            Detach(resetVisibility: false);
            ScheduleHostRefresh();
        });
    }

    private nint HandleHostMessage(nint window, int message, nint wp, nint lp, ref bool handled)
    {
        if (message == _taskbarCreated) ScheduleHostRefresh(replace: true);
        else if (message is 0x007E or 0x02E0) ScheduleHostRefresh(replace: true);
        return 0;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs args) =>
        _owner.Dispatcher.BeginInvoke(() => ScheduleHostRefresh(replace: true));

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs args)
    {
        if (args.Reason == SessionSwitchReason.SessionUnlock) _owner.Dispatcher.BeginInvoke(() => ScheduleHostRefresh());
    }

    private void ScheduleHostRefresh(bool replace = false)
    {
        if (_disposed) return;
        _replaceHost |= replace;
        if (!_hostDebounce.IsEnabled)
        {
            _hostRetries = 0;
            _hostDebounce.Start();
        }
    }

    private async Task RecoverDesktopHostAsync()
    {
        _hostDebounce.Stop();
        if (_disposed) return;
        if (_busy) { _hostDebounce.Start(); return; }
        var replace = _replaceHost;
        _replaceHost = false;
        var target = NativeDesktopGuard.FindIconList();
        if (_snapshot != null && (replace || (_guard != null && (!_guard.Alive || _guard.Target != target)) || _snapshot.NativeView != target))
        {
            _hostInterrupted = _state.Enabled;
            Detach(resetVisibility: false);
        }
        if (replace)
        {
            foreach (var widget in _widgetWindows.Values) widget.PresentPlacement();
        }
        if (_state.Enabled && _snapshot == null && (_hostInterrupted || replace))
        {
            // Explorer 重启后广播可能早于图标视图就绪，只对当前宿主变更做有限重试。
            _hostInterrupted = true;
            if (target != 0) await RunCommandAsync(DesktopAction.Organize, restoreOnly: true);
            if (_hostInterrupted && ++_hostRetries < 8 && !_disposed) _hostDebounce.Start();
        }
        else Arrange();
    }

    private void Detach(bool resetVisibility = true)
    {
        _guides.Clear();
        _interactingHandle = 0;
        _desktopDebounce.Stop();
        _watcher?.Dispose();
        _watcher = null;
        _renames.Clear();
        _backgroundInput?.Dispose();
        _backgroundInput = null;
        ReleaseNativeMask();
        var windows = _windows.Values.ToArray();
        _windows.Clear();
        foreach (var window in windows) window.Close();
        _snapshot = null;
        _images = new(StringComparer.OrdinalIgnoreCase);
        _icons.ReleaseIdleCache();
        if (resetVisibility) _hidden = false;
    }

    internal FrameworkElement Build()
    {
        var page = new StackPanel { Margin = new Thickness(28, 22, 28, 28) };
        page.Resources[typeof(Button)] = _owner.FindResource("WarmButton");
        page.Resources[typeof(TextBox)] = _owner.FindResource("WarmSettingsTextBox");

        var title = new TextBlock { Text = "桌面整理", FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
        page.Children.Add(title);

        _message = new TextBlock { Text = _loadFailure ?? _status, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) };
        _message.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        page.Children.Add(_message);

        var mainGroup = CreateGroupCard(page, "桌面操作");
        var commands = new WrapPanel { Margin = new(0, 0, 0, 8) };
        _arrangementButtons.Clear();
        foreach (var (action, _, label) in DesktopActions.ArrangementCommands.Where(command => command.Action != DesktopAction.ResetInitial))
        {
            var button = Button(label, () => _ = RunCommandAsync(action));
            _arrangementButtons.Add(action, button);
            commands.Children.Add(button);
        }
        mainGroup.Children.Add(commands);

        CreateGroupCard(page, "便签与待办").Children.Add(BuildNoteTodoControls());
        CreateGroupCard(page, "桌面助手").Children.Add(BuildAssistantControls());

        var layoutCard = CreateGroupCard(page, "布局与备份");
        layoutCard.Children.Add(BuildLayoutControls());
        var reset = Button("恢复初始格子", () => _ = RunCommandAsync(DesktopAction.ResetInitial));
        reset.HorizontalAlignment = HorizontalAlignment.Left;
        _arrangementButtons.Add(DesktopAction.ResetInitial, reset);
        layoutCard.Children.Add(reset);

        _boxControls = new StackPanel { Margin = new(12, 6, 0, 0) };
        layoutCard.Children.Add(new Expander { Header = "管理桌面格子", Content = _boxControls, Margin = new(0, 6, 0, 0) });

        var advanced = new StackPanel { Margin = new(12, 8, 0, 0) };
        var settings = new WrapPanel { Margin = new(0, 2, 0, 6) };
        var startup = new CheckBox { Content = "登录 Windows 时启动 QBox", IsChecked = _state.StartWithWindows,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 16, 4) };
        startup.Click += (_, _) => { SetStartup(startup.IsChecked == true); startup.IsChecked = _state.StartWithWindows; };
        advanced.Children.Add(startup);
        settings.Children.Add(new TextBlock { Text = "整理快捷键", VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) });
        var key = new TextBox { Text = _state.Hotkey, MinWidth = 150, ToolTip = "例如 Ctrl+Shift+D，留空禁用", Margin = new(0, 2, 8, 2) };
        settings.Children.Add(key);
        settings.Children.Add(Button("保存快捷键", () =>
        {
            var old = _state.Hotkey;
            var value = key.Text.Trim();
            if (!HotkeyRegistration.IsValidTranslateSetting(value) || !_setHotkey(value)) Report("快捷键不可用。");
            else if (!Save(_state with { Hotkey = value })) _setHotkey(old);
        }));
        advanced.Children.Add(settings);

        var doubleClick = new CheckBox { Content = "双击桌面空白处隐藏或恢复图标、格子和小组件",
            IsChecked = _state.DoubleClickHideDesktop, Margin = new(0, 4, 0, 2) };
        doubleClick.Click += (_, _) =>
        {
            if (!Save(_state with { DoubleClickHideDesktop = doubleClick.IsChecked == true }))
                doubleClick.IsChecked = _state.DoubleClickHideDesktop;
        };
        advanced.Children.Add(doubleClick);

        page.Children.Add(new Expander { Header = "高级设置", Content = advanced });
        UpdateBoxControls();
        return new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private StackPanel CreateGroupCard(Panel host, string heading)
    {
        var label = new TextBlock { Text = heading, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new(2, 0, 0, 8) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
        host.Children.Add(label);

        var inner = new StackPanel();
        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 16),
            Child = inner
        };
        card.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        card.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        host.Children.Add(card);
        return inner;
    }

    private void UpdateBoxControls()
    {
        foreach (var (action, button) in _arrangementButtons)
            button.Visibility = CanUseArrangement(action) ? Visibility.Visible : Visibility.Collapsed;
        if (_boxControls == null) return;
        _boxControls.Children.Clear();
        if (!_state.Enabled || _state.Fences.Length == 0)
        {
            var empty = new TextBlock { Text = _state.Enabled ? "当前没有格子。" : "开启桌面整理后可管理格子。", FontSize = 13 };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            _boxControls.Children.Add(empty);
            return;
        }
        foreach (var fence in _state.Fences)
        {
            var row = new WrapPanel { Margin = new(0, 2, 0, 2) };
            var title = new TextBox { Text = fence.Name, MinWidth = 160, MaxLength = 80, Margin = new(0, 4, 8, 4) };
            row.Children.Add(title);
            row.Children.Add(Button("改名", () =>
            {
                var current = _state.Fences.FirstOrDefault(item => item.Id == fence.Id);
                if (current != null && title.Text.Trim() is { Length: > 0 } name) SaveFence(current with { Name = name });
            }));
            row.Children.Add(Button("解散", () => Dissolve(fence.Id)));
            _boxControls.Children.Add(row);
        }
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

    private void SetStartup(bool enabled)
    {
        if (!IsRegularState) { Report("独立测试配置不写入 Windows 启动项。"); return; }
        var before = _state.StartWithWindows;
        try
        {
            WriteStartup(enabled);
            if (!Save(_state with { StartWithWindows = enabled })) WriteStartup(before);
        }
        catch (Exception error) when (IsFileError(error) || error is COMException)
        {
            _log(error);
            Report(error.Message);
        }
    }

    private static void WriteStartup(bool enabled)
    {
        const string description = "QBox 桌面整理启动项";
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        if (string.IsNullOrEmpty(folder)) throw new IOException("找不到 Windows 启动目录");
        var path = Path.Combine(folder, DesktopDefaults.StateFolder + ".Organizer.Startup.lnk");
        if (!enabled && !File.Exists(path)) return;
        var executable = Environment.ProcessPath ?? throw new IOException("无法定位 QBox.exe");
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new IOException("Windows 快捷方式服务不可用");
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic? link = null;
        try
        {
            link = shell.CreateShortcut(path);
            if (File.Exists(path) && (string)link.Description != description) throw new IOException("同名启动快捷方式已存在");
            if (!enabled) { File.Delete(path); return; }
            link.Description = description;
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
        if (_message != null) _message.Text = message;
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
