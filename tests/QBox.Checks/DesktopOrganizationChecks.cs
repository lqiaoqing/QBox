using QBox.Core.Organization;
using QBox.Windows;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class DesktopOrganizationChecks
{
    internal static void Run(CheckSuite checks)
    {
        checks.Run("桌面收纳仅剪裁入格图标，区域重叠或缺少坐标时保留原生桌面", () =>
        {
            var selected = new DesktopIcon("A", "a.txt", Bounds: new(0, 0, 90, 90));
            var loose = new DesktopIcon("B", "b.txt", Bounds: new(90, 0, 180, 90));
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "A.TXT" };
            Equal(selected.Bounds!.Value, DesktopIconOrganization.PlanMask([selected, loose], targets)!.Single());
            True(DesktopIconOrganization.PlanMask([selected, loose with { Bounds = new(89, 0, 180, 90) }], targets) == null);
            True(DesktopIconOrganization.PlanMask([selected, loose with { Bounds = null }], targets) == null);
        });
        checks.Run("桌面图标拖入、换格及释放始终保留原始文件", () =>
        {
            var sandbox = Directory.CreateTempSubdirectory("qbox-icon-organization-").FullName;
            try
            {
                var path = Path.Combine(sandbox, "document.txt");
                File.WriteAllText(path, "only synthetic data");
                var icon = new DesktopIcon(Path.GetFileName(path), path);
                var first = Guid.NewGuid();
                var second = Guid.NewGuid();
                var assignments = DesktopIconOrganization.Assign([], icon.Target, first);
                Equal(new DesktopIconAssignment(path, first), assignments.Single());
                assignments = DesktopIconOrganization.Assign(assignments, path.ToUpperInvariant(), second);
                Equal(second, assignments.Single().BoxId);
                assignments = DesktopIconOrganization.Assign(assignments, path, null);
                Equal(0, assignments.Length);
                Equal("only synthetic data", File.ReadAllText(path));
                Equal(1, Directory.EnumerateFileSystemEntries(sandbox).Count());
            }
            finally { Directory.Delete(sandbox, recursive: true); }
        });
        checks.Run("恢复普通桌面再一键整理时保留手动格子和入格记录", () =>
        {
            var empty = DesktopOrganization.Empty;
            Equal(empty, empty.SetIconLayoutActive(true));
            var project = new DesktopBox(Guid.NewGuid(), "Project", null, null, null, Left: 430, Top: 64);
            var tools = new DesktopBox(Guid.NewGuid(), "快捷", null, null, null, Left: 430, Top: 336);
            var state = empty with { IconLayout = [project, tools],
                IconAssignments = [new("project.txt", project.Id), new("tool.txt", tools.Id)] };
            var organized = state.SetIconLayoutActive(true);
            var restored = organized.SetIconLayoutActive(false).SetIconLayoutActive(false);
            True(organized.IconOrganizationEnabled && !restored.IconOrganizationEnabled);
            var saved = System.Text.Json.JsonSerializer.Serialize(restored);
            var reopened = System.Text.Json.JsonSerializer.Deserialize<DesktopOrganization>(saved)!.SetIconLayoutActive(true);
            True(reopened.IconOrganizationEnabled && reopened.IconLayout!.SequenceEqual([project, tools]));
            True(reopened.IconAssignments!.SequenceEqual(organized.IconAssignments!));
            var masks = DesktopIconOrganization.PlanMask([
                new("project", "project.txt", Bounds: new(0, 0, 80, 80)),
                new("tool", "tool.txt", Bounds: new(80, 0, 160, 80)),
                new("散放", "loose.txt", Bounds: new(160, 0, 240, 80))],
                reopened.IconAssignments!.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase));
            True(masks!.SequenceEqual([new(0, 0, 80, 80), new(80, 0, 160, 80)]));
        });
        checks.Run("桌面项目组按实际入口去重，保留不同启动参数", () =>
        {
            var group = new DesktopGroup(Guid.NewGuid(), "调试", []);
            group = group.Add(new("串口", @"C:\Tools\serial.exe", "--one"));
            group = group.Add(new("别名", @"c:\tools\SERIAL.exe", "--one"));
            Equal(1, group.Items.Length);
            group = group.Add(new("备用", @"C:\Tools\serial.exe", "--two"));
            Equal(2, group.Items.Length);
        });
        checks.Run("桌面格子单独保存排序并兼容旧配置", () =>
        {
            var oldBox = System.Text.Json.JsonSerializer.Deserialize<DesktopBox>("""
                {"Name":"旧格子","ListView":false,"Left":82,"Top":31}
                """)!;
            Equal(false, oldBox.ListView);
            Equal(DesktopBoxSort.DesktopOrder, oldBox.Sort);
            Equal(DesktopBoxSurface.Translucent, oldBox.Surface);
            var box = oldBox with { Sort = DesktopBoxSort.NameAscending, Surface = DesktopBoxSurface.Darker };
            Equal(box, System.Text.Json.JsonSerializer.Deserialize<DesktopBox>(System.Text.Json.JsonSerializer.Serialize(box))!);
            DesktopIcon[] icons = [new("报表10", "report10.txt"), new("报表2", "report2.txt"),
                new("目录", "folder", IsDirectory: true), new("回收站", "::{sample}", IsShellItem: true)];
            True(DesktopIconOrganization.OrderItems(icons, oldBox.Sort).SequenceEqual(icons));
            True(DesktopIconOrganization.OrderItems(icons[..2], box.Sort).SequenceEqual(icons[..2].Reverse()));
            True(DesktopIconOrganization.OrderItems(icons[..2], DesktopBoxSort.NameDescending).SequenceEqual(icons[..2]));
            True(DesktopIconOrganization.OrderItems(icons, DesktopBoxSort.Type).SequenceEqual([icons[3], icons[2], icons[1], icons[0]]));
        });
        checks.Run("桌面归档文件名规则优先于扩展名，同批文件名避免冲突", () =>
        {
            var sample = Path.GetFullPath(Path.Combine("desktop", "Capture.LOG"));
            var destinations = DesktopArchivePlanner.Categories.ToDictionary(category => category,
                category => Path.GetFullPath(Path.Combine("archive", category)));
            var expected = Path.Combine(destinations[DesktopArchivePlanner.Documents], "Capture (2).LOG");
            var plan = DesktopArchivePlanner.Plan([new(sample, new("fixture", 0, 1))], destinations,
                path => path.EndsWith("Capture.LOG", StringComparison.Ordinal),
                [new("capture.*", DesktopArchivePlanner.Documents), new("*.log", DesktopArchivePlanner.Other)]);
            Equal(expected, plan.Single().Destination);
            True(plan.Single().Selected);
        });

        if (!OperatingSystem.IsWindows()) return;
        checks.Run("隔离桌面归档预览无写入，同盘改名、冲突和撤销", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var sandbox = Directory.CreateTempSubdirectory("qbox-archive-check-").FullName;
            try
            {
                var desktop = Directory.CreateDirectory(Path.Combine(sandbox, "desktop")).FullName;
                var target = Directory.CreateDirectory(Path.Combine(sandbox, "target")).FullName;
                var state = Path.Combine(sandbox, "state");
                var sample = Path.Combine(desktop, "report.txt");
                var other = Path.Combine(desktop, "manual.bin");
                var shortcut = Path.Combine(desktop, "shortcut.lnk");
                var existing = Path.Combine(target, "report.txt");
                File.WriteAllText(sample, "sample");
                File.WriteAllText(other, "leave");
                File.WriteAllText(shortcut, "skip");
                File.WriteAllText(existing, "existing");
                var service = new DesktopArchiveService(desktop, state);
                var destinations = DesktopArchivePlanner.Categories.ToDictionary(category => category, _ => target);
                var preview = service.Preview(destinations);
                True(File.Exists(sample) && !Directory.Exists(state));
                Equal("report (2).txt", Path.GetFileName(preview.Single(item => item.Selected).Destination));
                True(preview.Single(item => item.Source.Path == shortcut).SkipReason != null);

                using var canceled = new CancellationTokenSource();
                canceled.Cancel();
                var stopped = service.Apply(preview, canceled.Token);
                Equal(ArchiveStatus.Skipped, stopped.Entries.Single().Status);
                True(File.Exists(sample));

                var result = service.Apply(preview, CancellationToken.None);
                var entry = result.Entries.Single();
                Equal(ArchiveStatus.Moved, entry.Status);
                True(!File.Exists(sample) && File.Exists(other));
                Equal("existing", File.ReadAllText(existing));
                Equal("sample", File.ReadAllText(entry.Destination));

                File.WriteAllText(sample, "new");
                var conflict = service.Undo(result.Id, CancellationToken.None);
                Equal(ArchiveStatus.Moved, conflict.Entries.Single().Status);
                Equal("new", File.ReadAllText(sample));
                File.Move(sample, Path.Combine(sandbox, "new-report.txt"));
                var restored = service.Undo(result.Id, CancellationToken.None).Entries.Single();
                if (restored.Status != ArchiveStatus.Restored) throw new IOException(restored.Detail ?? "撤销未完成");
                Equal("sample", File.ReadAllText(sample));
                True(!File.Exists(entry.Destination));

                var stale = service.Preview(destinations);
                File.WriteAllText(sample, "changed length");
                var skipped = service.Apply(stale, CancellationToken.None);
                True(skipped.Entries.Single().Status != ArchiveStatus.Moved);
                Equal("changed length", File.ReadAllText(sample));

                var empty = Path.Combine(desktop, "empty.txt");
                File.WriteAllBytes(empty, []);
                True(service.Preview(destinations).Single(item => item.Source.Path == empty).Selected);
                var fresh = service.Preview(destinations).Where(item => item.Source.Path == sample).ToArray();
                File.WriteAllText(fresh.Single().Destination!, "new target");
                var occupied = service.Apply(fresh, CancellationToken.None);
                Equal(ArchiveStatus.Skipped, occupied.Entries.Single().Status);
                Equal("new target", File.ReadAllText(fresh.Single().Destination!));
            }
            finally { Directory.Delete(sandbox, recursive: true); }
        });
        if (Environment.GetEnvironmentVariable("QBOX_ARCHIVE_SECOND_TEST_ROOT") is not { Length: > 0 } work) return;
        checks.Run("隔离跨盘归档、跨盘撤销和发布后中断保护", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var sandbox = Directory.CreateTempSubdirectory("qbox-archive-cross-").FullName;
            var target = Directory.CreateDirectory(Path.Combine(work, "qbox-archive-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var desktop = Directory.CreateDirectory(Path.Combine(sandbox, "desktop")).FullName;
                var sample = Path.Combine(desktop, "cross.txt");
                File.WriteAllText(sample, "测试文本");
                True(QBox.Windows.Ntfs.NativeFileIdentity.Read(desktop).VolumeSerial != QBox.Windows.Ntfs.NativeFileIdentity.Read(target).VolumeSerial);
                var service = new DesktopArchiveService(desktop, Path.Combine(sandbox, "state"));
                var destinations = DesktopArchivePlanner.Categories.ToDictionary(category => category, _ => target);
                var result = service.Apply(service.Preview(destinations), CancellationToken.None);
                var entry = result.Entries.Single();
                if (entry.Status != ArchiveStatus.Moved) throw new IOException(entry.Detail);
                True(!File.Exists(sample));
                Equal("测试文本", File.ReadAllText(entry.Destination));
                Equal(ArchiveStatus.Restored, service.Undo(result.Id, CancellationToken.None).Entries.Single().Status);
                Equal("测试文本", File.ReadAllText(sample));
                True(!File.Exists(entry.Destination));

                var files = new DesktopArchiveFileSystem();
                try
                {
                    files.Move(sample, files.Inspect(sample).Identity!, entry.Destination, progress =>
                    {
                        if (progress.Published) throw new OperationCanceledException();
                    }, CancellationToken.None);
                    throw new InvalidOperationException("预期在发布后中断");
                }
                catch (OperationCanceledException) { }
                Equal("测试文本", File.ReadAllText(sample));
                Equal("测试文本", File.ReadAllText(entry.Destination));
            }
            finally
            {
                Directory.Delete(sandbox, recursive: true);
                Directory.Delete(target, recursive: true);
            }
        });
    }
}
