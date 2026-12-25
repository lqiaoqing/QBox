using System.Text;
using System.Text.Json;
using QBox.Core.Organization;
using QBox.Windows;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class DesktopOrganizationChecks
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void Run(CheckSuite checks)
    {
        checks.Run("双击只接受同一目标的连续静止按放，拖动与换目标均使序列失效", () =>
        {
            var gesture = new DesktopClickGesture();
            bool Up(string? target, double x, double y, long time) => gesture.Release(target, x, y, time, 500, 8, 10);
            gesture.Press("a", 20, 20);
            True(!Up("a", 20, 20, 100));
            gesture.Press("a", 20, 20);
            True(Up("A", 21, 21, 200));

            gesture.Press("a", 20, 20);
            True(!Up("a", 20, 20, 300));
            gesture.Press("a", 20, 20);
            True(!gesture.Move(24, 20, 8, 10));
            True(!Up("a", 20, 20, 400));
            gesture.Press("a", 20, 20);
            True(!Up("a", 20, 20, 450));
            gesture.Press("b", 20, 20);
            True(!Up("a", 20, 20, 500));
            gesture.Press("a", 20, 20);
            True(!Up("a", 20, 20, 510));
            gesture.Press("a", 20, 20);
            gesture.ObserveTarget("b");
            True(!Up("a", 20, 20, 520));
            gesture.Press("a", 20, 20);
            True(gesture.Move(20, 30, 8, 10));
            gesture.Cancel();
            True(!Up("a", 20, 20, 600));

            gesture.Press("", 10, 10);
            True(!Up("", 10, 10, 1000));
            gesture.Press("", 10, 10);
            True(!Up("", 10, 10, 1501));
            gesture.Press("", 14, 10);
            True(!Up("", 14, 10, 1600));
            gesture.Press("", 14, 10);
            True(Up("", 14, 10, 1700));
        });

        checks.Run("仅空格不接管，归格、隐藏桌面、隐藏散放分别需要画布", () =>
        {
            var box = new DesktopFence(Guid.NewGuid(), "空白");
            var empty = DesktopOrganizerState.Empty with { Enabled = true, Fences = [box] };
            True(!empty.NeedsDesktopCanvas(false));
            True(empty.NeedsDesktopCanvas(true));
            True((empty with { LooseIconsVisible = false }).NeedsDesktopCanvas(false));
            var assigned = empty.Assign(["test.txt"], box.Id);
            True(assigned.NeedsDesktopCanvas(false));
            True(!assigned.Assign(["test.txt"], null).NeedsDesktopCanvas(false));
            True(!(assigned with { Fences = [], Assignments = [] }).NeedsDesktopCanvas(false));
            True(!assigned.WithLayout(empty.CaptureLayout("空白布局")).NeedsDesktopCanvas(false));
        });

        checks.Run("散放自然排序与多选落点稳定，物理网格保留负屏坐标及 DPI", () =>
        {
            var date = DateTimeOffset.UnixEpoch;
            DesktopIcon a = new("File 2", "a.txt", false, false, new(0, 0, 80, 90, 48), 50, date, date.AddDays(1));
            DesktopIcon b = new("File 10", "b.zip", false, false, new(0, 0, 80, 90, 48), 4, date, date);
            DesktopIcon folder = new("Directory", "folder", true, false, a.Position);
            True(DesktopItemOrganizer.SortLoose([b, a], DesktopFenceSortMode.NameAscending).SequenceEqual([a, b]));
            True(DesktopItemOrganizer.SortLoose([a, b], DesktopFenceSortMode.SizeAscending).SequenceEqual([b, a]));
            True(DesktopItemOrganizer.SortLoose([b, folder, a], DesktopFenceSortMode.Type).SequenceEqual([folder, a, b]));
            True(DesktopItemOrganizer.SortLoose([b, a], DesktopFenceSortMode.ModifiedTime).SequenceEqual([a, b]));

            foreach (var scale in new[] { 1.0, 1.25, 1.5 })
            {
                var monitor = new DesktopMonitorGeometry("left", new(-1920, -300, 0, 780), scale);
                var cell = (int)(96 * scale);
                var iconSize = (int)(48 * scale);
                var x = -1920 + cell;
                var y = -300 + cell;
                Equal((96d, 96d), DesktopPlacement.ToLocal(monitor, x, y));
                var occupied = DesktopPlacement.Capture("existing", monitor, 1, 1, x, y);
                var otherScreen = DesktopPlacement.Capture("right", monitor with { Name = "right" }, 0, 0, -1920, -300);
                var slots = DesktopPlacement.FreeSlots(monitor, -1920, -300, cell, cell, iconSize,
                    [occupied, otherScreen], (x, y)).Take(5).ToArray();
                Equal(5, slots.Length);
                // 对比原逐格相交算法，覆盖负坐标、非对齐占位、跨屏和等距排序。
                var mixed = new[] { occupied with { X = x + 1, Y = y - 1 },
                    occupied with { X = -1921, Y = -301 }, otherScreen };
                var expected = DesktopPlacement.FreeSlots(monitor, -1920, -300, cell, cell, iconSize, [], (x, y))
                    .Where(slot => !mixed.Any(p => p.Monitor == monitor.Name &&
                        DesktopPlacement.Overlaps(slot.X, slot.Y, p.X, p.Y, cell, cell)));
                True(expected.SequenceEqual(DesktopPlacement.FreeSlots(monitor, -1920, -300, cell, cell, iconSize, mixed, (x, y))));
                True(slots.SequenceEqual(DesktopPlacement.FreeSlots(monitor, -1920, -300, cell, cell, iconSize,
                    [occupied, otherScreen], (x, y)).Take(5)));
                for (var index = 0; index < slots.Length; index++)
                {
                    var slot = slots[index];
                    True(slot.X < 0 && !DesktopPlacement.Overlaps(slot.X, slot.Y, x, y, cell, cell));
                    True(slots.Take(index).All(previous => !DesktopPlacement.Overlaps(previous.X, previous.Y, slot.X, slot.Y, cell, cell)));
                }
            }
        });

        checks.Run("拒绝目录放入自身、子目录和路径别名，接受同前缀的兄弟目录", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            True(DesktopShellActions.ContainsFolder(@"C:\Desktop\Folder", @"c:\desktop\folder\"));
            True(DesktopShellActions.ContainsFolder(@"C:\Desktop\Folder", @"C:\Desktop\Other\..\Folder\child"));
            True(!DesktopShellActions.ContainsFolder(@"C:\Desktop\Folder", @"C:\Desktop\Folder2\child"));
            var root = Directory.CreateTempSubdirectory("qbox-drop-check-");
            try
            {
                var source = root.CreateSubdirectory("Source");
                var child = source.CreateSubdirectory("Child");
                File.WriteAllText(Path.Combine(source.FullName, "keep.txt"), "原文件");
                try
                {
                    DesktopShellActions.TransferToFolder(0, [source.FullName], child.FullName, move: true);
                    throw new InvalidOperationException("误将文件夹移入自己的子目录");
                }
                catch (IOException error) when (error.Message.Contains("自身", StringComparison.Ordinal)) { }
                True(File.Exists(Path.Combine(source.FullName, "keep.txt")) && !child.EnumerateFileSystemInfos().Any());
            }
            finally { root.Delete(recursive: true); }
        });

        checks.Run("v1 升级先原样备份并保留图标格子、归属及系统开关", () =>
        {
            var directory = Directory.CreateTempSubdirectory("qbox-desktop-v1-");
            try
            {
                var path = Path.Combine(directory.FullName, "desktop-organization.json");
                var original = Encoding.UTF8.GetBytes("""
                    {"version":1,"enabled":true,"iconOrganizationEnabled":false,"startWithWindows":true,
                     "desktopContextMenu":true,"hotkey":"Ctrl+Shift+D","groups":[{"name":"旧项目"}],
                     "boxes":[{"folder":"Z:/removed-portal"}],"storageRoot":"Z:/removed-storage",
                     "iconLayout":[{"id":"ff8b9bdb-1906-4b03-b13f-038aed1b387d","name":"已保存的格子",
                         "monitor":"DISPLAY2","left":456,"top":32,"width":240,"height":160,"collapsed":true,
                         "locked":true,"listView":true,"sort":2,"surface":1}],
                     "iconAssignments":[{"target":"Z:/desktop/text.txt","boxId":"ff8b9bdb-1906-4b03-b13f-038aed1b387d"}]}
                    """);
                File.WriteAllBytes(path, original);
                var migrated = DesktopOrganizerStateFile.Read(path, (location, state) =>
                {
                    True(File.ReadAllBytes(path + ".v1.bak").SequenceEqual(original));
                    File.WriteAllText(location, JsonSerializer.Serialize(state, Json));
                });
                Equal(2, migrated.Version);
                True(!migrated.Enabled && migrated.HasLayout && migrated.StartWithWindows && migrated.DesktopContextMenu);
                Equal("Ctrl+Shift+D", migrated.Hotkey);
                var fence = migrated.Fences.Single();
                Equal("DISPLAY2", fence.Monitor);
                Equal(456.0, fence.Left);
                True(fence.Locked && fence.Collapsed);
                Equal(DesktopFenceViewMode.CompactList, fence.ViewMode);
                Equal(DesktopFenceSortMode.NameDescending, fence.SortMode);
                Equal(DesktopFenceSurface.GlassDark, fence.Surface);
                Equal(fence.Id, migrated.Assignments.Single().BoxId);
                var reopened = DesktopOrganizerStateFile.Read(path, (_, _) => throw new InvalidOperationException("v2 无需再写回"));
                True(reopened.Fences.SequenceEqual(migrated.Fences));
                True(reopened.Assignments.SequenceEqual(migrated.Assignments));
            }
            finally
            {
                foreach (var file in directory.EnumerateFiles()) file.Delete();
                directory.Delete();
            }
        });

        checks.Run("跨格和恢复原生桌面保留原文件、归属与散放位置", () =>
        {
            var directory = Directory.CreateTempSubdirectory("qbox-desktop-layout-");
            var path = Path.Combine(directory.FullName, "synthetic.txt");
            try
            {
                File.WriteAllText(path, "fixture");
                var first = new DesktopFence(Guid.NewGuid(), "第一个格子");
                var second = new DesktopFence(Guid.NewGuid(), "第二个格子");
                var position = new DesktopLoosePosition(path, "DISPLAY1", 2, 4, 144, 320);
                var initial = DesktopOrganizerState.Empty with
                    { Enabled = true, HasLayout = true, Fences = [first, second], LooseLayout = [position] };
                var assigned = initial.Assign([path], first.Id).Assign([path.ToUpperInvariant()], second.Id);
                var native = assigned with { Enabled = false };
                var organized = JsonSerializer.Deserialize<DesktopOrganizerState>(JsonSerializer.Serialize(native, Json), Json)!
                    with { Enabled = true };
                Equal(second.Id, organized.Assignments.Single().BoxId);
                Equal(position, organized.LooseLayout.Single());
                True(organized.Assign([path], null).Assignments.Length == 0);
                Equal("fixture", File.ReadAllText(path));
                Equal(path, directory.EnumerateFiles().Single().FullName);
            }
            finally { File.Delete(path); directory.Delete(); }
        });

        checks.Run("桌面格子可按自然名称、大小、类型、创建、修改和手动顺序排序", () =>
        {
            var day = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
            DesktopIcon[] icons =
            [
                new("报表10", "report10.txt", false, false, new(0, 0, 78, 98, 48), 100, day.AddDays(-1), day),
                new("报表2", "report2.txt", false, false, new(0, 0, 78, 98, 48), 2, day, day.AddDays(-1)),
                new("文件夹", "folder", true, false, new(0, 0, 78, 98, 48), 0, day.AddDays(-2), day.AddDays(-2))
            ];
            var fence = new DesktopFence(Guid.NewGuid(), "格子", ManualOrder: ["folder", "report2.txt", "report10.txt"]);
            DesktopIcon Head(DesktopFenceSortMode sort) => DesktopItemOrganizer.Sort(icons, fence with { SortMode = sort })[0];
            True(DesktopItemOrganizer.Sort(icons[..2], fence with { SortMode = DesktopFenceSortMode.NameAscending })
                .SequenceEqual([icons[1], icons[0]]));
            Equal(icons[2], Head(DesktopFenceSortMode.Manual));
            Equal(icons[2], Head(DesktopFenceSortMode.SizeAscending));
            Equal(icons[0], Head(DesktopFenceSortMode.SizeDescending));
            Equal(icons[2], Head(DesktopFenceSortMode.Type));
            Equal(icons[1], Head(DesktopFenceSortMode.CreatedTime));
            Equal(icons[0], Head(DesktopFenceSortMode.ModifiedTime));
            Equal(icons[0], Head(DesktopFenceSortMode.TimeGrouped));
        });

        checks.Run("重命名同步更新当前与已保存布局中的归属、散放和手动排序", () =>
        {
            var fence = new DesktopFence(Guid.NewGuid(), "格子", ManualOrder: ["old.txt", "other.txt"]);
            var point = new DesktopLoosePosition("old.txt", "screen1", 4, 3, 312, 294);
            var initial = DesktopOrganizerState.Empty with
            {
                Fences = [fence], Assignments = [new("old.txt", fence.Id)], LooseLayout = [point],
                SavedLayouts = [new("布局", [fence], [new("old.txt", fence.Id)], [point])]
            };
            var renamed = DesktopItemOrganizer.RenameTarget(initial, "OLD.txt", "new.txt");
            Equal("new.txt", renamed.Assignments.Single().Target);
            Equal(point with { Target = "new.txt" }, renamed.LooseLayout.Single());
            True(renamed.Fences[0].ManualOrder!.SequenceEqual(["new.txt", "other.txt"]));
            Equal("new.txt", renamed.SavedLayouts.Single().Assignments.Single().Target);
        });

        checks.Run("拖动和四边八角缩放按物理像素吸附，固定边与最小尺寸稳定", () =>
        {
            var area = new FenceBounds(-1920, 0, 0, 1040);
            var neighbor = new FenceBounds(-1000, 100, -700, 450);
            var box = new FenceBounds(-697, 104, -390, 454);
            var (moved, moveGuides) = FenceSnapEngine.SnapWithGuides(box, area, [neighbor], FenceEdges.None, 8, 190, 114);
            Equal(new FenceBounds(-700, 100, -393, 450), moved);
            True(moveGuides.Length == 2 && moveGuides.Any(item => item.Vertical && item.Position == -700) &&
                moveGuides.Any(item => !item.Vertical && item.Position == 100));
            var resized = FenceSnapEngine.Snap(new(-703, 103, -193, 400), area, [neighbor],
                FenceEdges.Left | FenceEdges.Top, 8, 190, 114);
            Equal(new FenceBounds(-700, 100, -193, 400), resized);
            var right = FenceSnapEngine.Snap(new(-400, 51, -3, 740), area, [neighbor], FenceEdges.Right, 8, 190, 114);
            Equal(0, right.Right);
            Equal(-400, right.Left);
            var defaultFence = new DesktopFence(Guid.NewGuid(), "默认");
            Equal(DesktopFenceViewMode.CompactList, defaultFence.ViewMode);
            Equal(DesktopFenceSurface.GlassDark, defaultFence.Surface);
            Equal(.68, defaultFence.Opacity);
        });

        checks.Run("手动整理收纳普通文件和目录，按类别及时间段划分", () =>
        {
            var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
            DesktopIcon Icon(string name, DateTimeOffset time, bool folder = false, bool system = false) =>
                new(name, name, folder, system, new(0, 0, 78, 98, 48), ModifiedUtc: time);
            var doc = Icon("report.DOCX", now.AddDays(-3));
            var zip = Icon("sample.7z", now.AddDays(-7));
            var folder = Icon("Folder.zip", now.AddMonths(-1), folder: true);
            var shortcut = Icon("app.lnk", now);
            var system = Icon("::{bin}", now, system: true);
            var old = Icon("old.txt", now.AddMonths(-1).AddTicks(-1));
            var recent = new DesktopFence(Guid.NewGuid(), "最近", DesktopFenceKind.RecentFiles);
            var custom = new DesktopFence(Guid.NewGuid(), "手动");
            var state = DesktopOrganizerState.Empty with { Fences = [recent, custom], Assignments = [new(old.Target, custom.Id)] };
            var candidates = DesktopItemOrganizer.PendingCollection(state, [doc, zip, folder, shortcut, system, old, doc]);
            var updated = state.Assign(candidates, recent.Id);
            Equal(4, updated.Assignments.Length);
            Equal(custom.Id, updated.Assignments.Single(item => item.Target == old.Target).BoxId);
            Equal(3, updated.Assignments.Count(item => item.BoxId == recent.Id));
            True(DesktopItemOrganizer.Matches(doc, DesktopRecentCategoryFilter.Documents));
            True(DesktopItemOrganizer.Matches(zip, DesktopRecentCategoryFilter.Archives));
            True(DesktopItemOrganizer.Matches(folder, DesktopRecentCategoryFilter.Folders));
            True(!DesktopItemOrganizer.Matches(folder, DesktopRecentCategoryFilter.Archives));
            Equal(DesktopTimeBand.ThreeDays, DesktopItemOrganizer.TimeBand(doc, now));
            Equal(DesktopTimeBand.Week, DesktopItemOrganizer.TimeBand(zip, now));
            Equal(DesktopTimeBand.Month, DesktopItemOrganizer.TimeBand(folder, now));
            Equal(DesktopTimeBand.Older, DesktopItemOrganizer.TimeBand(old, now));
        });

        checks.Run("v2 导出导入完整格子、图标归属、散放坐标及命名快照", () =>
        {
            var directory = Directory.CreateTempSubdirectory("qbox-desktop-export-");
            var path = Path.Combine(directory.FullName, "layout.json");
            try
            {
                var recent = new DesktopFence(Guid.NewGuid(), "最近", DesktopFenceKind.RecentFiles,
                    CategoryFilter: DesktopRecentCategoryFilter.Archives, SortMode: DesktopFenceSortMode.TimeGrouped);
                var original = DesktopOrganizerState.Empty with { Enabled = true, StartWithWindows = true,
                    Fences = [recent], Assignments = [new("z:/test.zip", recent.Id)],
                    LooseLayout = [new("z:/app.lnk", "screen", 4, 0, 327, 2)] };
                var previous = recent with { Name = "文件" };
                var custom = new DesktopFence(Guid.NewGuid(), "文件");
                var current = original.CaptureLayout("当前") with { Fences = [previous] };
                var prior = original.CaptureLayout("保存布局") with { Fences = [previous, custom] };
                File.WriteAllText(path, JsonSerializer.Serialize(new DesktopLayoutExport(2, current, [prior], UsesFileBoxRules: true), Json));
                var loaded = DesktopOrganizerStateFile.ReadExport(path);
                var restored = DesktopOrganizerState.Empty.WithLayout(loaded.Current);
                True(!restored.Enabled && !restored.StartWithWindows);
                True(restored.Fences.SequenceEqual(original.Fences));
                True(restored.Assignments.SequenceEqual(original.Assignments));
                True(restored.LooseLayout.SequenceEqual(original.LooseLayout));
                True(loaded.SavedLayouts.Single().Fences.SequenceEqual([recent, custom]));
                True(loaded.SavedLayouts.Single().Assignments.SequenceEqual(prior.Assignments));
                True(loaded.SavedLayouts.Single().LooseLayout.SequenceEqual(prior.LooseLayout));
            }
            finally { File.Delete(path); directory.Delete(); }
        });

        checks.Run("恢复桌面暂时隐藏助手，继续整理和命名布局按各自的状态还原", () =>
        {
            var directory = Directory.CreateTempSubdirectory("qbox-assistant-layout-");
            var path = Path.Combine(directory.FullName, "layout.json");
            var statePath = Path.Combine(directory.FullName, "desktop-organization.json");
            try
            {
                var placement = new DesktopWidgetPlacement("副屏", 40, 60, 320, 300, Collapsed: true, Locked: true);
                var note = new DesktopStickyNote(Guid.NewGuid(), "保留便签", "内容", NoteColor.Sky, placement, DateTimeOffset.UnixEpoch);
                var original = DesktopOrganizerState.Empty.WithArrangementEnabled(true) with
                {
                    HideAssistantOnRestore = true,
                    Widgets = DesktopWidgetsConfig.Empty with { ShowAssistant = true, AssistantPlacement = placement,
                        AssistantAppearance = new("375E9A", .55),
                        ShowClockWeather = true, WeatherEnabled = true, Notes = [note] }
                };
                var off = (original with { Widgets = original.Widgets! with { ShowAssistant = false } }).CaptureLayout("关闭助手");
                var restored = original.WithArrangementEnabled(false);
                var on = restored.CaptureLayout("开启助手");
                True(!restored.Enabled && !restored.AssistantVisible && restored.Widgets!.ShowAssistant);
                File.WriteAllText(statePath, JsonSerializer.Serialize(restored, Json));
                var restarted = DesktopOrganizerStateFile.Read(statePath, (_, _) => throw new InvalidOperationException("无需迁移"));
                True(!restarted.AssistantVisible && restarted.WithArrangementEnabled(true).AssistantVisible);
                True(!original.WithLayout(off).WithArrangementEnabled(false).WithArrangementEnabled(true).AssistantVisible);
                var keepAssistant = (original with { HideAssistantOnRestore = false }).WithArrangementEnabled(false);
                True(!keepAssistant.Enabled && keepAssistant.AssistantVisible && !keepAssistant.AssistantHiddenForRestore);
                File.WriteAllText(statePath, JsonSerializer.Serialize(keepAssistant, Json));
                var keptAfterRestart = DesktopOrganizerStateFile.Read(statePath, (_, _) => throw new InvalidOperationException("无需迁移"));
                True(!keptAfterRestart.HideAssistantOnRestore && keptAfterRestart.AssistantVisible);
                True(!keptAfterRestart.WithLayout(off).WithArrangementEnabled(false).AssistantVisible);

                var legacy = new DesktopSavedSnapshot("旧快照", [], [], []);
                File.WriteAllText(path, JsonSerializer.Serialize(new DesktopLayoutExport(2, on, [off, legacy], UsesFileBoxRules: true), Json));
                var exported = DesktopOrganizerStateFile.ReadExport(path);
                var applied = original.WithLayout(exported.SavedLayouts[0]);
                True(!applied.AssistantVisible && !applied.WithLayout(exported.SavedLayouts[1]).AssistantVisible);
                applied = (applied with { Widgets = applied.Widgets! with { AssistantPlacement = placement with { Left = 500 } } })
                    .WithLayout(exported.Current);
                True(applied.AssistantVisible && applied.Widgets is { ShowClockWeather: true, WeatherEnabled: true });
                Equal(placement, applied.Widgets!.AssistantPlacement);
                Equal(new DesktopAssistantAppearance("375E9A", .55), applied.Widgets.AssistantAppearance);
                Equal(note, applied.Widgets.Notes.Single());
            }
            finally { File.Delete(path); File.Delete(statePath); directory.Delete(); }
        });

        checks.Run("读取旧桌面配置时删除隐藏空项目并恢复有内容的便签和待办", () =>
        {
            var placement = new DesktopWidgetPlacement("screen", 10, 20, 242, 235);
            var note = new DesktopStickyNote(Guid.NewGuid(), "", "第一行\n正文", NoteColor.Sand, placement, DateTimeOffset.UnixEpoch, false);
            var titled = note with { Id = Guid.NewGuid(), Title = "有标题", Content = "" };
            var hiddenEmpty = note with { Id = Guid.NewGuid(), Title = " ", Content = " \r\n " };
            var visibleEmpty = hiddenEmpty with { Id = Guid.NewGuid(), Visible = true };
            var todo = new DesktopTodoList(Guid.NewGuid(), "待办", [], placement, Visible: false);
            var done = new DesktopTodoItem(Guid.NewGuid(), "完成项仍是用户数据", true, DateTimeOffset.UnixEpoch);
            var populated = todo with { Id = Guid.NewGuid(), Items = [done] };
            var widgets = DesktopWidgetsConfig.Empty with
            {
                ShowClockWeather = true, Notes = [note, titled, hiddenEmpty, visibleEmpty], Todos = [todo, populated]
            };
            var root = Directory.CreateTempSubdirectory("qbox-widget-migration-");
            var path = Path.Combine(root.FullName, "desktop-organization.json");
            try
            {
                File.WriteAllText(path, JsonSerializer.Serialize(DesktopOrganizerState.Empty with { Widgets = widgets }, Json));
                var writes = 0;
                void Save(string file, DesktopOrganizerState state) { writes++; File.WriteAllText(file, JsonSerializer.Serialize(state, Json)); }
                var migrated = DesktopOrganizerStateFile.Read(path, Save).Widgets!;
                Equal(1, writes);
                True(!migrated.ShowAssistant && migrated.ShowClockWeather);
                True(migrated.Notes.SequenceEqual([note with { Visible = true }, titled with { Visible = true }, visibleEmpty]));
                Equal(populated with { Visible = true }, migrated.Todos.Single() with { Items = populated.Items });
                Equal(done, migrated.Todos.Single().Items.Single());
                Equal(3, DesktopOrganizerStateFile.Read(path, Save).Widgets!.Notes.Length);
                Equal(1, writes);
                var formerlyDisabled = (widgets with { ShowNotes = false }).NormalizeLegacyVisibility();
                True(formerlyDisabled.Notes.All(item => item.Visible) && formerlyDisabled.Notes.Length == 2);
            }
            finally { File.Delete(path); root.Delete(); }
        });

        checks.Run("桌面一级菜单保留核心命令并归拢扩展，清除空分隔组", () =>
        {
            DesktopShellMenuItem Separator() => new("", Separator: true);
            DesktopShellMenuItem[] items =
            [
                Separator(), new("查看(&V)"), new("护眼卫士"), Separator(), Separator(),
                new("粘贴(&P)"), new("撤消 移动(&U)"), new("新建(&W)"), new("Open Git GUI here"),
                Separator(), new("TortoiseGit"), new("Terminal", "OpenInTerminal"), Separator(),
                new("显示设置(&D)"), new("个性化(&R)"), new("QBox 桌面整理"), Separator()
            ];
            var plan = DesktopBackgroundMenu.Plan(items);
            Equal(5, plan.Primary[DesktopMenuSlot.Paste]);
            Equal(6, plan.Primary[DesktopMenuSlot.Undo]);
            Equal(DesktopMenuSlot.Redo, DesktopBackgroundMenu.Classify(new("恢复 重命名(&R)\tCtrl+Y")));
            Equal(DesktopMenuSlot.Redo, DesktopBackgroundMenu.Classify(new("恢复(&R)")));
            Equal(DesktopMenuSlot.Extension, DesktopBackgroundMenu.Classify(new("恢复以前的版本(&V)")));
            Equal(DesktopMenuSlot.Extension, DesktopBackgroundMenu.Classify(new("恢复 数据备份")));
            Equal(7, plan.Primary[DesktopMenuSlot.New]);
            Equal(11, plan.Primary[DesktopMenuSlot.Terminal]);
            Equal(13, plan.Primary[DesktopMenuSlot.Display]);
            Equal(14, plan.Primary[DesktopMenuSlot.Personalize]);
            True(plan.More.SequenceEqual([2, null, 8, null, 10]));
            True(DesktopBackgroundMenu.Plan([Separator(), new("排序方式(&O)"), new("Paste"), Separator()]).More.Length == 0);
        });

        checks.Run("统一项目列表的新增、改名和删除同步到各类项目及归属", () =>
        {
            var fence = new DesktopFence(Guid.NewGuid(), "工作区");
            var placement = new DesktopWidgetPlacement(null, 4, 2, 240, 220);
            var note = new DesktopStickyNote(Guid.NewGuid(), "", "\n摘要\n后续", NoteColor.Sand, placement, DateTimeOffset.UnixEpoch);
            var todo = new DesktopTodoList(Guid.NewGuid(), "待办", [], placement);
            var state = (DesktopOrganizerState.Empty with { Fences = [fence] }).Assign(["file.txt"], fence.Id);
            state = state with { Widgets = DesktopWidgetsConfig.Empty with { Notes = [note], Todos = [todo] } };
            var listed = DesktopProjects.List(state);
            True(listed.Select(item => item.Kind).SequenceEqual([DesktopProjectKind.Fence, DesktopProjectKind.Note, DesktopProjectKind.Todo]));
            Equal("摘要", listed[1].Hint);
            foreach (var item in listed) state = DesktopProjects.Rename(state, item.Kind, item.Id, "新 " + item.Kind);
            Equal("新 Fence", state.Fences.Single().Name);
            Equal("新 Note", state.Widgets!.Notes.Single().Title);
            Equal(note.Content, state.Widgets.Notes.Single().Content);
            Equal("新 Todo", state.Widgets.Todos.Single().Title);
            foreach (var item in listed) state = DesktopProjects.Remove(state, item.Kind, item.Id);
            Equal(0, DesktopProjects.List(state).Length);
            Equal(0, state.Assignments.Length);
        });

        checks.Run("离线农历处理春节、闰月和日期范围", () =>
        {
            Equal("正月初一", DesktopLunarDate.Format(new DateTime(2024, 2, 10)));
            Equal("闰二月初一", DesktopLunarDate.Format(new DateTime(2023, 3, 22)));
            Equal("", DesktopLunarDate.Format(new DateTime(1900, 1, 1)));
        });

        checks.Run("助手偏好与便签待办独立保存", () =>
        {
            var time = new DateTimeOffset(2026, 12, 3, 13, 0, 0, TimeSpan.Zero);
            var placement = new DesktopWidgetPlacement("screen-2", 210, 90, 240, 185, Locked: true);
            var note = new DesktopStickyNote(Guid.NewGuid(), "短标题", "测试\n第二行", NoteColor.Sky, placement, time);
            var item = new DesktopTodoItem(Guid.NewGuid(), "已完成", true, time, time.AddMinutes(2));
            var todo = new DesktopTodoList(Guid.NewGuid(), "待办", [item], placement with { Collapsed = true }, false, false);
            var original = DesktopWidgetsConfig.Empty with { ShowClockWeather = true,
                WeatherEnabled = false, AssistantPlacement = placement, Notes = [note], Todos = [todo] };
            var state = DesktopOrganizerState.Empty with { Widgets = original };
            var loaded = JsonSerializer.Deserialize<DesktopOrganizerState>(JsonSerializer.Serialize(state, Json), Json)!.Widgets!;
            True(!loaded.ShowAssistant && loaded.ShowClockWeather && !loaded.WeatherEnabled);
            Equal(note, loaded.Notes.Single());
            Equal(placement, loaded.AssistantPlacement);
            True(loaded.Todos.Single().Placement.Collapsed && !loaded.Todos.Single().Visible);
            Equal(item, loaded.Todos.Single().Items.Single());
        });

        checks.Run("桌面助手：3×3 九宫格默认尺寸与旧版默认布局迁移保留自定义配置", () =>
        {
            Equal(320, DesktopAssistantLayoutDefaults.DefaultWidth);
            Equal(354, DesktopAssistantLayoutDefaults.DefaultHeight);
            Equal(298, DesktopAssistantLayoutDefaults.LegacyDefaultHeight);
            var legacy = new DesktopWidgetPlacement("副屏", 40, 60, 320, 298, Collapsed: true, Locked: true);
            var migrated = DesktopAssistantLayoutDefaults.MigrateLegacyDefault(legacy);
            Equal(legacy with { Height = 354 }, migrated);
            // 自定义尺寸与非默认宽度不受迁移影响，折叠/锁定/位置保持不变。
            var customHeight = new DesktopWidgetPlacement("副屏", 40, 60, 320, 300, Collapsed: true, Locked: true);
            Equal(customHeight, DesktopAssistantLayoutDefaults.MigrateLegacyDefault(customHeight));
            var customWidth = new DesktopWidgetPlacement(null, 10, 20, 300, 298);
            Equal(customWidth, DesktopAssistantLayoutDefaults.MigrateLegacyDefault(customWidth));
            True(DesktopAssistantLayoutDefaults.MigrateLegacyDefault(null) == null);

            var root = Directory.CreateTempSubdirectory("qbox-assistant-grid-");
            var path = Path.Combine(root.FullName, "desktop-organization.json");
            var layoutPath = Path.Combine(root.FullName, "layout.json");
            try
            {
                var placement = new DesktopWidgetPlacement("screen", 120, 80, 320, 298, Collapsed: true, Locked: true);
                var customPlacement = new DesktopWidgetPlacement("screen", 10, 20, 320, 300);
                var notePlacement = new DesktopWidgetPlacement(null, 1, 2, 240, 220);
                var note = new DesktopStickyNote(Guid.NewGuid(), "便签", "内容", NoteColor.Sand, notePlacement, DateTimeOffset.UnixEpoch);
                var state = DesktopOrganizerState.Empty with
                {
                    Widgets = DesktopWidgetsConfig.Empty with
                    {
                        ShowAssistant = true, AssistantPlacement = placement, ShowClockWeather = true, WeatherEnabled = true,
                        AssistantAppearance = new("1A202A", .5), Notes = [note]
                    },
                    SavedLayouts =
                    [
                        new DesktopSavedSnapshot("旧布局", [], [], [], new DesktopAssistantLayout(true, placement)),
                        new DesktopSavedSnapshot("自定义", [], [], [], new DesktopAssistantLayout(true, customPlacement))
                    ]
                };
                File.WriteAllText(path, JsonSerializer.Serialize(state, Json));
                var writes = 0;
                void Save(string file, DesktopOrganizerState saved)
                {
                    writes++;
                    File.WriteAllText(file, JsonSerializer.Serialize(saved, Json));
                }
                var loaded = DesktopOrganizerStateFile.Read(path, Save);
                Equal(1, writes);
                Equal(placement with { Height = 354 }, loaded.Widgets!.AssistantPlacement);
                Equal(new DesktopAssistantAppearance("1A202A", .5), loaded.Widgets.AssistantAppearance);
                Equal(note, loaded.Widgets.Notes.Single());
                Equal(placement with { Height = 354 }, loaded.SavedLayouts[0].Assistant!.Placement);
                Equal(customPlacement, loaded.SavedLayouts[1].Assistant!.Placement);
                // 迁移已持久化，再次读取不再重写。
                var again = DesktopOrganizerStateFile.Read(path, (_, _) => throw new InvalidOperationException("无需重复迁移"));
                Equal(354, again.Widgets!.AssistantPlacement!.Height);
                Equal(1, writes);

                // 导出布局中的旧默认助手尺寸同样按新默认高度迁移，自定义尺寸保留。
                var snapshot = new DesktopSavedSnapshot("当前", [], [], [], new DesktopAssistantLayout(true, placement));
                var custom = new DesktopSavedSnapshot("自定义", [], [], [], new DesktopAssistantLayout(true, customPlacement));
                File.WriteAllText(layoutPath, JsonSerializer.Serialize(new DesktopLayoutExport(2, snapshot, [custom], UsesFileBoxRules: true), Json));
                var exported = DesktopOrganizerStateFile.ReadExport(layoutPath);
                Equal(placement with { Height = 354 }, exported.Current.Assistant!.Placement);
                Equal(customPlacement, exported.SavedLayouts.Single().Assistant!.Placement);
            }
            finally { File.Delete(path); File.Delete(layoutPath); root.Delete(); }
        });

        checks.Run("旧版双击隐藏与手填城市字段不妨碍读取偏好", () =>
        {
            var root = Directory.CreateTempSubdirectory("qbox-widget-legacy-");
            var path = Path.Combine(root.FullName, "desktop-organization.json");
            try
            {
                const string legacy = """
                    {"version":2,"hotkey":"Ctrl+Shift+D","startWithWindows":true,"fences":[],"assignments":[],
                    "looseLayout":[],"savedLayouts":[],"usesFileBoxRules":true,"doubleClickHideDesktop":true,
                    "assistantHiddenForRestore":true,
                    "widgets":{"showAssistant":true,"showClockWeather":true,"weatherEnabled":true,
                    "weatherCity":"深圳","showNotes":true,"showTodo":true,"notes":[],"todos":[]}}
                    """;
                File.WriteAllText(path, legacy);
                var loaded = DesktopOrganizerStateFile.Read(path, (_, _) => throw new InvalidOperationException("不需要重写旧配置"));
                Equal("Ctrl+Shift+D", loaded.Hotkey);
                True(loaded.StartWithWindows && loaded.Widgets is { ShowAssistant: true, ShowClockWeather: true, WeatherEnabled: true });
                True(!loaded.HideAssistantOnRestore && loaded.AssistantVisible && loaded.WithArrangementEnabled(false).AssistantVisible);
                Equal("", DesktopOrganizerState.Empty.Hotkey);
            }
            finally { File.Delete(path); root.Delete(); }
        });

        checks.Run("桌面落点跨 DPI 与负屏幕原点换算，拔屏回退后可恢复原锚点", () =>
        {
            var primary = new DesktopMonitorGeometry("primary", new(0, 0, 1920, 1040), 1);
            var left = new DesktopMonitorGeometry("left", new(-1920, -120, 0, 960), 1.5);
            var saved = DesktopPlacement.Capture("note.lnk", left, 2, 4, -1770, 180);
            Equal(new DesktopAnchor("left", 100, 200), saved.Anchor);
            var moved = left with { WorkArea = new(1920, 32, 3520, 932), Scale = 1.25 };
            var projected = DesktopPlacement.Project(saved, [primary, moved], primary, 60, 124);
            Equal(2045, projected.X);
            Equal(282, projected.Y);
            var fallback = DesktopPlacement.Project(saved, [primary], primary, 48, 98);
            Equal("primary", fallback.Monitor);
            Equal(100, fallback.X);
            Equal(200, fallback.Y);
            Equal(saved.Anchor, fallback.Anchor);
            Equal(saved, DesktopPlacement.Project(fallback, [primary, left], primary, 72, 147));
            var atEdge = DesktopPlacement.Capture("edge", primary, 20, 11, 1890, 990);
            var smaller = primary with { WorkArea = new(0, 0, 1024, 720), Scale = 1.5 };
            var clamped = DesktopPlacement.Project(atEdge, [smaller], smaller, 72, 147);
            Equal(952, clamped.X);
            Equal(573, clamped.Y);
            var legacy = new DesktopLoosePosition("legacy", "unknown", 0, 0, -9000, -9000);
            var recovered = DesktopPlacement.Project(legacy, [primary], primary, 48, 98);
            Equal("primary", recovered.Monitor);
            Equal(0, recovered.X);
            Equal(0, recovered.Y);

            var left125 = new DesktopMonitorGeometry("DISPLAY2", new(-1920, 0, 0, 1140), 1.25);
            var pri125 = new DesktopMonitorGeometry("DISPLAY1", new(0, 0, 1920, 1020), 1.25);
            var captured = DesktopPlacement.Capture("left.lnk", left125, 1, 2, -1800, 250);
            var roundTrip = DesktopPlacement.Project(captured, [left125, pri125], pri125, 60, 120);
            Equal(-1800, roundTrip.X);
            Equal(250, roundTrip.Y);
        });

        checks.Run("首次、手动和自动整理采用相同的文件准入条件", () =>
        {
            var pos = new DesktopIconPosition(0, 0, 80, 100, 48);
            DesktopIcon Item(string path, bool directory = false, bool shell = false) => new(path, path, directory, shell, pos);
            var icons = new[] { Item("系统", shell: true), Item("app.lnk"), Item("site.url"), Item("folder.lnk", directory: true),
                Item("a.png"), Item("report.txt"), Item("archive.zip"), Item("app.exe") };
            var eligible = icons.Where(DesktopItemOrganizer.CanCollect).Select(icon => icon.Target).ToArray();
            True(eligible.SequenceEqual(["folder.lnk", "a.png", "report.txt", "archive.zip", "app.exe"]));
            var fileBox = new DesktopFence(Guid.NewGuid(), "文件", DesktopFenceKind.RecentFiles);
            var state = DesktopOrganizerState.Empty with { Fences = [fileBox] };
            True(DesktopItemOrganizer.PendingCollection(state, icons).SequenceEqual(eligible));
            True(DesktopItemOrganizer.Matches(icons[4], DesktopRecentCategoryFilter.Images));
            True(!DesktopItemOrganizer.Matches(icons[5], DesktopRecentCategoryFilter.Images));
        });

        checks.Run("旧分类合并只改变图标归属，置顶随改名并在移出时清除", () =>
        {
            var recent = new DesktopFence(Guid.NewGuid(), "最近", DesktopFenceKind.RecentFiles, Left: 640);
            var software = new DesktopFence(Guid.NewGuid(), "软件");
            var photos = new DesktopFence(Guid.NewGuid(), "图片与压缩");
            var custom = new DesktopFence(Guid.NewGuid(), "工作");
            var state = DesktopOrganizerState.Empty with
            {
                Fences = [recent, software, photos, custom],
                Assignments = [new("D:/desk/app.lnk", software.Id), new("D:/desk/script.cmd", software.Id),
                    new("D:/desk/a.png", photos.Id), new("D:/desk/work.txt", custom.Id)]
            };
            var migrated = state.WithLayout(DesktopBoxLayout.MergeLegacy(state.CaptureLayout("当前")));
            Equal(2, migrated.Fences.Length);
            var file = migrated.Fences.Single(box => box.Kind == DesktopFenceKind.RecentFiles);
            Equal("最近", file.Name);
            Equal(640d, file.Left);
            Equal(3, migrated.Assignments.Length);
            Equal(2, migrated.Assignments.Count(item => item.BoxId == file.Id));
            Equal(custom.Id, migrated.Assignments.Single(item => item.Target.EndsWith("work.txt")).BoxId);
            var pinned = file with { PinnedTargets = ["D:/desk/a.png"], SortMode = DesktopFenceSortMode.NameAscending };
            var placed = migrated with { Fences = [pinned, custom] };
            var renamed = DesktopItemOrganizer.RenameTarget(placed, "D:/desk/a.png", "D:/desk/z.png");
            var ordered = DesktopItemOrganizer.Sort(new[]
            {
                new DesktopIcon("a.cmd", "D:/desk/script.cmd", false, false, new(0, 0, 80, 100, 48)),
                new DesktopIcon("z.png", "D:/desk/z.png", false, false, new(0, 0, 80, 100, 48))
            }, renamed.Fences[0]);
            Equal("z.png", ordered[0].Name);
            Equal(0, renamed.Assign(["D:/desk/z.png"], null).Fences[0].PinnedTargets!.Length);
        });

        checks.Run("旧配置迁移保留关闭状态和原始布局备份，重新读取不会重复合并", () =>
        {
            var directory = Directory.CreateTempSubdirectory("qbox-file-box-migration-");
            try
            {
                var path = Path.Combine(directory.FullName, "organizer.json");
                var file = new DesktopFence(Guid.NewGuid(), "最近", DesktopFenceKind.RecentFiles);
                var original = DesktopOrganizerState.Empty with { UsesFileBoxRules = false, HasLayout = true,
                    Fences = [file], Assignments = [new("D:/desk/photo.png", file.Id)] };
                var source = JsonSerializer.Serialize(original, Json);
                File.WriteAllText(path, source);
                void Save(string target, DesktopOrganizerState state) => File.WriteAllText(target, JsonSerializer.Serialize(state, Json));
                var migrated = DesktopOrganizerStateFile.Read(path, Save);
                True(!migrated.Enabled && migrated.HasLayout && migrated.UsesFileBoxRules);
                Equal("最近", migrated.Fences.Single().Name);
                Equal(file.Id, migrated.Assignments.Single().BoxId);
                Equal(source, File.ReadAllText(path + ".pre-file-box.bak"));
                Equal(file.Id, DesktopOrganizerStateFile.Read(path, (_, _) => throw new InvalidOperationException()).Fences.Single().Id);

                // 回退旧版再保存空布局时，旧备份不能阻止一键整理加载当前配置。
                var empty = original with { Fences = [], Assignments = [] };
                Save(path, empty);
                var replacementSource = File.ReadAllText(path);
                var replacement = DesktopOrganizerStateFile.Read(path, Save);
                True(replacement.UsesFileBoxRules && replacement.HasLayout && !replacement.Enabled);
                Equal(source, File.ReadAllText(path + ".pre-file-box.bak"));
                var secondBackup = Directory.GetFiles(directory.FullName).Single(filePath =>
                    filePath.StartsWith(path + ".pre-file-box.bak.", StringComparison.Ordinal));
                Equal(replacementSource, File.ReadAllText(secondBackup));
            }
            finally { directory.Delete(recursive: true); }
        });

        checks.Run("桌面布局自动快照合并重复事件、保留手工快照并拦截损坏快照", () =>
        {
            var now = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
            var fence = new DesktopFence(Guid.NewGuid(), "工作", Monitor: @"\\.\DISPLAY1");
            var state = DesktopOrganizerState.Empty with { Enabled = true, HasLayout = true, Fences = [fence] };
            var manual = state.CaptureLayout("手工基准");
            state = state with { SavedLayouts = [manual] };

            var first = DesktopAutoSnapshotPolicy.TryCaptureAutoSnapshot(state, "拓扑变化", now, TimeSpan.FromSeconds(30), maxAutoSnapshots: 2);
            Equal(2, first.SavedLayouts.Length);

            // 30 秒内重复触发应合并
            var coalesced = DesktopAutoSnapshotPolicy.TryCaptureAutoSnapshot(first, "拓扑变化", now.AddSeconds(10), TimeSpan.FromSeconds(30), maxAutoSnapshots: 2);
            Equal(2, coalesced.SavedLayouts.Length);

            // 超过上限仅裁剪最旧自动快照，保留手工快照
            var second = DesktopAutoSnapshotPolicy.TryCaptureAutoSnapshot(first, "导入前", now.AddMinutes(1), TimeSpan.FromSeconds(30), maxAutoSnapshots: 2);
            var third = DesktopAutoSnapshotPolicy.TryCaptureAutoSnapshot(second, "切换前", now.AddMinutes(2), TimeSpan.FromSeconds(30), maxAutoSnapshots: 2);
            Equal(3, third.SavedLayouts.Length);
            True(third.SavedLayouts.Any(s => s.Name == "手工基准"));

            // 损坏快照被拒绝
            True(!DesktopAutoSnapshotPolicy.ValidateSnapshot(null));
            True(!DesktopAutoSnapshotPolicy.ValidateSnapshot(manual with { Name = "" }));

            // 恢复预检统计失联显示器
            var preview = DesktopAutoSnapshotPolicy.BuildRestorePreview(manual, [@"\\.\DISPLAY2"]);
            Equal(1, preview.MissingScreens);
            Equal(0, preview.MatchedScreens);

            // T08：显式切换布局传入零合并窗口时，5 秒内连续 A→B→C 保留两个独立撤销点
            var beforeB = DesktopAutoSnapshotPolicy.TryCaptureAutoSnapshot(state, "切换布局前", now, TimeSpan.Zero, maxAutoSnapshots: 5);
            var beforeC = DesktopAutoSnapshotPolicy.TryCaptureAutoSnapshot(beforeB, "切换布局前", now.AddSeconds(2), TimeSpan.Zero, maxAutoSnapshots: 5);
            Equal(3, beforeC.SavedLayouts.Length);

            // Fix #9：同一秒内连续两次切换不得产生重名快照
            var sameSec1 = DesktopAutoSnapshotPolicy.TryCaptureAutoSnapshot(state, "切换布局前", now, TimeSpan.Zero, maxAutoSnapshots: 5);
            var sameSec2 = DesktopAutoSnapshotPolicy.TryCaptureAutoSnapshot(sameSec1, "切换布局前", now, TimeSpan.Zero, maxAutoSnapshots: 5);
            Equal(3, sameSec2.SavedLayouts.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        });

        checks.Run("便签和待办使用同一列并复用空位", () =>
        {
            var recent = DesktopBoxLayout.FindSlot(1300, 830, [], fileBox: true)!.Value;
            var width = DesktopBoxLayout.DefaultProjectWidth;
            var note = DesktopBoxLayout.FindWidgetSlot(1300, 830, [recent], width, 235, recent.Left)!.Value;
            var todo = DesktopBoxLayout.FindWidgetSlot(1300, 830, [recent, note], width, 230, recent.Left)!.Value;
            Equal(note.Left, todo.Left);
            Equal(note.Right, todo.Right);
            Equal(10, todo.Top - note.Bottom);
            Equal(note, DesktopBoxLayout.FindWidgetSlot(1300, 830, [recent, todo], width, 235, recent.Left));
            Equal(null, DesktopBoxLayout.FindWidgetSlot(520, 380, [new(0, 0, 520, 380)], width, 235, null));
        });

        checks.Run("整理恢复后阻止格子操作，格位按列对齐并能复用", () =>
        {
            True(DesktopActions.CanUseArrangement(DesktopAction.Organize, false));
            True(!DesktopActions.CanUseArrangement(DesktopAction.NewBox, false));
            True(DesktopActions.Commands.All(command => command.Argument != "collect-loose"));
            True(!DesktopActions.CanUseArrangement(DesktopAction.ResetInitial, false));
            True(DesktopActions.CanUseArrangement(DesktopAction.NewBox, true));
            var file = DesktopBoxLayout.FindSlot(1300, 830, [], fileBox: true)!.Value;
            var first = DesktopBoxLayout.FindSlot(1300, 830, [file], fileBox: false)!.Value;
            var second = DesktopBoxLayout.FindSlot(1300, 830, [file, first], fileBox: false)!.Value;
            var third = DesktopBoxLayout.FindSlot(1300, 830, [file, first, second], fileBox: false)!.Value;
            Equal(320, file.Width);
            Equal(260, first.Width);
            Equal(10, file.Left - first.Right);
            Equal(first.Left, second.Left);
            Equal(10, second.Top - first.Bottom);
            Equal(first.Top, third.Top);
            Equal(10, first.Left - third.Right);
            Equal(first, DesktopBoxLayout.FindSlot(1300, 830, [file, second, third], fileBox: false));
            var shifted = new FenceBounds(1000, 12, 1300, 760);
            var box = DesktopBoxLayout.FindSlot(1400, 830, [shifted], fileBox: false, shifted.Left)!.Value;
            var note = DesktopBoxLayout.FindWidgetSlot(1400, 830, [shifted, box], 260, 235, shifted.Left)!.Value;
            Equal(box.Left, note.Left);
            Equal(box.Right, note.Right);
            Equal(box.Bottom + 10, note.Top);
            Equal(shifted.Left - 10, box.Right);
            Equal(null, DesktopBoxLayout.FindSlot(480, 280, [new(0, 0, 480, 280)], fileBox: false));
        });

        checks.Run("壁纸坐标对齐、多屏匹配与原生桌面 Z-Order 覆盖检查", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            // 125% DPI 下，顶部有 60px 任务栏时，壁纸顶部相对工作区应上移 -48 DIP，确保与系统桌面 1:1 对齐。
            var fill = DesktopWallpaperProvider.ComputePlacement(
                DesktopWallpaperPosition.Fill, 1800, 1125,
                0, 0, 1800, 1125,
                0, 60,
                0, 0, 1800, 1125, 1.25);
            Equal(0.0, fill.Left);
            Equal(-48.0, fill.Top);
            Equal(1440.0, fill.Width);
            Equal(900.0, fill.Height);

            // Fit 模式下宽屏图片保持比例并垂直居中。
            var fit = DesktopWallpaperProvider.ComputePlacement(
                DesktopWallpaperPosition.Fit, 1000, 500,
                0, 0, 1000, 1000,
                0, 0,
                0, 0, 1000, 1000, 1.0);
            Equal(0.0, fit.Left);
            Equal(250.0, fit.Top);
            Equal(1000.0, fit.Width);
            Equal(500.0, fit.Height);

            // Span 模式下副屏偏移相对虚拟桌面起点。
            var span = DesktopWallpaperProvider.ComputePlacement(
                DesktopWallpaperPosition.Span, 3840, 1080,
                1920, 0, 1920, 1080,
                1920, 0,
                0, 0, 3840, 1080, 1.0);
            Equal(-1920.0, span.Left);
            Equal(0.0, span.Top);
            Equal(3840.0, span.Width);

            // 多屏壁纸按最大交集面积匹配。
            var snapshot = new DesktopWallpaperSnapshot(
                [
                    new("M1", new(0, 0, 1800, 1125), @"C:\wp1.jpg"),
                    new("M2", new(1800, 0, 3720, 1080), @"C:\wp2.jpg")
                ],
                DesktopWallpaperPosition.Fill, 0x00112233, new(0, 0, 3720, 1125));
            Equal(@"C:\wp2.jpg", snapshot.FindImageForMonitor(1800, 0, 3720, 1080));
            Equal((byte)0x33, snapshot.BackgroundRgb.R);
            Equal((byte)0x22, snapshot.BackgroundRgb.G);
            Equal((byte)0x11, snapshot.BackgroundRgb.B);

            // Z-Order 校验：可见 SysListView32 出现在任意 QBox 窗口之上时必须判定为无效并触发重排。
            nint box = 0x101, canvas = 0x102, nativeList = 0x200;
            True(DesktopWindowLayer.IsZOrderValid([(box, true), (canvas, true), (nativeList, true)], [box, canvas], nativeList));
            True(!DesktopWindowLayer.IsZOrderValid([(box, true), (nativeList, true), (canvas, true)], [box, canvas], nativeList));
            True(!DesktopWindowLayer.IsZOrderValid([(nativeList, true), (box, true), (canvas, true)], [box, canvas], nativeList));
            True(DesktopWindowLayer.IsZOrderValid([(nativeList, false), (box, true), (canvas, true)], [box, canvas], nativeList));
        });

        checks.Run("200% DPI 未缩放 GetSpacing 网格步长校准", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            // 200% DPI 下 GetSpacing 返回未缩放的 75×102，实际图标坐标间距为 150×204，必须校准为 150×204。
            var (cw200, ch200) = DesktopIconCatalog.NormalizeSpacing(75, 102, 96, 2.0,
                [(27, 2), (27, 206), (177, 2), (327, 2)]);
            Equal(150, cw200);
            Equal(204, ch200);

            // 单图标兜底：无多列坐标但 75 <= 96 时，仍校准为 150×204。
            var (cwSingle, chSingle) = DesktopIconCatalog.NormalizeSpacing(75, 102, 96, 2.0, [(27, 2)]);
            Equal(150, cwSingle);
            Equal(204, chSingle);

            // 125% DPI 下 GetSpacing 已返回缩放后的 95×122，实际间距也是 95×122，绝不能重复乘。
            var (cw125, ch125) = DesktopIconCatalog.NormalizeSpacing(95, 122, 60, 1.25,
                [(19, 3), (19, 125), (114, 3)]);
            Equal(95, cw125);
            Equal(122, ch125);

            // 200% DPI 下 GetSpacing 已返回缩放后的 150×204，即使图标碰巧隔列/隔行摆放（间距 300×408），也绝不能二次翻倍。
            var (cwSparse, chSparse) = DesktopIconCatalog.NormalizeSpacing(150, 204, 96, 2.0,
                [(27, 2), (327, 2), (27, 410)]);
            Equal(150, cwSparse);
            Equal(204, chSparse);
        });

        checks.Run("休眠唤醒瞬态 DPI 切换不破坏散放图标锚点与网格位置", () =>
        {
            var hiDpi = new DesktopMonitorGeometry(@"\\.\DISPLAY1", new(0, 0, 2880, 1704), 2.0);
            var transientLowDpi = new DesktopMonitorGeometry(@"\\.\DISPLAY1", new(0, 0, 2880, 1704), 1.0);
            var original = new[]
            {
                DesktopPlacement.Capture("recycle", hiDpi, 0, 0, 27, 2),
                DesktopPlacement.Capture("pc", hiDpi, 1, 0, 177, 2),
                DesktopPlacement.Capture("control", hiDpi, 0, 1, 27, 206),
                DesktopPlacement.Capture("store", hiDpi, 1, 1, 177, 206),
                DesktopPlacement.Capture("qbox", hiDpi, 0, 2, 27, 410)
            };

            // 模拟休眠唤醒瞬态：屏幕短暂报告 100% 缩放，而 Explorer 仍沿用 200% 网格 150×204。
            var duringWake = new List<DesktopLoosePosition>();
            foreach (var item in original)
                duringWake.Add(DesktopPlacement.ResolveKnown(item, [transientLowDpi], transientLowDpi, 27, 2, 150, 204, 48, duringWake));

            // 瞬态重排后必须保留原锚点，不能用 scale=1.0 把逻辑锚点翻倍写坏。
            for (var i = 0; i < original.Length; i++)
                Equal(original[i].Anchor, duringWake[i].Anchor);

            // 屏幕恢复 200% 缩放后，所有散放图标必须精确回到原始行列和像素坐标。
            var recovered = new List<DesktopLoosePosition>();
            foreach (var item in duringWake)
                recovered.Add(DesktopPlacement.ResolveKnown(item, [hiDpi], hiDpi, 27, 2, 150, 204, 96, recovered));

            for (var i = 0; i < original.Length; i++)
            {
                Equal(original[i].GridCol, recovered[i].GridCol);
                Equal(original[i].GridRow, recovered[i].GridRow);
                Equal(original[i].X, recovered[i].X);
                Equal(original[i].Y, recovered[i].Y);
            }
        });

        checks.Run("慢速二次单击文件名触发待重命名，双击、拖动与点击图标均正确互斥", () =>
        {
            var gesture = new DesktopClickGesture();
            DesktopClickOutcome Up(string? target, double x, double y, long time) =>
                gesture.ReleaseWithOutcome(target, x, y, time, 500, 8, 10);

            // 未选中项单击标题 -> 仅选中，不触发重命名
            gesture.Press("a.txt", 20, 40, wasSelected: false, onTitle: true);
            Equal(DesktopClickOutcome.None, Up("a.txt", 20, 40, 100));

            // 已选中项超过双击时间间隔后再次单击标题 -> PendingRename
            gesture.Press("a.txt", 20, 40, wasSelected: true, onTitle: true);
            Equal(DesktopClickOutcome.PendingRename, Up("a.txt", 20, 40, 800));

            // 已选中项快速双击（<=500ms） -> Activate（打开），不进入重命名
            gesture.Press("a.txt", 20, 40, wasSelected: true, onTitle: true);
            Equal(DesktopClickOutcome.Activate, Up("a.txt", 20, 40, 1000));

            // 已选中项单击图标图案而非标题 -> None
            gesture.Press("a.txt", 20, 10, wasSelected: true, onTitle: false);
            Equal(DesktopClickOutcome.None, Up("a.txt", 20, 10, 2000));

            // 选中后拖动 -> None（不误触重命名）
            gesture.Press("a.txt", 20, 40, wasSelected: true, onTitle: true);
            True(gesture.Move(32, 40, 8, 10));
            Equal(DesktopClickOutcome.None, Up("a.txt", 32, 40, 2800));

            // 切换目标或取消 -> None
            gesture.Press("a.txt", 20, 40, wasSelected: true, onTitle: true);
            gesture.ObserveTarget("b.txt");
            Equal(DesktopClickOutcome.None, Up("a.txt", 20, 40, 3500));
            gesture.Press("a.txt", 20, 40, wasSelected: true, onTitle: true);
            gesture.Cancel();
            Equal(DesktopClickOutcome.None, Up("a.txt", 20, 40, 4200));
        });

        checks.Run("重命名策略对齐 Windows 扩展名显示/隐藏、快捷方式、点开头文件与零静默 Trim", () =>
        {
            DesktopIcon FileIcon(string name, string target, bool dir = false) =>
                new(name, target, dir, false, new(0, 0, 80, 90, 48));

            // 显示已知扩展名
            var txtShown = FileIcon("1.txt", @"C:\Desktop\1.txt");
            Equal("1.txt", DesktopRenamePolicy.GetEditableName(txtShown, hideKnownExtensions: false));
            Equal(1, DesktopRenamePolicy.GetInitialSelectionLength("1.txt", false, isExtensionHidden: false));
            Equal("new 1.txt", DesktopRenamePolicy.ResolveTargetFileName(txtShown, "new 1.txt", hideKnownExtensions: false));

            // 隐藏已知扩展名：编辑框隐藏 .txt，选区为全长，提交自动补回 .txt（防止生成 .txt.txt）
            var txtHidden = FileIcon("1", @"C:\Desktop\1.txt");
            Equal("1", DesktopRenamePolicy.GetEditableName(txtHidden, hideKnownExtensions: true));
            True(DesktopRenamePolicy.IsExtensionHiddenInEditor(txtHidden, hideKnownExtensions: true));
            Equal(1, DesktopRenamePolicy.GetInitialSelectionLength("1", false, isExtensionHidden: true));
            Equal("新名称.txt", DesktopRenamePolicy.ResolveTargetFileName(txtHidden, "新名称", hideKnownExtensions: true));

            // 多重扩展名
            var multi = FileIcon("report.final.xlsx", @"C:\Desktop\report.final.xlsx");
            Equal(12, DesktopRenamePolicy.GetInitialSelectionLength("report.final.xlsx", false, isExtensionHidden: false));

            // 无扩展名与点开头文件（Windows 实测 .gitignore 全选 10 字符）
            Equal(6, DesktopRenamePolicy.GetInitialSelectionLength("README", false, isExtensionHidden: false));
            Equal(10, DesktopRenamePolicy.GetInitialSelectionLength(".gitignore", false, isExtensionHidden: false));

            // 带点文件夹全选
            var dir = FileIcon("文件夹.v1", @"C:\Desktop\文件夹.v1", dir: true);
            Equal("文件夹.v1", DesktopRenamePolicy.GetEditableName(dir, hideKnownExtensions: true));
            Equal(6, DesktopRenamePolicy.GetInitialSelectionLength("文件夹.v1", isDirectory: true, isExtensionHidden: false));

            // .lnk / .url 快捷方式始终隐藏真实后缀，提交时保留后缀
            var lnk = FileIcon("文本编辑器快捷方式", @"C:\Desktop\文本编辑器快捷方式.lnk");
            Equal("文本编辑器快捷方式", DesktopRenamePolicy.GetEditableName(lnk, hideKnownExtensions: false));
            Equal("改名后.lnk", DesktopRenamePolicy.ResolveTargetFileName(lnk, "改名后", hideKnownExtensions: false));

            // 隐藏扩展名状态下若用户已输入原后缀，不再叠加为 .txt.txt
            Equal("报告.txt", DesktopRenamePolicy.ResolveTargetFileName(txtHidden, "报告.txt", hideKnownExtensions: true));

            // 扩展名修改检测（仅大小写不同不算变更，目录不算变更）
            True(DesktopRenamePolicy.ChangesExtension(txtShown, "1.log"));
            True(!DesktopRenamePolicy.ChangesExtension(txtShown, "1.TXT"));
            True(!DesktopRenamePolicy.ChangesExtension(dir, "文件夹.v2"));

            // 语法与保留设备名校验
            True(DesktopRenamePolicy.ValidateFileNameSyntax("正常测试😀.txt") == null);
            True(DesktopRenamePolicy.ValidateFileNameSyntax("a/b.txt") != null);
            True(DesktopRenamePolicy.ValidateFileNameSyntax("test.") != null);
            True(DesktopRenamePolicy.ValidateFileNameSyntax("test ") != null);
            True(DesktopRenamePolicy.ValidateFileNameSyntax("CON") != null);
            True(DesktopRenamePolicy.ValidateFileNameSyntax("con.txt") != null);

            // 重名递增建议名称
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "exists.txt", "exists (2).txt" };
            Equal("exists (3).txt", DesktopRenamePolicy.BuildUniqueCollisionName("exists.txt", existing.Contains));
            Equal("folder (2)", DesktopRenamePolicy.BuildUniqueCollisionName("folder", n => n == "folder", isDirectory: true));

            // 不静默 Trim 用户输入的尾部空格
            Equal("abc ", DesktopRenamePolicy.ResolveTargetFileName(txtShown, "abc ", hideKnownExtensions: false));
        });

        checks.Run("屏幕身份匹配基线：旧布局沿用 DISPLAYx 且不自动补绑，新布局跟随物理身份，缺失与歧义临时回退主屏", () =>
        {
            const string devInternal = @"\\?\DISPLAY#INTERNAL#001";
            const string devExternalA = @"\\?\DISPLAY#EXTERNAL_A#002";

            // 初始拓扑：内屏 DISPLAY2（主屏），外接屏 A 占 DISPLAY1（负坐标副屏）。
            var beforeInternal = new DesktopMonitorGeometry(@"\\.\DISPLAY2", new(0, 0, 1920, 1040), 1.0, devInternal, new(0, 0, 1920, 1080), IsPrimary: true);
            var beforeExternalA = new DesktopMonitorGeometry(@"\\.\DISPLAY1", new(-1920, 0, 0, 1040), 1.0, devExternalA, new(-1920, 0, 0, 1080), IsPrimary: false);

            // 交换后拓扑：A 变成 DISPLAY5，内屏占用了 DISPLAY1（并成为主屏）。
            var afterInternal = new DesktopMonitorGeometry(@"\\.\DISPLAY1", new(0, 0, 1920, 1040), 1.0, devInternal, new(0, 0, 1920, 1080), IsPrimary: true);
            var afterExternalA = new DesktopMonitorGeometry(@"\\.\DISPLAY5", new(-1920, 0, 0, 1040), 1.0, devExternalA, new(-1920, 0, 0, 1080), IsPrimary: false);
            var swapped = new[] { afterInternal, afterExternalA };

            // 旧布局样本（无 MonitorDeviceId）
            var legacyFenceJson = """{"id":"11111111-1111-1111-1111-111111111111","name":"旧格子","monitor":"\\\\.\\DISPLAY1","left":24,"top":40,"width":280,"height":260}""";
            var legacyFence = JsonSerializer.Deserialize<DesktopFence>(legacyFenceJson, Json)!;
            Equal(null, legacyFence.MonitorDeviceId);
            var legacyAnchor = new DesktopAnchor(@"\\.\DISPLAY1", 100, 120);
            var legacyLoose = new DesktopLoosePosition("legacy.txt", @"\\.\DISPLAY1", 1, 1, -1820, 120, legacyAnchor);

            // 交换后旧对象沿用旧规则命中 DISPLAY1（内屏），且 ResolveKnown 不自动补绑物理身份。
            var legacyMatch = DesktopPlacement.MatchMonitor(swapped, legacyFence.Monitor, legacyFence.MonitorDeviceId);
            Equal(@"\\.\DISPLAY1", legacyMatch.Monitor?.Name);
            Equal(DesktopMonitorMatchReason.LegacyNameMatched, legacyMatch.Reason);
            True(!legacyMatch.IsTemporaryFallback);

            var legacyProjected = DesktopPlacement.ResolveKnown(legacyLoose, swapped, legacyMatch.Monitor!, 15, 2, 96, 96, 48, []);
            Equal(null, legacyProjected.Anchor?.MonitorDeviceId);

            // 旧快照往返序列化不新增设备绑定。
            var legacyRoundTrip = JsonSerializer.Deserialize<DesktopFence>(JsonSerializer.Serialize(legacyFence, Json), Json)!;
            Equal(null, legacyRoundTrip.MonitorDeviceId);

            // 新布局样本（已绑定外接屏身份 A）。
            var boundFence = new DesktopFence(Guid.NewGuid(), "新格子", Monitor: @"\\.\DISPLAY1", Left: 24, Top: 40, MonitorDeviceId: devExternalA);
            var boundLoose = DesktopPlacement.Capture("bound.txt", beforeExternalA, 1, 1, -1824, 96);
            Equal(devExternalA, boundLoose.Anchor?.MonitorDeviceId);

            // 交换后新对象跟随物理身份 A（DISPLAY5）。
            var boundMatch = DesktopPlacement.MatchMonitor(swapped, boundFence.Monitor, boundFence.MonitorDeviceId);
            Equal(@"\\.\DISPLAY5", boundMatch.Monitor?.Name);
            Equal(DesktopMonitorMatchReason.DeviceIdMatched, boundMatch.Reason);
            True(!boundMatch.IsTemporaryFallback);

            var looseMatch = DesktopPlacement.MatchMonitor(swapped, boundLoose.Anchor!.Monitor, boundLoose.Anchor.MonitorDeviceId);
            Equal(@"\\.\DISPLAY5", looseMatch.Monitor?.Name);
            var boundResolved = DesktopPlacement.ResolveKnown(boundLoose, swapped, looseMatch.Monitor!, -1905, 2, 96, 96, 48, []);
            Equal(@"\\.\DISPLAY5", boundResolved.Monitor);
            Equal(devExternalA, boundResolved.Anchor?.MonitorDeviceId);
            Equal(boundLoose.Anchor.OffsetX, boundResolved.Anchor?.OffsetX);
            Equal(boundLoose.Anchor.OffsetY, boundResolved.Anchor?.OffsetY);

            // 设备缺失：临时回退主屏，但保留原身份和偏移。
            var missingMatch = DesktopPlacement.MatchMonitor([afterInternal], boundLoose.Anchor.Monitor, boundLoose.Anchor.MonitorDeviceId);
            Equal(afterInternal.Name, missingMatch.Monitor?.Name);
            Equal(DesktopMonitorMatchReason.DeviceIdMissingFallbackPrimary, missingMatch.Reason);
            True(missingMatch.IsTemporaryFallback);
            var missingResolved = DesktopPlacement.ResolveKnown(boundLoose, [afterInternal], missingMatch.Monitor!, 15, 2, 96, 96, 48, []);
            Equal(devExternalA, missingResolved.Anchor?.MonitorDeviceId);
            Equal(boundLoose.Anchor.OffsetX, missingResolved.Anchor?.OffsetX);
            Equal(boundLoose.Anchor.OffsetY, missingResolved.Anchor?.OffsetY);

            // 设备身份重复（歧义）：临时回退主屏，但保留原身份和偏移。
            var dupA1 = afterExternalA with { Name = @"\\.\DISPLAY5" };
            var dupA2 = afterExternalA with { Name = @"\\.\DISPLAY6", WorkArea = new(-3840, 0, -1920, 1040) };
            var dupMatch = DesktopPlacement.MatchMonitor([afterInternal, dupA1, dupA2], boundFence.Monitor, boundFence.MonitorDeviceId);
            Equal(afterInternal.Name, dupMatch.Monitor?.Name);
            Equal(DesktopMonitorMatchReason.DeviceIdAmbiguousFallbackPrimary, dupMatch.Reason);
            True(dupMatch.IsTemporaryFallback);

            // 即使旧名称在当前拓扑中存在（DISPLAY1），已绑定缺失设备仍绝不误命中旧名称。
            var conflictMatch = DesktopPlacement.MatchMonitor([afterInternal], @"\\.\DISPLAY1", devExternalA);
            Equal(DesktopMonitorMatchReason.DeviceIdMissingFallbackPrimary, conflictMatch.Reason);
            True(conflictMatch.IsTemporaryFallback);

            // 无任何可用屏幕。
            var noneMatch = DesktopPlacement.MatchMonitor([], boundFence.Monitor, boundFence.MonitorDeviceId);
            Equal(null, noneMatch.Monitor);
            Equal(DesktopMonitorMatchReason.NoMonitorAvailable, noneMatch.Reason);
        });

        checks.Run("移至主显示器：3 格 + 17 散放图标 + 助手（含负坐标副屏），重复执行无重复快照，恢复快照完整还原", () =>
        {
            const string devLeft = @"\\?\DISPLAY#LEFT_NEG#001";
            const string devPrimary = @"\\?\DISPLAY#PRIMARY#002";
            var left = new DesktopMonitorGeometry(@"\\.\DISPLAY2", new(-1920, 0, 0, 1040), 1.0, devLeft, new(-1920, 0, 0, 1080), IsPrimary: false);
            var primary = new DesktopMonitorGeometry(@"\\.\DISPLAY1", new(0, 0, 1920, 1040), 1.0, devPrimary, new(0, 0, 1920, 1080), IsPrimary: true);
            var monitors = new[] { left, primary };

            var f1 = new DesktopFence(Guid.NewGuid(), "最近", DesktopFenceKind.RecentFiles, left.Name, 20, 40, 280, 260, MonitorDeviceId: devLeft);
            var f2 = new DesktopFence(Guid.NewGuid(), "工作", DesktopFenceKind.Custom, left.Name, 340, 40, 280, 260, MonitorDeviceId: devLeft);
            var f3 = new DesktopFence(Guid.NewGuid(), "工具", DesktopFenceKind.Custom, primary.Name, 1600, 40, 280, 260, MonitorDeviceId: devPrimary);
            var assignment = new DesktopIconAssignment("doc1.txt", f1.Id);

            var loose = Enumerable.Range(1, 17).Select(i =>
            {
                var src = i <= 10 ? left : primary;
                var col = (i - 1) % 5;
                var row = (i - 1) / 5;
                return DesktopPlacement.Capture($"loose-{i}.txt", src, col, row, src.WorkArea.Left + 15 + col * 96, src.WorkArea.Top + 2 + row * 96);
            }).ToArray();
            // 加入一条未在当前桌面出现的历史散放条目，验证迁移不改动它。
            var historical = DesktopPlacement.Capture("history.txt", left, 0, 5, -1905, 482);
            var liveLoose = loose.Select(l => l.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var noteId = Guid.NewGuid();
            var todoId = Guid.NewGuid();
            var notePlacement = new DesktopWidgetPlacement(left.Name, 40, 400, 240, 200, MonitorDeviceId: devLeft);
            var todoPlacement = new DesktopWidgetPlacement(left.Name, 320, 400, 240, 200, MonitorDeviceId: devLeft);
            var assistantPlacement = new DesktopWidgetPlacement(left.Name, 660, 40, 320, 354, Collapsed: true, Locked: true, MonitorDeviceId: devLeft);

            var widgets = new DesktopWidgetsConfig(
                ShowAssistant: false, // 隐藏助手也应保留显隐并迁移已有位置
                ShowClockWeather: true,
                WeatherEnabled: false,
                AssistantPlacement: assistantPlacement,
                ShowNotes: true,
                ShowTodo: true,
                Notes: [new DesktopStickyNote(noteId, "便签", "内容", NoteColor.Sand, notePlacement, DateTimeOffset.UtcNow)],
                Todos: [new DesktopTodoList(todoId, "待办", [], todoPlacement)],
                AssistantAppearance: new DesktopAssistantAppearance("112233", 0.8));

            var state = DesktopOrganizerState.Empty with
            {
                Enabled = true,
                HasLayout = true,
                Fences = [f1, f2, f3],
                Assignments = [assignment],
                LooseLayout = [.. loose, historical],
                Widgets = widgets
            };

            var plan = DesktopPrimaryMigration.Plan(state, monitors, primary, liveLoose, 15, 2, 96, 96, 48, "迁回主屏前 2026-12-21 11:20");
            True(plan.Success);
            True(plan.HasChanges);
            True(!plan.LimitedProtection);
            Equal("迁回主屏前 2026-12-21 11:20", plan.SnapshotName);

            var migrated = plan.CandidateState!;
            Equal(3, migrated.Fences.Length);
            Equal(1, migrated.Assignments.Length);
            Equal(assignment, migrated.Assignments[0]);
            True(migrated.Fences.All(f => f.Monitor == primary.Name && f.MonitorDeviceId == devPrimary));
            Equal(f1.Id, migrated.Fences[0].Id);
            Equal(f2.Id, migrated.Fences[1].Id);
            Equal(f3.Id, migrated.Fences[2].Id);

            // 助手保留显隐、锁定、折叠、外观，仅位置和绑定迁至主屏。
            Equal(false, migrated.Widgets!.ShowAssistant);
            Equal(true, migrated.Widgets.AssistantPlacement!.Collapsed);
            Equal(true, migrated.Widgets.AssistantPlacement.Locked);
            Equal("112233", migrated.Widgets.AssistantAppearance!.ColorHex);
            Equal(primary.Name, migrated.Widgets.AssistantPlacement.Monitor);
            Equal(devPrimary, migrated.Widgets.AssistantPlacement.MonitorDeviceId);

            // 便签与待办保持原屏与原绑定不动。
            Equal(left.Name, migrated.Widgets.Notes[0].Placement.Monitor);
            Equal(devLeft, migrated.Widgets.Notes[0].Placement.MonitorDeviceId);
            Equal(left.Name, migrated.Widgets.Todos[0].Placement.Monitor);
            Equal(devLeft, migrated.Widgets.Todos[0].Placement.MonitorDeviceId);

            // 17 个可见散放图标全部在主屏，历史条目保持原样。
            Equal(17, migrated.LooseLayout.Count(l => liveLoose.Contains(l.Target) && l.Monitor == primary.Name && l.Anchor?.MonitorDeviceId == devPrimary));
            var keptHistory = migrated.LooseLayout.Single(l => l.Target == "history.txt");
            Equal(left.Name, keptHistory.Monitor);
            Equal(devLeft, keptHistory.Anchor?.MonitorDeviceId);

            // 重复执行：无变化，不新增快照。
            var second = DesktopPrimaryMigration.Plan(migrated, monitors, primary, liveLoose, 15, 2, 96, 96, 48, "迁回主屏前 2026-12-21 11:20");
            True(second.Success);
            True(!second.HasChanges);
            Equal(1, migrated.SavedLayouts.Length);

            // 通过快照恢复原布局。
            var restored = migrated.WithLayout(migrated.SavedLayouts[0]);
            Equal(left.Name, restored.Fences[0].Monitor);
            Equal(devLeft, restored.Fences[0].MonitorDeviceId);
            Equal(left.Name, restored.Widgets!.AssistantPlacement!.Monitor);
            Equal(devLeft, restored.Widgets.AssistantPlacement.MonitorDeviceId);
            Equal(10, restored.LooseLayout.Count(l => liveLoose.Contains(l.Target) && l.Monitor == left.Name));

            // 小工作区仍原样迁移并靠起点，保留原始尺寸，不再因空间不足取消。
            var tinyPrimary = new DesktopMonitorGeometry(@"\\.\DISPLAY1", new(0, 0, 200, 150), 1.0, devPrimary, new(0, 0, 200, 150), IsPrimary: true);
            var tinyResult = DesktopPrimaryMigration.Plan(state, [left, tinyPrimary], tinyPrimary, liveLoose, 15, 2, 96, 96, 48, "迁回主屏前");
            True(tinyResult.Success);
            True(tinyResult.HasChanges);
            Equal(0d, tinyResult.CandidateState!.Fences[0].Left);
            Equal(0d, tinyResult.CandidateState.Fences[0].Top);
            Equal(f1.Width, tinyResult.CandidateState.Fences[0].Width);
            Equal(f1.Height, tinyResult.CandidateState.Fences[0].Height);

            // 目标主屏缺少物理身份：允许迁移，提示保护有限，并清除指向旧屏的冲突身份。
            var primaryNoId = primary with { DeviceId = null };
            var noIdResult = DesktopPrimaryMigration.Plan(state, [left, primaryNoId], primaryNoId, liveLoose, 15, 2, 96, 96, 48, "迁回主屏前");
            True(noIdResult.Success);
            True(noIdResult.LimitedProtection);
            True(noIdResult.CandidateState!.Fences.All(f => f.Monitor == primary.Name && f.MonitorDeviceId == null));
            Equal(null, noIdResult.CandidateState.Widgets!.AssistantPlacement!.MonitorDeviceId);
            True(noIdResult.CandidateState.LooseLayout.Where(l => liveLoose.Contains(l.Target)).All(l => l.Anchor?.MonitorDeviceId == null));
        });

        checks.Run("移至主显示器用例 A：两列贴边 390.4 / 260.8 DIP 原样迁移，保留小数坐标且不触发重排", () =>
        {
            const string devSecondary = @"\\?\DISPLAY#SEC#001";
            const string devPrimary = @"\\?\DISPLAY#PRI#002";

            // 125% 缩放：副屏 1920×1140（负坐标），主屏 1920×1020。
            var sec125 = new DesktopMonitorGeometry(@"\\.\DISPLAY2", new(-1920, 0, 0, 1140), 1.25, devSecondary, new(-1920, 0, 0, 1200), IsPrimary: false);
            var pri125 = new DesktopMonitorGeometry(@"\\.\DISPLAY1", new(0, 0, 1920, 1020), 1.25, devPrimary, new(0, 0, 1920, 1080), IsPrimary: true);
            VerifyEdgeToEdge(sec125, pri125);

            // 150% 缩放：2304×1224 工作区足以容纳相同 DIP 布局。
            var sec150 = new DesktopMonitorGeometry(@"\\.\DISPLAY2", new(-2304, 0, 0, 1224), 1.5, devSecondary, new(-2304, 0, 0, 1300), IsPrimary: false);
            var pri150 = new DesktopMonitorGeometry(@"\\.\DISPLAY1", new(0, 0, 2304, 1224), 1.5, devPrimary, new(0, 0, 2304, 1300), IsPrimary: true);
            VerifyEdgeToEdge(sec150, pri150);

            // 主副屏缩放不同（副屏 150%，主屏 125%，负坐标）。
            VerifyEdgeToEdge(sec150, pri125);

            static void VerifyEdgeToEdge(DesktopMonitorGeometry sec, DesktopMonitorGeometry pri)
            {
                var project = new DesktopFence(Guid.NewGuid(), "PROJECT", DesktopFenceKind.Custom, sec.Name, 1016, 0, 260, 390.4, MonitorDeviceId: sec.DeviceId);
                var recent = new DesktopFence(Guid.NewGuid(), "最近", DesktopFenceKind.RecentFiles, sec.Name, 1276, 260.8, 260, 492, MonitorDeviceId: sec.DeviceId);
                var shortcut = new DesktopFence(Guid.NewGuid(), "快捷", DesktopFenceKind.Custom, sec.Name, 1016, 390.4, 260, 362.4, MonitorDeviceId: sec.DeviceId);
                var assistant = new DesktopWidgetPlacement(sec.Name, 1276, 0, 260, 260.8, MonitorDeviceId: sec.DeviceId);
                var state = DesktopOrganizerState.Empty with
                {
                    Enabled = true,
                    HasLayout = true,
                    Fences = [project, recent, shortcut],
                    Widgets = DesktopWidgetsConfig.Empty with { ShowAssistant = true, AssistantPlacement = assistant }
                };

                var result = DesktopPrimaryMigration.Plan(state, [sec, pri], pri, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 15, 2, 96, 96, 48, "迁回主屏前");
                True(result.Success);
                True(result.HasChanges);
                Equal(0, result.AdjustedCount);

                var migrated = result.CandidateState!;
                Equal(3, migrated.Fences.Length);
                Equal((1016d, 0d), (migrated.Fences[0].Left, migrated.Fences[0].Top));
                Equal((1276d, 260.8d), (migrated.Fences[1].Left, migrated.Fences[1].Top));
                Equal((1016d, 390.4d), (migrated.Fences[2].Left, migrated.Fences[2].Top));
                Equal((1276d, 0d), (migrated.Widgets!.AssistantPlacement!.Left, migrated.Widgets.AssistantPlacement.Top));
                Equal(pri.Name, migrated.Fences[0].Monitor);
                Equal(pri.DeviceId, migrated.Fences[0].MonitorDeviceId);
                Equal(pri.Name, migrated.Widgets.AssistantPlacement.Monitor);
                Equal(pri.DeviceId, migrated.Widgets.AssistantPlacement.MonitorDeviceId);
            }
        });

        checks.Run("移至主显示器用例 B：越界限界、允许重叠、小数重复迁移无变化、旧对象补绑与临时回退", () =>
        {
            const string devSec = @"\\?\DISPLAY#SEC_B#001";
            const string devPri = @"\\?\DISPLAY#PRI_B#002";
            var sec = new DesktopMonitorGeometry(@"\\.\DISPLAY2", new(-1200, 0, 0, 800), 1.0, devSec, new(-1200, 0, 0, 800), IsPrimary: false);
            var pri = new DesktopMonitorGeometry(@"\\.\DISPLAY1", new(0, 0, 1200, 800), 1.0, devPri, new(0, 0, 1200, 800), IsPrimary: true);

            // 1. 实际尺寸限界：100% 缩放 1200×800，宽 800 的格子 Left=598 -> 400，Top 不变。
            var wide = new DesktopFence(Guid.NewGuid(), "宽格", DesktopFenceKind.Custom, sec.Name, 598, 50.5, 800, 260, MonitorDeviceId: devSec);
            // 2. 与主屏已有格子重叠仍保持 0，不被避让。
            var existingPri = new DesktopFence(Guid.NewGuid(), "主屏格子", DesktopFenceKind.Custom, pri.Name, 0, 0, 280, 260, MonitorDeviceId: devPri);
            var overlappingSec = new DesktopFence(Guid.NewGuid(), "重叠格子", DesktopFenceKind.Custom, sec.Name, 0, 0, 260, 200, MonitorDeviceId: devSec);
            // 3. 超宽格子靠起点并保留原宽度。
            var oversized = new DesktopFence(Guid.NewGuid(), "超宽", DesktopFenceKind.Custom, sec.Name, 120, 30, 1400, 900, MonitorDeviceId: devSec);
            // 4. 散放图标投影到 (15, 15) 与 (0,0) 格子重叠仍保留 (15, 15)，不改排到其他空位。
            var iconOnBox = DesktopPlacement.Capture("overlap.txt", sec, 0, 0, -1185, 15);
            // 5. 无锚点旧图标：按可确认源屏工作区原点与缩放换算偏移。
            var legacyNoAnchor = new DesktopLoosePosition("legacy-no-anchor.txt", sec.Name, 0, 0, -1160, 20, Anchor: null);
            var liveLoose = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "overlap.txt", "legacy-no-anchor.txt" };

            var state = DesktopOrganizerState.Empty with
            {
                Enabled = true,
                HasLayout = true,
                Fences = [wide, existingPri, overlappingSec, oversized],
                LooseLayout = [iconOnBox, legacyNoAnchor]
            };
            var result = DesktopPrimaryMigration.Plan(state, [sec, pri], pri, liveLoose, 15, 2, 96, 96, 48, "迁回主屏前");
            True(result.Success);
            True(result.HasChanges);

            var m = result.CandidateState!;
            Equal((400d, 50.5d), (m.Fences[0].Left, m.Fences[0].Top));
            Equal((0d, 0d), (m.Fences[1].Left, m.Fences[1].Top));
            Equal((0d, 0d), (m.Fences[2].Left, m.Fences[2].Top));
            Equal((0d, 0d), (m.Fences[3].Left, m.Fences[3].Top));
            Equal(1400d, m.Fences[3].Width);
            Equal(900d, m.Fences[3].Height);

            var migratedIcon = m.LooseLayout.Single(l => l.Target == "overlap.txt");
            Equal((15, 15), (migratedIcon.X, migratedIcon.Y));
            Equal(devPri, migratedIcon.Anchor?.MonitorDeviceId);

            var migratedLegacy = m.LooseLayout.Single(l => l.Target == "legacy-no-anchor.txt");
            Equal((40, 20), (migratedLegacy.X, migratedLegacy.Y));
            Equal(devPri, migratedLegacy.Anchor?.MonitorDeviceId);

            // 6. 已绑定主屏且带小数坐标 (24.8, 40.8) 重复迁移无变化、无快照。
            var decimalState = DesktopOrganizerState.Empty with
            {
                Enabled = true,
                HasLayout = true,
                Fences = [new DesktopFence(Guid.NewGuid(), "小数", DesktopFenceKind.Custom, pri.Name, 24.8, 40.8, 280, 260, MonitorDeviceId: devPri)]
            };
            var decimalResult = DesktopPrimaryMigration.Plan(decimalState, [pri], pri, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 15, 2, 96, 96, 48, "迁回主屏前");
            True(decimalResult.Success);
            True(!decimalResult.HasChanges);
            Equal(null, decimalResult.CandidateState);

            // 7. 旧对象缺物理身份首次迁移补绑并备份，第二次无变化。
            var unboundState = DesktopOrganizerState.Empty with
            {
                Enabled = true,
                HasLayout = true,
                Fences = [new DesktopFence(Guid.NewGuid(), "旧格", DesktopFenceKind.Custom, pri.Name, 24.8, 40.8, 280, 260, MonitorDeviceId: null)]
            };
            var unboundFirst = DesktopPrimaryMigration.Plan(unboundState, [pri], pri, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 15, 2, 96, 96, 48, "迁回主屏前");
            True(unboundFirst.Success);
            True(unboundFirst.HasChanges);
            Equal(devPri, unboundFirst.CandidateState!.Fences[0].MonitorDeviceId);
            Equal(1, unboundFirst.CandidateState.SavedLayouts.Length);
            var unboundSecond = DesktopPrimaryMigration.Plan(unboundFirst.CandidateState, [pri], pri, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 15, 2, 96, 96, 48, "迁回主屏前");
            True(unboundSecond.Success);
            True(!unboundSecond.HasChanges);

            // 8. 临时回退（原绑定指向缺失副屏）首次迁移更新绑定并备份，第二次无变化。
            var fallbackState = DesktopOrganizerState.Empty with
            {
                Enabled = true,
                HasLayout = true,
                Fences = [new DesktopFence(Guid.NewGuid(), "回退格", DesktopFenceKind.Custom, sec.Name, 24.8, 40.8, 280, 260, MonitorDeviceId: devSec)]
            };
            var fallbackFirst = DesktopPrimaryMigration.Plan(fallbackState, [pri], pri, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 15, 2, 96, 96, 48, "迁回主屏前");
            True(fallbackFirst.Success);
            True(fallbackFirst.HasChanges);
            Equal(pri.Name, fallbackFirst.CandidateState!.Fences[0].Monitor);
            Equal(devPri, fallbackFirst.CandidateState.Fences[0].MonitorDeviceId);
            Equal(1, fallbackFirst.CandidateState.SavedLayouts.Length);
            var fallbackSecond = DesktopPrimaryMigration.Plan(fallbackFirst.CandidateState, [pri], pri, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 15, 2, 96, 96, 48, "迁回主屏前");
            True(fallbackSecond.Success);
            True(!fallbackSecond.HasChanges);
        });
    }
}
