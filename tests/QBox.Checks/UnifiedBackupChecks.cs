using System.IO.Compression;
using System.Text.Json;
using QBox.Core.Backup;
using QBox.Core.Clipboard;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class UnifiedBackupChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("统一备份支持清单校验、白名单排除凭据、空库恢复与篡改拦截", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-ubackup-check-" + Guid.NewGuid().ToString("N"));
            var srcClip = Path.Combine(root, "src-clip");
            var dstClip = Path.Combine(root, "dst-clip");
            var recovery = Path.Combine(root, "recovery");
            var layoutPath = Path.Combine(root, "desktop-organization.json");
            var archive = Path.Combine(root, "backup.qboxbak");
            var tampered = Path.Combine(root, "tampered.qboxbak");
            Directory.CreateDirectory(root);
            try
            {
                var store = new ClipboardStore(srcClip);
                store.Add(new(ClipboardEntryKind.Text, Text: "重要剪贴板片段"));
                store.Save();
                File.WriteAllText(layoutPath, "{\"enabled\":true,\"fences\":[]}");

                var rawSettings = new Dictionary<string, JsonElement>
                {
                    ["appearance"] = JsonSerializer.SerializeToElement("dark"),
                    ["translateDeepLApiKey"] = JsonSerializer.SerializeToElement("SECRET-KEY-123"),
                    ["notesSyncDeviceAlias"] = JsonSerializer.SerializeToElement("设备A")
                };

                var manifest = UnifiedBackupCenter.ExportBackup(archive, new(
                    SourceVersion: "2.5.0",
                    ClipboardDir: srcClip,
                    DesktopLayoutPath: layoutPath,
                    PortableSettings: rawSettings));
                Equal(3, manifest.Modules.Length);
                True(manifest.ExcludedItems.Contains("凭据与 API Key"));

                var verify = UnifiedBackupCenter.VerifyBackup(archive);
                True(verify.Valid);

                // 恢复至空目标目录并核对凭据未被导出
                var settingsTarget = Path.Combine(root, "restored-settings.json");
                var layoutTarget = Path.Combine(root, "restored-layout.json");
                var restore = UnifiedBackupCenter.RestoreBackup(archive, new(
                    ClipboardTargetDir: dstClip,
                    DesktopLayoutTargetPath: layoutTarget,
                    SettingsTargetPath: settingsTarget,
                    RecoveryPointDir: recovery));
                True(restore.Succeeded);
                var restoredSettings = File.ReadAllText(settingsTarget);
                True(restoredSettings.Contains("dark", StringComparison.Ordinal));
                True(!restoredSettings.Contains("SECRET-KEY-123", StringComparison.Ordinal));
                True(!restoredSettings.Contains("notesSyncDeviceAlias", StringComparison.Ordinal));

                var reopenedClip = new ClipboardStore(dstClip);
                reopenedClip.Load();
                Equal(1, reopenedClip.Count);

                // 篡改备份包内模块应被校验拒绝
                File.Copy(archive, tampered);
                using (var fs = new FileStream(tampered, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Update))
                {
                    zip.GetEntry("desktop-organization.json")?.Delete();
                    var fake = zip.CreateEntry("desktop-organization.json");
                    using var sw = new StreamWriter(fake.Open());
                    sw.Write("{\"tampered\":true}");
                }
                True(!UnifiedBackupCenter.VerifyBackup(tampered).Valid);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });
    }
}
