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

        checks.Run("统一备份只读导出520条不修改源库，设置双向白名单合并且无执行项不报成功", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-ubackup-r2-" + Guid.NewGuid().ToString("N"));
            var srcClip = Path.Combine(root, "src-clip");
            var archive = Path.Combine(root, "backup-520.qboxbak");
            var recovery = Path.Combine(root, "recovery");
            var settingsTarget = Path.Combine(root, "target-settings.json");
            Directory.CreateDirectory(root);
            try
            {
                // F03/R2：以 1000 条、365 天策略写入 520 条唯一文本
                var store = new ClipboardStore(srcClip, maxEntries: 1000, retentionDays: 365);
                for (var i = 0; i < 520; i++)
                    store.Add(new(ClipboardEntryKind.Text, Text: $"ENTRY-{i:D4}"));
                store.Save();

                var indexPath = Path.Combine(srcClip, "index.json");
                var hashBefore = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(indexPath)));
                using (var docBefore = JsonDocument.Parse(File.ReadAllBytes(indexPath)))
                    Equal(520, docBefore.RootElement.GetProperty("entries").GetArrayLength());

                var rawSettings = new Dictionary<string, JsonElement>
                {
                    ["appearance"] = JsonSerializer.SerializeToElement("dark"),
                    ["notesDraft"] = JsonSerializer.SerializeToElement("私密草稿"),
                    ["notesStorageDirectory"] = JsonSerializer.SerializeToElement(@"D:\SecretNotes"),
                    ["notesSyncEnabled"] = JsonSerializer.SerializeToElement(true),
                    ["unknownCustomKey"] = JsonSerializer.SerializeToElement("should-not-export")
                };
                var manifest = UnifiedBackupCenter.ExportBackup(archive, new("2.5.1", srcClip, null, rawSettings));
                Equal(520, manifest.Modules.Single(m => m.ModuleId == "clipboard").RecordCount);

                // 源 index.json 字节摘要与条数必须完全不变
                var hashAfter = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(indexPath)));
                Equal(hashBefore, hashAfter);

                // F04/R2：无任何目标路径时不得报成功
                var noTarget = UnifiedBackupCenter.RestoreBackup(archive, new(null, null, null, recovery));
                True(!noTarget.Succeeded);

                // F04/R2：合并恢复保留目标机 API Key、索引目录、设备别名与未知键
                File.WriteAllText(settingsTarget, """
                {
                  "appearance": "light",
                  "translateDeepLApiKey": "LOCAL-KEY-999",
                  "indexDirectory": "D:\\LocalIndex",
                  "notesSyncDeviceAlias": "本机B",
                  "localUnknownField": "keep-me"
                }
                """);
                var merged = UnifiedBackupCenter.RestoreBackup(archive, new(null, null, settingsTarget, recovery));
                True(merged.Succeeded);
                using var mergedDoc = JsonDocument.Parse(File.ReadAllBytes(settingsTarget));
                var mRoot = mergedDoc.RootElement;
                Equal("dark", mRoot.GetProperty("appearance").GetString());
                Equal("LOCAL-KEY-999", mRoot.GetProperty("translateDeepLApiKey").GetString());
                Equal(@"D:\LocalIndex", mRoot.GetProperty("indexDirectory").GetString());
                Equal("本机B", mRoot.GetProperty("notesSyncDeviceAlias").GetString());
                Equal("keep-me", mRoot.GetProperty("localUnknownField").GetString());
                True(!mRoot.TryGetProperty("notesDraft", out _));
                True(!mRoot.TryGetProperty("notesStorageDirectory", out _));
                True(!mRoot.TryGetProperty("unknownCustomKey", out _));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });
    }
}
