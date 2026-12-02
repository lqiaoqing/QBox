using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using QBox.Core.Organization;
using QBox.Windows;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class DesktopStorageChecks
{
    public static void Run(CheckSuite checks) =>
        checks.Run("桌面收纳用独立样本验证分类、快捷方式、解散恢复和中断重建", () =>
        {
            if (OperatingSystem.IsWindows()) CheckStorage();
        });

    [SupportedOSPlatform("windows")]
    private static void CheckStorage()
    {
        var fixture = Directory.CreateTempSubdirectory("qbox-storage-check-").FullName;
        try
        {
            var desktop = Directory.CreateDirectory(Path.Combine(fixture, "isolated desktop")).FullName;
            var target = Path.Combine(fixture, "isolated storage");
            var state = Path.Combine(fixture, "isolated state");
            var folder = Directory.CreateDirectory(Path.Combine(desktop, "project.dir")).FullName;
            File.WriteAllText(Path.Combine(folder, "inside.txt"), "inside");
            var report = Path.Combine(desktop, "report.txt");
            File.WriteAllText(report, "synthetic");
            var note = Path.Combine(fixture, "target note.txt");
            File.WriteAllText(note, "shortcut target");
            var shortcut = Path.Combine(desktop, "note.lnk");
            CreateShortcut(shortcut, note);
            var relative = Path.Combine(desktop, "relative.lnk");
            CreateShortcut(relative, Path.Combine(folder, "inside.txt"));
            var bad = Path.Combine(desktop, "missing.lnk");
            File.WriteAllText(bad, "not a shortcut");
            var other = Path.Combine(desktop, "manual.abc");
            File.WriteAllText(other, "not selected");
            var service = new DesktopArchiveService(desktop, state);

            var preview = service.PreviewStorage(target, null, CancellationToken.None);
            True(!Directory.Exists(target) && !Directory.Exists(state));
            Equal(6, preview.Length);
            True(preview.Single(item => item.Source.Path == shortcut).Selected);
            True(preview.Single(item => item.Source.Path == bad).SkipReason != null);
            True(preview.Single(item => item.Source.Path == relative).SkipReason != null);
            True(!preview.Single(item => item.Source.Path == folder).Selected);
            True(!preview.Single(item => item.Source.Path == other).Selected);
            var batch = service.ApplyStorage(target, preview.Select(item => item.Source.Path == folder ? item with { Selected = true } : item).ToArray(),
                CancellationToken.None);
            foreach (var entry in batch.Entries)
                if (entry.Status != ArchiveStatus.Moved) throw new IOException(entry.Source.Path + " " + entry.Detail);
            Equal(3, batch.Entries.Length);
            True(!Directory.Exists(folder) && !File.Exists(report) && !File.Exists(shortcut));
            var movedShortcut = batch.Entries.Single(item => item.Source.Kind == ArchiveItemKind.Shortcut);
            True(string.Equals(note, ReadShortcutTarget(movedShortcut.Destination), StringComparison.OrdinalIgnoreCase));
            Equal("inside", File.ReadAllText(Path.Combine(batch.Entries.Single(item => item.Source.Kind == ArchiveItemKind.Directory).Destination, "inside.txt")));
            Equal(3, service.StorageFolders().Length);

            // 模拟移动已完成、最后状态尚未写入时退出，重启只观察样本两端。
            var journal = Directory.EnumerateFiles(Path.Combine(state, "archive"), "*.json").Single();
            var interrupted = batch with { Entries = batch.Entries.Select(entry => entry with { Status = ArchiveStatus.Pending }).ToArray() };
            File.WriteAllText(journal, JsonSerializer.Serialize(interrupted, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            var reopened = new DesktopArchiveService(desktop, state);
            reopened.RecoverStorage();
            True(reopened.History().Single().Entries.All(entry => entry.Status == ArchiveStatus.Moved));

            var docs = reopened.StorageFolders().Single(item => item.Category == DesktopArchivePlanner.Documents).Path;
            var kept = Path.Combine(docs, "manually-added.txt");
            File.WriteAllText(kept, "retain");
            var second = Path.Combine(desktop, "second.txt");
            File.WriteAllText(second, "second batch");
            var subset = reopened.PreviewStorage(target, null, CancellationToken.None, [second, note], DesktopArchivePlanner.Documents);
            Equal(1, subset.Length);
            var again = reopened.ApplyStorage(target, subset, CancellationToken.None);
            Equal(ArchiveStatus.Moved, again.Entries.Single().Status);
            Equal(3, reopened.StorageFolders().Length);
            var restore = reopened.PreviewStorageRestore(null, CancellationToken.None);
            Equal(4, restore.Length);
            File.WriteAllText(report, "do not overwrite");
            var restored = reopened.RestoreStorage(restore, CancellationToken.None);
            Equal(3, restored.Count(entry => entry.Status == ArchiveStatus.Restored));
            Equal("do not overwrite", File.ReadAllText(report));
            True(Directory.Exists(folder) && File.Exists(shortcut) && File.Exists(second));
            Equal(1, reopened.StorageFolders().Length);
            Equal("retain", File.ReadAllText(kept));
        }
        finally { Directory.Delete(fixture, recursive: true); }
    }

    [SupportedOSPlatform("windows")]
    private static void CreateShortcut(string path, string target) => WithShortcut(path, shortcut =>
    {
        shortcut.TargetPath = target;
        shortcut.WorkingDirectory = Path.GetDirectoryName(target);
        shortcut.Save();
        return "";
    });

    [SupportedOSPlatform("windows")]
    private static string ReadShortcutTarget(string path) => WithShortcut(path, shortcut => (string)shortcut.TargetPath);

    [SupportedOSPlatform("windows")]
    private static string WithShortcut(string path, Func<dynamic, string> operation)
    {
        string result = "";
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                try
                {
                    dynamic link = shell.CreateShortcut(path);
                    try { result = operation(link); }
                    finally { Marshal.FinalReleaseComObject((object)link); }
                }
                finally { Marshal.FinalReleaseComObject((object)shell); }
            }
            catch (Exception caught) { error = caught; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw new IOException("无法创建或读取测试快捷方式", error);
        return result;
    }
}
