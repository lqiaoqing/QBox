using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;

namespace QBox.Core.Organization;

public enum DesktopFenceKind { Custom, RecentFiles }
public enum DesktopFenceViewMode { LargeIcons, MediumIcons, SmallIcons, CompactList }
public enum DesktopFenceSortMode { TimeGrouped, Manual, NameAscending, NameDescending, SizeAscending, SizeDescending, Type, CreatedTime, ModifiedTime }
public enum DesktopRecentCategoryFilter { All, Folders, Documents, Archives, Images, AudioVideo }
public enum DesktopFenceSurface { GlassLight, GlassDark, FrostedSlate }

public sealed record DesktopFence(Guid Id, string Name, DesktopFenceKind Kind = DesktopFenceKind.Custom,
    string? Monitor = null, double Left = 24, double Top = 40, double Width = 280, double Height = 260,
    bool Collapsed = false, bool Locked = false, DesktopFenceViewMode ViewMode = DesktopFenceViewMode.CompactList,
    DesktopFenceSortMode SortMode = DesktopFenceSortMode.Manual, bool ShowCategoryTabs = true,
    DesktopRecentCategoryFilter CategoryFilter = DesktopRecentCategoryFilter.All, DesktopFenceSurface Surface = DesktopFenceSurface.GlassDark,
    double Opacity = .68, string[]? ManualOrder = null, string[]? PinnedTargets = null, string? ColorHex = null,
    string? MonitorDeviceId = null);

public sealed record DesktopIconAssignment(string Target, Guid BoxId);
public sealed record DesktopIconPosition(int X, int Y, int CellWidth, int CellHeight, int IconSize);
public sealed record DesktopLoosePosition(string Target, string Monitor, int GridCol, int GridRow, int X, int Y, DesktopAnchor? Anchor = null);
public sealed record DesktopIcon(string Name, string Target, bool IsDirectory, bool IsShellItem, DesktopIconPosition Position,
    long Length = 0, DateTimeOffset? CreatedUtc = null, DateTimeOffset? ModifiedUtc = null, bool HasNativePosition = true)
{
    public string Extension => Path.GetExtension(Target);
    public bool IsShortcut => !IsDirectory && (Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
        || Extension.Equals(".url", StringComparison.OrdinalIgnoreCase));
}

public sealed record DesktopAssistantLayout(bool Show, DesktopWidgetPlacement? Placement, DesktopAssistantAppearance? Appearance = null);

public sealed record DesktopSavedSnapshot(string Name, DesktopFence[] Fences, DesktopIconAssignment[] Assignments,
    DesktopLoosePosition[] LooseLayout, DesktopAssistantLayout? Assistant = null);

public sealed record DesktopLayoutExport(int Version, DesktopSavedSnapshot Current, DesktopSavedSnapshot[] SavedLayouts, bool UsesFileBoxRules = false);

public sealed record DesktopOrganizerState(int Version, bool Enabled, bool StartWithWindows, string Hotkey,
    bool DesktopContextMenu, bool HasLayout, DesktopFence[] Fences, DesktopIconAssignment[] Assignments,
    DesktopLoosePosition[] LooseLayout, DesktopSavedSnapshot[] SavedLayouts,
    DesktopWidgetsConfig? Widgets = null, bool UsesFileBoxRules = false, int? LooseIconSize = null, bool LooseIconsVisible = true,
    DesktopFenceSortMode? LooseSortMode = null, bool AssistantHiddenForRestore = false, bool HideAssistantOnRestore = false)
{
    public static DesktopOrganizerState Empty => new(2, false, false, "", false, false, [], [], [], [], UsesFileBoxRules: true);

    public bool NeedsDesktopCanvas(bool hidden) => Assignments.Length > 0 || hidden || !LooseIconsVisible;

    [JsonIgnore]
    // 旧配置可能只保存了临时隐藏标记；当前选项关闭时按助手的显示偏好处理。
    public bool AssistantVisible => Widgets?.ShowAssistant == true && !(HideAssistantOnRestore && AssistantHiddenForRestore);

    public DesktopOrganizerState WithArrangementEnabled(bool enabled) => this with
    {
        Enabled = enabled,
        HasLayout = enabled || HasLayout,
        // 按用户偏好临时隐藏助手，继续整理时仍使用原来的布局偏好。
        AssistantHiddenForRestore = !enabled && HideAssistantOnRestore && Widgets?.ShowAssistant == true
    };

    public DesktopSavedSnapshot CaptureLayout(string name) => new(name, Fences, Assignments, LooseLayout,
        new(Widgets?.ShowAssistant == true, Widgets?.AssistantPlacement, Widgets?.AssistantAppearance ?? new()));

    public DesktopOrganizerState WithLayout(DesktopSavedSnapshot layout) => this with
    {
        HasLayout = true, Fences = layout.Fences, Assignments = layout.Assignments, LooseLayout = layout.LooseLayout,
        // 旧快照缺少助手字段，套用时沿用当前助手配置。
        Widgets = layout.Assistant is { } assistant
            ? (Widgets ?? DesktopWidgetsConfig.Empty) with { ShowAssistant = assistant.Show, AssistantPlacement = assistant.Placement,
                AssistantAppearance = assistant.Appearance ?? Widgets?.AssistantAppearance }
            : Widgets
    };

    public DesktopOrganizerState Assign(IEnumerable<string> targets, Guid? fence)
    {
        var changed = targets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return this with
        {
            Fences = Fences.Select(item => item.Id == fence || item.PinnedTargets?.Any(changed.Contains) != true
                ? item : item with { PinnedTargets = item.PinnedTargets.Where(path => !changed.Contains(path)).ToArray() }).ToArray(),
            Assignments = [.. Assignments.Where(item => !changed.Contains(item.Target)),
                .. fence is { } id ? changed.Select(target => new DesktopIconAssignment(target, id)) : []]
        };
    }
}

public static class DesktopOrganizerStateFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static DesktopOrganizerState Read(string path, Action<string, DesktopOrganizerState> save)
    {
        if (!File.Exists(path)) return DesktopOrganizerState.Empty;
        var original = File.ReadAllBytes(path);
        using var document = JsonDocument.Parse(original);
        var root = document.RootElement;
        var version = root.EnumerateObject().FirstOrDefault(property =>
            property.Name.Equals("version", StringComparison.OrdinalIgnoreCase)).Value;
        if (version.ValueKind != JsonValueKind.Number) throw new InvalidDataException("缺少桌面整理配置版本");
        if (version.GetInt32() == 2)
        {
            var state = root.Deserialize<DesktopOrganizerState>(Json);
            if (state is not { Fences: not null, Assignments: not null, LooseLayout: not null, SavedLayouts: not null, Hotkey: not null })
                throw new InvalidDataException("桌面整理配置不完整");
            Validate(state.Fences, state.Assignments);
            ValidatePositions(state.LooseLayout);
            ValidateSnapshots(state.SavedLayouts);
            if (state.Widgets is { } widgets && (widgets.Notes == null || widgets.Todos == null || widgets.AssistantAppearance is { IsValid: false } ||
                widgets.Notes.Any(note => note is not { Placement: not null, Title: not null, Content: not null }) ||
                widgets.Todos.Any(todo => todo is not { Placement: not null, Title: not null, Items: not null })))
                throw new InvalidDataException("桌面小组件配置不完整。");
            var normalized = state.Widgets?.NormalizeLegacyVisibility();
            var widgetsMigrated = !ReferenceEquals(normalized, state.Widgets);
            if (widgetsMigrated) state = state with { Widgets = normalized };
            // 1.3.55：桌面助手升级为九宫格，仅将仍为旧默认尺寸的助手高度由 298 调整为 354。
            if (state.Widgets is { AssistantPlacement: { } assistantPlacement } currentWidgets &&
                DesktopAssistantLayoutDefaults.MigrateLegacyDefault(assistantPlacement) is { } migratedPlacement &&
                migratedPlacement != assistantPlacement)
            {
                state = state with { Widgets = currentWidgets with { AssistantPlacement = migratedPlacement } };
                widgetsMigrated = true;
            }
            var migratedSnapshots = state.SavedLayouts.Select(MigrateSnapshotAssistant).ToArray();
            if (!migratedSnapshots.SequenceEqual(state.SavedLayouts))
            {
                state = state with { SavedLayouts = migratedSnapshots };
                widgetsMigrated = true;
            }
            if (state.UsesFileBoxRules)
            {
                state = state with
                {
                    Fences = DesktopBoxLayout.RenameDefaultRecent(state.Fences),
                    SavedLayouts = state.SavedLayouts.Select(DesktopBoxLayout.RenameDefaultRecent).ToArray()
                };
                if (widgetsMigrated) save(path, state);
                return state;
            }
            // 先保存旧配置原文，保存失败时下一次读取仍可重试迁移。
            var backup = path + ".pre-file-box.bak";
            // 回退版本或重测后当前配置可能已有变化，保留原备份并为本次源内容另存一份。
            if (File.Exists(backup) && !File.ReadAllBytes(backup).AsSpan().SequenceEqual(original))
                backup += "." + Convert.ToHexString(SHA256.HashData(original));
            Backup(backup, original);
            var migrated = state.WithLayout(DesktopBoxLayout.MergeLegacy(state.CaptureLayout("当前布局"))) with
            {
                HasLayout = state.HasLayout,
                SavedLayouts = state.SavedLayouts.Select(DesktopBoxLayout.MergeLegacy).ToArray(),
                UsesFileBoxRules = true
            };
            save(path, migrated);
            return migrated;
        }
        if (version.GetInt32() != 1) throw new InvalidDataException("未知的桌面整理配置版本");
        var old = root.Deserialize<IconSettingsV1>(Json) ?? throw new InvalidDataException("无效的桌面整理配置");
        var fences = (old.IconLayout ?? []).Select(fence => new DesktopFence(fence.Id, fence.Name,
            Monitor: fence.Monitor, Left: fence.Left, Top: fence.Top, Width: fence.Width, Height: fence.Height,
            Collapsed: fence.Collapsed, Locked: fence.Locked,
            ViewMode: fence.ListView ? DesktopFenceViewMode.CompactList : DesktopFenceViewMode.MediumIcons,
            SortMode: fence.Sort switch { 1 => DesktopFenceSortMode.NameAscending, 2 => DesktopFenceSortMode.NameDescending,
                3 => DesktopFenceSortMode.Type, _ => DesktopFenceSortMode.Manual },
            Surface: fence.Surface == 1 ? DesktopFenceSurface.GlassDark : DesktopFenceSurface.GlassLight)).ToArray();
        var assignments = old.IconAssignments ?? [];
        Validate(fences, assignments);
        var next = new DesktopOrganizerState(2, old.Enabled && old.IconOrganizationEnabled, old.StartWithWindows,
            old.Hotkey ?? "", old.DesktopContextMenu, fences.Length > 0, fences, assignments, [], [], UsesFileBoxRules: true);

        // 原样备份包含已淘汰的配置字段；重试时只接受与当前源文件一致的备份。
        Backup(path + ".v1.bak", original);
        save(path, next);
        return next;
    }

    /// <summary>旧布局快照中的助手默认尺寸同步升级，自定义尺寸保持不变。</summary>
    private static DesktopSavedSnapshot MigrateSnapshotAssistant(DesktopSavedSnapshot snapshot)
    {
        if (snapshot.Assistant is { Placement: { } placement } assistant &&
            DesktopAssistantLayoutDefaults.MigrateLegacyDefault(placement) is { } migrated &&
            migrated != placement)
            return snapshot with { Assistant = assistant with { Placement = migrated } };
        return snapshot;
    }

    private static void Backup(string backup, byte[] original)
    {
        if (File.Exists(backup))
        {
            if (!File.ReadAllBytes(backup).AsSpan().SequenceEqual(original))
                throw new IOException("已有不同内容的桌面布局备份，暂缓升级");
        }
        else
        {
            var temporary = backup + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, original);
                File.Move(temporary, backup);
            }
            finally { File.Delete(temporary); }
        }
    }

    public static DesktopLayoutExport ReadExport(string path)
    {
        if (new FileInfo(path).Length > 16 * 1024 * 1024) throw new InvalidDataException("布局文件过大。");
        using var stream = File.OpenRead(path);
        var layout = JsonSerializer.Deserialize<DesktopLayoutExport>(stream, Json);
        if (layout is not { Version: 2, Current: not null, SavedLayouts: not null })
            throw new InvalidDataException("无法识别此 QBox 布局。");
        ValidateSnapshots(layout.SavedLayouts);
        ValidateSnapshots([layout.Current]);
        // 先完成旧分类合并，再改默认标题，避免迁移误判已经自定义名称的格子。
        return layout with
        {
            Current = Normalize(layout.Current),
            SavedLayouts = layout.SavedLayouts.Select(Normalize).ToArray(),
            UsesFileBoxRules = true
        };

        DesktopSavedSnapshot Normalize(DesktopSavedSnapshot snapshot) => MigrateSnapshotAssistant(layout.UsesFileBoxRules
            ? DesktopBoxLayout.RenameDefaultRecent(snapshot) : DesktopBoxLayout.MergeLegacy(snapshot));
    }

    private static void ValidatePositions(DesktopLoosePosition[] positions)
    {
        if (positions.Any(position => position is not { Target.Length: > 0, Monitor.Length: > 0 } ||
                (position.Anchor is { } anchor && (string.IsNullOrWhiteSpace(anchor.Monitor) ||
                    !double.IsFinite(anchor.OffsetX) || !double.IsFinite(anchor.OffsetY)))) ||
            positions.Select(position => position.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() != positions.Length)
            throw new InvalidDataException("散放坐标中存在无效或重复的图标。");
    }

    private static void ValidateSnapshots(DesktopSavedSnapshot[] layouts)
    {
        foreach (var layout in layouts)
        {
            if (layout is not { Name.Length: > 0, Fences: not null, Assignments: not null, LooseLayout: not null })
                throw new InvalidDataException("布局快照不完整。");
            Validate(layout.Fences, layout.Assignments);
            ValidatePositions(layout.LooseLayout);
            if (layout.Assistant?.Appearance is { IsValid: false })
                throw new InvalidDataException("布局快照中的桌面助手外观无效。");
            if (layout.Assistant?.Placement is { } placement &&
                (!double.IsFinite(placement.Left) || !double.IsFinite(placement.Top) ||
                 !double.IsFinite(placement.Width) || !double.IsFinite(placement.Height) || placement.Width <= 0 || placement.Height <= 0))
                throw new InvalidDataException("布局快照中的桌面助手位置无效。");
        }
        if (layouts.Select(layout => layout.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != layouts.Length)
            throw new InvalidDataException("布局快照名称重复。");
    }

    internal static void Validate(DesktopFence[] fences, DesktopIconAssignment[] assignments)
    {
        if (fences.Any(fence => fence is not { Name.Length: > 0 } || !double.IsFinite(fence.Left) ||
            !double.IsFinite(fence.Top) || !double.IsFinite(fence.Width) || !double.IsFinite(fence.Height) ||
            fence.Width < 190 || fence.Height < 114 || !double.IsFinite(fence.Opacity) || fence.Opacity is < .25 or > 1 ||
             (fence.ColorHex is { } hex && (hex.Length != 6 || hex.Any(character => !Uri.IsHexDigit(character))))) ||
            fences.Select(fence => fence.Id).Distinct().Count() != fences.Length ||
            assignments.Any(item => item is not { Target.Length: > 0 } || !fences.Any(fence => fence.Id == item.BoxId)) ||
            assignments.Select(item => item.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() != assignments.Length)
            throw new InvalidDataException("桌面格子或图标归属无效");
    }

    private sealed record IconSettingsV1(bool Enabled, bool IconOrganizationEnabled, bool StartWithWindows,
        string? Hotkey, bool DesktopContextMenu, FenceV1[]? IconLayout, DesktopIconAssignment[]? IconAssignments);
    private sealed record FenceV1(Guid Id, string Name, string? Monitor, double Left = 24, double Top = 40,
        double Width = 280, double Height = 260, bool Collapsed = false, bool Locked = false,
        bool ListView = false, int Sort = 0, int Surface = 0);
}

public enum DesktopAction { Organize, NewBox, Restore, ResetInitial, ToggleAssistant, ToggleClockWeather, ToggleNotes, ToggleTodo, ToggleArrangement }

public static class DesktopActions
{
    public static bool CanUseArrangement(DesktopAction action, bool enabled) => action == DesktopAction.Organize || enabled;

    public static readonly (DesktopAction Action, string Argument, string Label)[] ArrangementCommands =
        [(DesktopAction.Organize, "organize", "一键整理桌面"), (DesktopAction.NewBox, "new-box", "新建空白格子"),
         (DesktopAction.Restore, "restore", "恢复桌面"),
         (DesktopAction.ResetInitial, "reset-initial", "恢复初始格子")];

    public static readonly (DesktopWidgetKind Widget, DesktopAction Action, string Argument, string Label)[] WidgetCommands =
        [(DesktopWidgetKind.Assistant, DesktopAction.ToggleAssistant, "toggle-assistant", "桌面助手"),
         (DesktopWidgetKind.ClockWeather, DesktopAction.ToggleClockWeather, "toggle-clock-weather", "时钟天气"),
         (DesktopWidgetKind.Notes, DesktopAction.ToggleNotes, "toggle-notes", "桌面便签"),
         (DesktopWidgetKind.Todo, DesktopAction.ToggleTodo, "toggle-todo", "桌面待办")];

    public static readonly (DesktopAction Action, string Argument, string Label)[] Commands =
        [.. ArrangementCommands, .. WidgetCommands.Select(item => (item.Action, item.Argument, "开关" + item.Label))];
}
