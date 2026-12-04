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
    private readonly List<(string Old, string New)> _renames = [];
    private DesktopFileWatcher? _watcher;
    private int _refreshRetries;
    private readonly Dictionary<string, DesktopCanvasWindow> _canvases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, DesktopBoxWindow> _windows = [];
    private readonly SnapGuideWindow _guides = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly int _taskbarCreated = DesktopWindowLayer.TaskbarCreatedMessage;
    private HwndSource? _source;
    private DesktopOrganizerState _state = DesktopOrganizerState.Empty;
    private NativeDesktopGuard? _guard;
    private DesktopIconSnapshot? _snapshot;
    private Dictionary<string, ImageSource?> _images = new(StringComparer.OrdinalIgnoreCase);
    private StackPanel? _boxControls;
    private TextBlock? _message;
    private string? _loadFailure;
    private string _status = "";
    private bool _hidden, _busy, _queued, _disposed;
    private bool _hostInterrupted, _replaceHost;
    private int _hostRetries;
    private DesktopAction? _queuedAction;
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
        if (IsRegularState && _state.DesktopContextMenu && Environment.ProcessPath is { } path)
        {
            try { DesktopOrganizerMenu.SetEnabled(true, path); }
            catch (Exception error) when (IsFileError(error) || error is ArgumentException) { _log(error); }
        }
        SyncWidgets();
        if (restoreOnLaunch && _state.Enabled) _ = RunCommandAsync(DesktopAction.Organize);
    }

    internal bool ContextMenuEnabled => _state.DesktopContextMenu;

    internal void SetContextMenu(bool enabled)
    {
        if (!IsRegularState) { Report("独立测试配置不写入系统右键菜单。"); return; }
        var exe = Environment.ProcessPath ?? "";
        try
        {
            DesktopOrganizerMenu.SetEnabled(enabled, exe);
            if (!Save(_state with { DesktopContextMenu = enabled }))
                DesktopOrganizerMenu.SetEnabled(_state.DesktopContextMenu, exe);
        }
        catch (Exception error) when (IsFileError(error) || error is ArgumentException)
        {
            _log(error);
            Report(error.Message);
        }
    }

    internal void Toggle()
    {
        if (_snapshot == null) { _ = RunCommandAsync(DesktopAction.Organize); return; }
        _hidden = !_hidden;
        SyncNativeOverlay(_state);
        Present();
    }

    private bool NeedsNativeOverlay(DesktopOrganizerState state) => state.Assignments.Length > 0 || _hidden;

    private bool EnsureNativeOverlay()
    {
        if (_guard != null) return true;
        if (_snapshot == null) return false;
        CreateCanvases();
        if (!Arrange())
        {
            foreach (var canvas in _canvases.Values) canvas.Close();
            _canvases.Clear();
            return false;
        }
        _guard = NativeDesktopGuard.Start(_snapshot.NativeView);
        return true;
    }

    private void ReleaseNativeOverlay()
    {
        foreach (var canvas in _canvases.Values) canvas.Close();
        _canvases.Clear();
        _guard?.Dispose();
        _guard = null;
    }

    private void SyncNativeOverlay(DesktopOrganizerState state)
    {
        if (NeedsNativeOverlay(state))
        {
            if (_guard == null) EnsureNativeOverlay();
        }
        else if (_guard != null)
        {
            ReleaseNativeOverlay();
        }
    }

    internal async Task RunCommandAsync(DesktopAction action, bool hostRecovery = false)
    {
        if (_disposed || _loadFailure != null) return;
        if (_busy) { _queuedAction = action; return; }
        var widgetAction = DesktopActions.WidgetCommands.FirstOrDefault(command => command.Action == action);
        if (widgetAction.Argument != null) { ToggleWidget(widgetAction.Widget); return; }
        _busy = true;
        try
        {
            if (action == DesktopAction.Restore)
            {
                if (!Save(_state with { Enabled = false })) return;
                _hostInterrupted = false;
                Detach();
                SyncWidgets();
                Report("已恢复 Windows 桌面，整理布局已保存。");
                return;
            }

            var next = _state;
            var snapshot = _snapshot ?? await Task.Run(DesktopIconCatalog.Read, _lifetime.Token);
            if (_disposed) return;
            var screen = Screen.PrimaryScreen!;
            var isNewBox = action == DesktopAction.NewBox;
            var isNewBoxOnly = isNewBox && _snapshot != null && next.HasLayout;

            if (action == DesktopAction.ResetInitial ||
                ((!next.HasLayout || next.Fences.Length == 0) && action is DesktopAction.Organize or DesktopAction.CollectLoose))
            {
                next = InitialLayout(next, snapshot, screen);
            }
            else if (action == DesktopAction.Organize && !hostRecovery)
            {
                next = CollectLooseByCategory(next, snapshot.Icons, screen);
            }
            else if (!isNewBox && _snapshot == null && next.HasLayout && next.LooseLayout.Length != 0)
            {
                next = CollectNewItems(next, snapshot.Icons);
            }

            if (isNewBox)
            {
                // 从已恢复的原生桌面点击「新建空白格子」时，只建当前空白格，不复活旧格子、不自动弹出「最近」格。
                if (!next.Enabled && _snapshot == null)
                    next = next with { Fences = [], Assignments = [] };
                var offset = next.Fences.Length % 7 * 32;
                var nameIndex = 1;
                while (next.Fences.Any(item => item.Name.Equals($"新建格子{nameIndex}", StringComparison.OrdinalIgnoreCase)))
                    nameIndex++;
                var fence = new DesktopFence(Guid.NewGuid(), $"新建格子{nameIndex}", Monitor: screen.DeviceName,
                    Left: Math.Max(0, screen.WorkingArea.Width / DesktopDisplay.Dpi(screen) - 310 - offset), Top: 40 + offset);
                next = next with { Fences = [.. next.Fences, fence] };
            }

            if (action == DesktopAction.CollectLoose)
                next = CollectLooseByCategory(next, snapshot.Icons, screen);

            next = isNewBoxOnly
                ? next with { Enabled = true, HasLayout = true }
                : next with { Enabled = true, HasLayout = true, LooseLayout = CompleteLooseLayout(next, snapshot) };

            if (!hostRecovery) _hidden = false;

            if (_snapshot == null)
            {
                _images = await LoadImagesAsync(snapshot.Icons);
                if (_disposed) return;
                _snapshot = snapshot;
                _watcher = new((before, after) => _owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (_disposed || _snapshot == null) return;
                    if (before != null && after != null) _renames.Add((before, after));
                    QueueIconUpdate();
                }));
            }

            // 按需接管原生桌面：仅当已有图标收入格子（或处于双击隐藏桌面态）时才隐藏 SysListView32 并开启散放画布；
            // 纯空白格子模式下保持 Windows 原生桌面 100% 可见，避免「桌面蒙布」。
            if (NeedsNativeOverlay(next))
            {
                if (!EnsureNativeOverlay())
                    throw new IOException("无法将画布挂到 Explorer 桌面层。");
            }
            else if (_guard != null)
            {
                ReleaseNativeOverlay();
            }

            if (!Save(next)) { Detach(resetVisibility: !hostRecovery); return; }
            Present(includeCanvases: !isNewBoxOnly);
            Arrange();
            _hostInterrupted = false;
            Report($"已整理桌面 · {_state.Fences.Length} 个格子");
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception error) when (IsFileError(error) || error is COMException or InvalidOperationException or Win32Exception or TimeoutException)
        {
            _log(error);
            Detach(resetVisibility: !hostRecovery);
            Report(error.Message);
        }
        finally { FinishActivity(); }
    }

    private static DesktopOrganizerState InitialLayout(DesktopOrganizerState state, DesktopIconSnapshot snapshot, Screen screen)
    {
        var now = DateTimeOffset.Now;
        var grouped = new Dictionary<DesktopAutoCategory, List<DesktopIcon>>();
        var loose = new List<DesktopIcon>();
        foreach (var icon in snapshot.Icons)
        {
            var category = DesktopItemOrganizer.ClassifyForOneClickOrganize(icon, now);
            if (category is not { } cat)
            {
                loose.Add(icon);
                continue;
            }
            if (!grouped.TryGetValue(cat, out var list)) grouped[cat] = list = [];
            list.Add(icon);
        }

        // 在主屏工作区右半侧按双列无重叠网格建立非空分类格，并按工作区实际高度动态收敛格高，防止高 DPI 下底部裁切。
        var dpi = DesktopDisplay.Dpi(screen);
        var workW = screen.WorkingArea.Width / dpi;
        var workH = screen.WorkingArea.Height / dpi;
        const double topMargin = 28.0;
        const double bottomMargin = 20.0;
        const double gap = 12.0;
        var usableH = Math.Max(360.0, workH - topMargin - bottomMargin);
        var fences = new List<DesktopFence>();
        var assignments = new List<DesktopIconAssignment>();

        var rightX = Math.Max(24, workW - 344);
        var leftColX = Math.Max(24, rightX - 332);

        // 右列：最近 + 图片与压缩
        var hasMedia = grouped.TryGetValue(DesktopAutoCategory.MediaAndArchives, out var mediaItems) && mediaItems.Count > 0;
        var recentH = hasMedia ? Math.Min(360.0, Math.Floor((usableH - gap) * 0.56)) : Math.Min(420.0, usableH);
        var mediaH = hasMedia ? Math.Min(260.0, Math.Max(160.0, usableH - recentH - gap)) : 0.0;

        var recentFence = new DesktopFence(Guid.NewGuid(), "最近", DesktopFenceKind.RecentFiles, screen.DeviceName,
            rightX, topMargin, 320, recentH, ViewMode: DesktopFenceViewMode.CompactList,
            SortMode: DesktopFenceSortMode.TimeGrouped, Surface: DesktopFenceSurface.GlassDark, Opacity: .68);
        fences.Add(recentFence);
        if (grouped.TryGetValue(DesktopAutoCategory.Recent, out var recentItems))
            assignments.AddRange(recentItems.Select(i => new DesktopIconAssignment(i.Target, recentFence.Id)));

        if (hasMedia)
        {
            var mediaFence = new DesktopFence(Guid.NewGuid(), "图片与压缩", DesktopFenceKind.Custom, screen.DeviceName,
                rightX, topMargin + recentH + gap, 320, mediaH, ViewMode: DesktopFenceViewMode.SmallIcons,
                SortMode: DesktopFenceSortMode.NameAscending, Surface: DesktopFenceSurface.GlassDark, Opacity: .68);
            fences.Add(mediaFence);
            assignments.AddRange(mediaItems!.Select(i => new DesktopIconAssignment(i.Target, mediaFence.Id)));
        }

        // 左列：按实际非空分类数量均分并限制在工作区高度内。
        var leftSpecs = new List<(string Name, DesktopFenceViewMode View, DesktopFenceSortMode Sort, double Weight, List<DesktopIcon> Items)>();
        if (grouped.TryGetValue(DesktopAutoCategory.Software, out var softItems) && softItems.Count > 0)
            leftSpecs.Add(("软件", DesktopFenceViewMode.SmallIcons, DesktopFenceSortMode.NameAscending, 1.35, softItems));
        if (grouped.TryGetValue(DesktopAutoCategory.Folders, out var folderItems) && folderItems.Count > 0)
            leftSpecs.Add(("文件夹", DesktopFenceViewMode.SmallIcons, DesktopFenceSortMode.NameAscending, 0.95, folderItems));
        if (grouped.TryGetValue(DesktopAutoCategory.Documents, out var docItems) && docItems.Count > 0)
            leftSpecs.Add(("文档", DesktopFenceViewMode.CompactList, DesktopFenceSortMode.ModifiedTime, 1.0, docItems));

        if (leftSpecs.Count > 0)
        {
            var totalWeight = leftSpecs.Sum(s => s.Weight);
            var availableLeftH = usableH - gap * (leftSpecs.Count - 1);
            var leftY = topMargin;
            for (var i = 0; i < leftSpecs.Count; i++)
            {
                var spec = leftSpecs[i];
                var h = Math.Min(320.0, Math.Max(150.0, Math.Floor(availableLeftH * (spec.Weight / totalWeight))));
                if (leftY + h > topMargin + usableH) h = Math.Max(130.0, topMargin + usableH - leftY);
                var fence = new DesktopFence(Guid.NewGuid(), spec.Name, DesktopFenceKind.Custom, screen.DeviceName,
                    leftColX, leftY, 320, h, ViewMode: spec.View, SortMode: spec.Sort,
                    Surface: DesktopFenceSurface.GlassDark, Opacity: .68);
                fences.Add(fence);
                assignments.AddRange(spec.Items.Select(item => new DesktopIconAssignment(item.Target, fence.Id)));
                leftY += h + gap;
            }
        }

        var next = state with { Fences = [.. fences], Assignments = [.. assignments], LooseLayout = [] };
        var layout = loose.Select(item =>
        {
            var monitor = Screen.FromPoint(new(item.Position.X, item.Position.Y));
            var geometry = DesktopDisplay.Geometry(monitor);
            var col = Math.Max(0, (item.Position.X - monitor.WorkingArea.Left) / Math.Max(1, snapshot.Metrics.CellWidth));
            var row = Math.Max(0, (item.Position.Y - monitor.WorkingArea.Top) / Math.Max(1, snapshot.Metrics.CellHeight));
            return DesktopPlacement.Capture(item.Target, geometry, col, row, item.Position.X, item.Position.Y);
        }).ToArray();
        return next with { LooseLayout = layout };
    }

    private static DesktopOrganizerState CollectLooseByCategory(DesktopOrganizerState state, DesktopIcon[] icons, Screen screen)
    {
        var now = DateTimeOffset.Now;
        var assigned = state.Assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unassigned = icons.Where(icon => !assigned.Contains(icon.Target)).ToArray();
        if (unassigned.Length == 0) return state;

        var fences = state.Fences.ToList();
        var next = state;
        var offset = 0;

        DesktopFence EnsureFence(string title, DesktopFenceKind kind, DesktopFenceViewMode view, DesktopFenceSortMode sort)
        {
            var existing = kind == DesktopFenceKind.RecentFiles
                ? fences.FirstOrDefault(f => f.Kind == DesktopFenceKind.RecentFiles)
                : fences.FirstOrDefault(f => f.Name.Equals(title, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing;
            var dpi = DesktopDisplay.Dpi(screen);
            var created = new DesktopFence(Guid.NewGuid(), title, kind, screen.DeviceName,
                Math.Max(24, screen.WorkingArea.Width / dpi - 344 - (offset++ % 4) * 36),
                40 + (offset % 4) * 32, 320, 320, ViewMode: view, SortMode: sort,
                Surface: DesktopFenceSurface.GlassDark, Opacity: .68);
            fences.Add(created);
            next = next with { Fences = [.. fences] };
            return created;
        }

        foreach (var icon in unassigned)
        {
            var cat = DesktopItemOrganizer.ClassifyForOneClickOrganize(icon, now);
            if (cat is not { } c) continue;
            var fence = c switch
            {
                DesktopAutoCategory.Software => EnsureFence("软件", DesktopFenceKind.Custom, DesktopFenceViewMode.SmallIcons, DesktopFenceSortMode.NameAscending),
                DesktopAutoCategory.Folders => EnsureFence("文件夹", DesktopFenceKind.Custom, DesktopFenceViewMode.SmallIcons, DesktopFenceSortMode.NameAscending),
                DesktopAutoCategory.MediaAndArchives => EnsureFence("图片与压缩", DesktopFenceKind.Custom, DesktopFenceViewMode.SmallIcons, DesktopFenceSortMode.NameAscending),
                DesktopAutoCategory.Documents => EnsureFence("文档", DesktopFenceKind.Custom, DesktopFenceViewMode.CompactList, DesktopFenceSortMode.ModifiedTime),
                _ => EnsureFence("最近", DesktopFenceKind.RecentFiles, DesktopFenceViewMode.CompactList, DesktopFenceSortMode.TimeGrouped)
            };
            next = next.Assign([icon.Target], fence.Id);
        }
        return next;
    }

    private static DesktopFence NewRecent(Screen screen) => new(Guid.NewGuid(), "最近", DesktopFenceKind.RecentFiles,
        screen.DeviceName, Left: Math.Max(0, screen.WorkingArea.Width / DesktopDisplay.Dpi(screen) - 354), Top: 40,
        Width: 330, Height: 450, ViewMode: DesktopFenceViewMode.CompactList, SortMode: DesktopFenceSortMode.TimeGrouped,
        Surface: DesktopFenceSurface.GlassDark, Opacity: .68);

    private static DesktopOrganizerState CollectNewItems(DesktopOrganizerState state, DesktopIcon[] icons)
    {
        var known = state.Assignments.Select(item => item.Target).Concat(state.LooseLayout.Select(item => item.Target))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var incoming = icons.Where(item => !known.Contains(item.Target)).ToArray();
        if (state.AutoCollectNewFilesToRecent && incoming.Any(DesktopItemOrganizer.IsRecentFile) &&
            !state.Fences.Any(fence => fence.Kind == DesktopFenceKind.RecentFiles))
            state = state with { Fences = [.. state.Fences, NewRecent(Screen.PrimaryScreen!)] };
        return DesktopItemOrganizer.AutoCollect(state, incoming);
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

    private async Task<Dictionary<string, ImageSource?>> LoadImagesAsync(DesktopIcon[] items)
    {
        var pending = items.Select(item =>
        {
            var loaded = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _icons.Load(item.Target, image => loaded.TrySetResult(image), item.Position.IconSize, desktop: true);
            return (item.Target, loaded.Task);
        }).ToArray();
        await Task.WhenAll(pending.Select(item => item.Task)).WaitAsync(TimeSpan.FromSeconds(12), _lifetime.Token);
        return pending.ToDictionary(item => item.Target, item => item.Task.Result, StringComparer.OrdinalIgnoreCase);
    }

    private void CreateCanvases()
    {
        foreach (var screen in Screen.AllScreens)
        {
            var window = new DesktopCanvasWindow(screen, DropOnCanvas, action => _ = RunCommandAsync(action), Open,
                _fileCommands, QueueIconUpdate, () => { if (_state.DoubleClickHideDesktop) Toggle(); }, IsWidgetEnabled);
            _canvases.Add(screen.DeviceName, window);
            window.Show();
        }
    }

    private void Present(bool includeCanvases = true)
    {
        if (_snapshot == null) { SyncWidgets(); return; }
        var assigned = _state.Assignments.ToDictionary(item => item.Target, item => item.BoxId, StringComparer.OrdinalIgnoreCase);
        var items = _snapshot.Icons;
        if (includeCanvases && _canvases.Count > 0)
        {
            var loose = _state.LooseLayout.ToDictionary(item => item.Target, StringComparer.OrdinalIgnoreCase);
            foreach (var (monitor, canvas) in _canvases)
                canvas.Present(items.Where(item => !assigned.ContainsKey(item.Target) && loose.ContainsKey(item.Target))
                    .Select(item => (item, loose[item.Target])).Where(entry => entry.Item2.Monitor == monitor), _snapshot.Metrics, _images, _hidden);
        }
        var active = _hidden ? [] : _state.Fences;
        foreach (var id in _windows.Keys.Where(id => !active.Any(fence => fence.Id == id)).ToArray())
        {
            _windows[id].Close();
            _windows.Remove(id);
        }
        foreach (var fence in active)
        {
            if (!_windows.TryGetValue(fence.Id, out var window))
            {
                window = new(fence, SaveFence, SaveFenceSilent, DropOnFence, Open, ReleaseFromFence, Dissolve, _fileCommands,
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

    private void SetInteractingFence(Guid id, bool active)
    {
        _interactingHandle = active && _windows.TryGetValue(id, out var window) ? window.Handle : 0;
    }

    private void SaveFence(DesktopFence fence)
    {
        // 只更新格子本身，不重建散放图标画布，避免调整格子配置时桌面闪跳。
        if (Save(_state with { Fences = _state.Fences.Select(item => item.Id == fence.Id ? fence : item).ToArray() }))
            Present(includeCanvases: false);
    }

    private void SaveFenceSilent(DesktopFence fence)
    {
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
        else DropOnCanvas(paths, window.PointToScreen(Mouse.GetPosition(window)));
        return true;
    }

    private void Dissolve(Guid id)
    {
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
            var renames = _renames.ToArray();
            if (renames.Any(rename => File.Exists(rename.New) || Directory.Exists(rename.New)) &&
                renames.Any(rename => current.Icons.Any(item => item.Target.Equals(rename.Old, StringComparison.Ordinal)) &&
                    !current.Icons.Any(item => item.Target.Equals(rename.New, StringComparison.Ordinal))))
                throw new IOException("Explorer 尚未应用桌面重命名通知。");
            var images = await LoadImagesAsync(current.Icons);
            if (_guard != guard || _disposed) return;
            // 图标读取期间用户仍可拖放和改尺寸，合并事件时以最新布局为准。
            var next = _state;
            foreach (var (before, after) in renames) next = DesktopItemOrganizer.RenameTarget(next, before, after);
            // 仅在已有「最近」格或已收纳图标时才自动归入新文件，纯空白格模式下不主动弹出「最近」格。
            if (next.Assignments.Length > 0 || next.Fences.Any(f => f.Kind == DesktopFenceKind.RecentFiles))
                next = CollectNewItems(next, current.Icons);
            next = next with { LooseLayout = CompleteLooseLayout(next, current) };
            if (Save(next)) _renames.RemoveRange(0, renames.Length);
            _snapshot = current;
            _images = images;
            SyncNativeOverlay(next);
            Present();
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

    private void FinishActivity()
    {
        _busy = false;
        if (_disposed || _queuedAction is not { } action) return;
        _queuedAction = null;
        _ = RunCommandAsync(action);
    }

    private void DropOnCanvas(string[] targets, Point point)
    {
        if (_snapshot == null) return;
        var accepted = AvailableTargets(targets);
        if (accepted.Length == 0) return;
        var screen = Screen.FromPoint(new((int)point.X, (int)point.Y));
        var next = _state.Assign(accepted, null);
        var assigned = next.Assignments.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var currentlyVisible = _snapshot.Icons.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = accepted.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var layout = next.LooseLayout.Where(item => !changed.Contains(item.Target)).ToList();
        var occupied = layout.Where(item => currentlyVisible.Contains(item.Target) && !assigned.Contains(item.Target));
        var placements = FindLooseSlots(screen, _snapshot, occupied, point).Take(accepted.Length).ToArray();
        if (placements.Length != accepted.Length) { Report("当前屏幕可用位置不足。"); return; }
        layout.AddRange(accepted.Zip(placements, (target, slot) =>
            DesktopPlacement.Capture(target, DesktopDisplay.Geometry(screen), slot.Column, slot.Row, slot.X, slot.Y)));
        if (Save(next with { LooseLayout = [.. layout] }))
        {
            SyncNativeOverlay(_state);
            Present();
            Arrange();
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

    private bool Arrange() => (_canvases.Count == 0 && _windows.Count == 0 && _widgetWindows.Count == 0) || _layer.Arrange(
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
            foreach (var canvas in _canvases.Values) canvas.PlaceToWorkingArea();
            foreach (var widget in _widgetWindows.Values) widget.PresentPlacement();
        }
        if (_state.Enabled && _snapshot == null && (_hostInterrupted || replace))
        {
            // Explorer 重启后广播可能早于图标视图就绪，只对当前宿主变更做有限重试。
            _hostInterrupted = true;
            if (target != 0) await RunCommandAsync(DesktopAction.Organize, hostRecovery: true);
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
        foreach (var canvas in _canvases.Values) canvas.Close();
        foreach (var window in _windows.Values) window.Close();
        _canvases.Clear();
        _windows.Clear();
        _guard?.Dispose();
        _guard = null;
        _snapshot = null;
        _images.Clear();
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

        // 分组卡片 1：桌面整理总控与交互选项
        var mainGroup = CreateGroupCard(page, "桌面整理");
        var commands = new WrapPanel { Margin = new(0, 0, 0, 8) };
        foreach (var (action, _, label) in DesktopActions.ArrangementCommands)
            commands.Children.Add(Button(label, () => _ = RunCommandAsync(action)));
        mainGroup.Children.Add(commands);

        var settings = new WrapPanel { Margin = new(0, 2, 0, 6) };
        var startup = new CheckBox { Content = "登录 Windows 时启动 QBox", IsChecked = _state.StartWithWindows,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 16, 4) };
        startup.Click += (_, _) => { SetStartup(startup.IsChecked == true); startup.IsChecked = _state.StartWithWindows; };
        settings.Children.Add(startup);
        var key = new TextBox { Text = _state.Hotkey, MinWidth = 150, ToolTip = "例如 Ctrl+Shift+D，留空禁用", Margin = new(0, 2, 8, 2) };
        settings.Children.Add(key);
        settings.Children.Add(Button("保存整理快捷键", () =>
        {
            var old = _state.Hotkey;
            var value = key.Text.Trim();
            if (!HotkeyRegistration.IsValidTranslateSetting(value) || !_setHotkey(value)) Report("快捷键不可用。");
            else if (!Save(_state with { Hotkey = value })) _setHotkey(old);
        }));
        mainGroup.Children.Add(settings);

        var automatic = new CheckBox { Content = "新文件和文件夹自动进入「最近」格", IsChecked = _state.AutoCollectNewFilesToRecent,
            Margin = new Thickness(0, 6, 0, 6) };
        automatic.Click += (_, _) =>
        {
            if (!Save(_state with { AutoCollectNewFilesToRecent = automatic.IsChecked == true }))
                automatic.IsChecked = _state.AutoCollectNewFilesToRecent;
        };
        mainGroup.Children.Add(automatic);

        var doubleClick = new CheckBox { Content = "双击桌面空白处隐藏或恢复图标、格子和小组件",
            IsChecked = _state.DoubleClickHideDesktop, Margin = new(0, 4, 0, 2) };
        doubleClick.Click += (_, _) =>
        {
            if (!Save(_state with { DoubleClickHideDesktop = doubleClick.IsChecked == true }))
                doubleClick.IsChecked = _state.DoubleClickHideDesktop;
        };
        mainGroup.Children.Add(doubleClick);

        // 分组卡片 2：当前桌面格子管理
        var boxCard = CreateGroupCard(page, "桌面格子");
        _boxControls = new StackPanel();
        boxCard.Children.Add(_boxControls);

        // 分组卡片 3：桌面小组件开关
        var widgetCard = CreateGroupCard(page, "桌面小组件");
        widgetCard.Children.Add(BuildWidgetControls());

        // 分组卡片 4：布局快照与导入导出
        var layoutCard = CreateGroupCard(page, "布局与备份");
        layoutCard.Children.Add(BuildLayoutControls());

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
        if (_boxControls == null) return;
        _boxControls.Children.Clear();
        if (_state.Fences.Length == 0)
        {
            var empty = new TextBlock { Text = "尚未创建桌面格子，点击上方「一键整理桌面」或「新建空白格子」即可开始。", FontSize = 13 };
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
        _guides.Close();
        foreach (var widget in _widgetWindows.Values) widget.Close();
        _widgetWindows.Clear();
        _icons.Dispose();
        _lifetime.Dispose();
    }
}
