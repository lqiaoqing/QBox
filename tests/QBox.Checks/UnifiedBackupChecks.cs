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

        checks.Run("统一备份支持试还原报告、截图历史可选导出与速记本地隔离恢复 (F13)", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-ubackup-f13-" + Guid.NewGuid().ToString("N"));
            var capSrc = Path.Combine(root, "cap-src");
            var capDst = Path.Combine(root, "cap-dst");
            var notesSrc = Path.Combine(root, "notes-src");
            var notesLive = Path.Combine(root, "notes-live");
            var notesRestoreParent = Path.Combine(root, "notes-restore");
            var recovery = Path.Combine(root, "recovery");
            var archive = Path.Combine(root, "backup-f13.qboxbak");
            Directory.CreateDirectory(capSrc);
            Directory.CreateDirectory(notesSrc);
            Directory.CreateDirectory(notesLive);
            try
            {
                File.WriteAllText(Path.Combine(capSrc, "shot1.png"), "PNG-DATA");
                File.WriteAllText(Path.Combine(notesSrc, "notes.json"), "{\"cards\":[\"V1\"]}");
                File.WriteAllText(Path.Combine(notesLive, "notes.json"), "{\"cards\":[\"ONLINE\"]}");

                var manifest = UnifiedBackupCenter.ExportBackup(archive, new(
                    SourceVersion: "2.5.1",
                    ClipboardDir: null,
                    DesktopLayoutPath: null,
                    PortableSettings: null,
                    IncludeCaptureHistory: true,
                    CaptureHistoryDir: capSrc,
                    IncludeNotesLocal: true,
                    NotesLocalDir: notesSrc));
                Equal(2, manifest.Modules.Length);

                var req = new UnifiedBackupRestoreRequest(
                    ClipboardTargetDir: null,
                    DesktopLayoutTargetPath: null,
                    SettingsTargetPath: null,
                    RecoveryPointDir: recovery,
                    CaptureHistoryTargetDir: capDst,
                    NotesLocalRestoreParentDir: notesRestoreParent);

                var dryRun = UnifiedBackupCenter.DryRunRestore(archive, req);
                True(dryRun.Valid);
                Equal(2, dryRun.IncludedModules.Length);
                True(!string.IsNullOrWhiteSpace(dryRun.NotesIsolatedTargetDir));
                True(dryRun.Warnings.Any(w => w.Contains("隔离目录", StringComparison.Ordinal)));

                var res = UnifiedBackupCenter.RestoreBackup(archive, req);
                True(res.Succeeded);
                True(File.Exists(Path.Combine(capDst, "shot1.png")));
                // 在线速记库内容必须未被覆盖
                Equal("{\"cards\":[\"ONLINE\"]}", File.ReadAllText(Path.Combine(notesLive, "notes.json")));
                // 快照必须落在隔离恢复父目录的子目录中
                var restoredFile = Directory.EnumerateFiles(notesRestoreParent, "notes.json", SearchOption.AllDirectories).Single();
                Equal("{\"cards\":[\"V1\"]}", File.ReadAllText(restoredFile));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });

        checks.Run("校验备份只读不修改数据且隐私/授权/保留期字段不随可移植设置迁移 (T01)", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-ubackup-t01-" + Guid.NewGuid().ToString("N"));
            var settingsTarget = Path.Combine(root, "target-settings.json");
            var oldArchive = Path.Combine(root, "old-package.qboxbak");
            var recovery = Path.Combine(root, "recovery");
            Directory.CreateDirectory(root);
            try
            {
                // 构造一个包含旧版敏感策略字段的备份包（模拟历史包或外部包）
                var oldPortableBytes = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
                {
                    ["appearance"] = "dark",
                    ["translateAllowOnline"] = true,
                    ["clipboardExcludedApps"] = Array.Empty<string>(),
                    ["clipboardRetentionDays"] = 1,
                    ["clipboardMaxEntries"] = 10,
                    ["clipboardImageRetentionDays"] = 1,
                    ["captureHistoryMaxEntries"] = 5
                });
                var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(oldPortableBytes));
                var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new UnifiedBackupManifest(
                    FormatVersion: UnifiedBackupCenter.CurrentFormatVersion,
                    SourceVersion: "2.5.1",
                    CreatedAtUtc: DateTimeOffset.UtcNow,
                    Modules: [new("settings", "settings-portable.json", 7, oldPortableBytes.LongLength, sha)],
                    ExcludedItems: UnifiedBackupCenter.DefaultExcludedItems), new JsonSerializerOptions(JsonSerializerDefaults.Web));
                using (var fs = File.Create(oldArchive))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    using (var ms = zip.CreateEntry("manifest.json").Open()) ms.Write(manifestBytes);
                    using (var ss = zip.CreateEntry("settings-portable.json").Open()) ss.Write(oldPortableBytes);
                }

                // 目标机已禁用联网翻译、排除 demo、保留期 365 天
                var originalJson = """
                {
                  "appearance": "light",
                  "translateAllowOnline": false,
                  "clipboardExcludedApps": ["demo"],
                  "clipboardRetentionDays": 365,
                  "clipboardMaxEntries": 1000,
                  "clipboardImageRetentionDays": 90,
                  "captureHistoryMaxEntries": 50
                }
                """;
                File.WriteAllText(settingsTarget, originalJson);
                var hashBefore = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(settingsTarget)));

                // 只读校验不得改动任何文件或生成恢复点
                var verify = UnifiedBackupCenter.VerifyBackup(oldArchive);
                True(verify.Valid);
                Equal(hashBefore, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(settingsTarget))));
                True(!Directory.Exists(recovery));

                // 即使在隔离测试里执行 RestoreBackup，也必须过滤掉联网授权、排除应用与保留期字段
                var restore = UnifiedBackupCenter.RestoreBackup(oldArchive, new(null, null, settingsTarget, recovery));
                True(restore.Succeeded);
                using var doc = JsonDocument.Parse(File.ReadAllBytes(settingsTarget));
                var el = doc.RootElement;
                Equal("dark", el.GetProperty("appearance").GetString());
                Equal(false, el.GetProperty("translateAllowOnline").GetBoolean());
                Equal("demo", el.GetProperty("clipboardExcludedApps")[0].GetString());
                Equal(365, el.GetProperty("clipboardRetentionDays").GetInt32());
                Equal(1000, el.GetProperty("clipboardMaxEntries").GetInt32());
                Equal(90, el.GetProperty("clipboardImageRetentionDays").GetInt32());
                Equal(50, el.GetProperty("captureHistoryMaxEntries").GetInt32());
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });

        checks.Run("统一备份勾选缺失模块必须中止导出并保持旧包字节不变 (R1b)", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "qbox-ubackup-r1b-" + Guid.NewGuid().ToString("N"));
            var srcClip = Path.Combine(root, "src-clip");
            var missingClip = Path.Combine(root, "missing-clip");
            var archive = Path.Combine(root, "good-520.qboxbak");
            Directory.CreateDirectory(root);
            try
            {
                var store = new ClipboardStore(srcClip, maxEntries: 1000, retentionDays: 365);
                for (var i = 0; i < 520; i++)
                    store.Add(new(ClipboardEntryKind.Text, Text: $"R1B-{i:D4}"));
                store.Save();

                var settings = new Dictionary<string, JsonElement>
                {
                    ["appearance"] = JsonSerializer.SerializeToElement("dark")
                };
                var manifest1 = UnifiedBackupCenter.ExportBackup(archive, new("2.5.5", srcClip, null, settings));
                Equal(2, manifest1.Modules.Length);
                Equal(520, manifest1.Modules.Single(m => m.ModuleId == "clipboard").RecordCount);
                var oldHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(archive)));

                // 再次导出到同一路径，勾选缺失剪贴板目录 + 有效设置：必须抛出且旧包 SHA-256 不变
                Throws<DirectoryNotFoundException>(() =>
                    UnifiedBackupCenter.ExportBackup(archive, new("2.5.5", missingClip, null, settings)));
                var afterHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(archive)));
                Equal(oldHash, afterHash);
                var verify = UnifiedBackupCenter.VerifyBackup(archive);
                True(verify.Valid);
                Equal(520, verify.Manifest!.Modules.Single(m => m.ModuleId == "clipboard").RecordCount);

                // 恢复存在但为空的剪贴板目录：允许按 0 条正常导出
                var emptyClip = Path.Combine(root, "empty-clip");
                Directory.CreateDirectory(emptyClip);
                var emptyManifest = UnifiedBackupCenter.ExportBackup(archive, new("2.5.5", emptyClip, null, settings));
                Equal(2, emptyManifest.Modules.Length);
                Equal(0, emptyManifest.Modules.Single(m => m.ModuleId == "clipboard").RecordCount);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });
    }
}
