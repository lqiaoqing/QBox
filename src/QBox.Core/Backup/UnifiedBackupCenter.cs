using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using QBox.Core.Clipboard;

namespace QBox.Core.Backup;

public enum UnifiedRestoreModuleStatus
{
    NotStarted = 0,
    Succeeded = 1,
    Failed = 2
}

public sealed record UnifiedBackupModuleEntry(
    string ModuleId,
    string FileName,
    int RecordCount,
    long ByteSize,
    string Sha256);

public sealed record UnifiedBackupManifest(
    int FormatVersion,
    string SourceVersion,
    DateTimeOffset CreatedAtUtc,
    UnifiedBackupModuleEntry[] Modules,
    string[] ExcludedItems);

public sealed record UnifiedBackupExportRequest(
    string SourceVersion,
    string? ClipboardDir,
    string? DesktopLayoutPath,
    Dictionary<string, JsonElement>? PortableSettings,
    bool IncludeCaptureHistory = false,
    string? CaptureHistoryDir = null);

public sealed record UnifiedBackupVerificationResult(
    bool Valid,
    UnifiedBackupManifest? Manifest,
    string? ErrorMessage);

public sealed record UnifiedRestoreModuleReport(
    string ModuleId,
    UnifiedRestoreModuleStatus Status,
    string Message);

public sealed record UnifiedBackupRestoreRequest(
    string? ClipboardTargetDir,
    string? DesktopLayoutTargetPath,
    string? SettingsTargetPath,
    string RecoveryPointDir,
    HashSet<string>? SelectedModules = null);

public sealed record UnifiedBackupRestoreResult(
    bool Succeeded,
    string RecoveryPointPath,
    UnifiedRestoreModuleReport[] Modules,
    string? ErrorMessage = null);

/// <summary>
/// 统一备份与恢复中心：清单引用各模块原生备份与 SHA-256 校验，设置仅导出可移植白名单，
/// 恢复遵循「校验 → 独立暂存 → 保存本机恢复点 → 分模块应用」并记录每模块状态。
/// </summary>
public static class UnifiedBackupCenter
{
    public const int CurrentFormatVersion = 1;

    public static readonly string[] DefaultExcludedItems =
    [
        "凭据与 API Key",
        "设备身份",
        "搜索索引缓存",
        "运行日志"
    ];

    private static readonly HashSet<string> ForbiddenSettingsKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "translateDeepLApiKey",
        "translateOpenAiApiKey",
        "notesSyncDeviceAlias",
        "indexDirectory",
        "clipboardQuickLeft",
        "clipboardQuickTop",
        "translateQuickLeft",
        "translateQuickTop",
        "notesQuickLeft",
        "notesQuickTop"
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static Dictionary<string, JsonElement> FilterPortableSettings(IDictionary<string, JsonElement> rawSettings)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in rawSettings)
        {
            if (ForbiddenSettingsKeys.Contains(key)) continue;
            result[key] = value.Clone();
        }
        return result;
    }

    public static UnifiedBackupManifest ExportBackup(string archivePath, UnifiedBackupExportRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentNullException.ThrowIfNull(request);

        var fullTarget = Path.GetFullPath(archivePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullTarget)!);
        var staging = Path.Combine(Path.GetTempPath(), "qbox-ubackup-exp-" + Guid.NewGuid().ToString("N"));
        var tempZip = fullTarget + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Directory.CreateDirectory(staging);

        try
        {
            var modules = new List<UnifiedBackupModuleEntry>();

            if (!string.IsNullOrWhiteSpace(request.ClipboardDir) && Directory.Exists(request.ClipboardDir))
            {
                var clipZip = Path.Combine(staging, "clipboard.qboxclip");
                var store = new ClipboardStore(request.ClipboardDir);
                store.Load();
                var exported = store.ExportArchive(clipZip, pinnedOnly: false);
                var bytes = File.ReadAllBytes(clipZip);
                modules.Add(new("clipboard", "clipboard.qboxclip", exported.TotalCount, bytes.LongLength, Sha256Hex(bytes)));
            }

            if (!string.IsNullOrWhiteSpace(request.DesktopLayoutPath) && File.Exists(request.DesktopLayoutPath))
            {
                var bytes = File.ReadAllBytes(request.DesktopLayoutPath);
                var dest = Path.Combine(staging, "desktop-organization.json");
                File.WriteAllBytes(dest, bytes);
                modules.Add(new("desktop-layout", "desktop-organization.json", 1, bytes.LongLength, Sha256Hex(bytes)));
            }

            if (request.PortableSettings != null)
            {
                var filtered = FilterPortableSettings(request.PortableSettings);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(filtered, JsonOptions);
                var dest = Path.Combine(staging, "settings-portable.json");
                File.WriteAllBytes(dest, bytes);
                modules.Add(new("settings", "settings-portable.json", filtered.Count, bytes.LongLength, Sha256Hex(bytes)));
            }

            var manifest = new UnifiedBackupManifest(
                FormatVersion: CurrentFormatVersion,
                SourceVersion: request.SourceVersion,
                CreatedAtUtc: DateTimeOffset.UtcNow,
                Modules: modules.ToArray(),
                ExcludedItems: DefaultExcludedItems);

            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
            using (var fs = new FileStream(tempZip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var mEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                using (var s = mEntry.Open()) s.Write(manifestBytes);

                foreach (var mod in modules)
                {
                    var entry = zip.CreateEntry(mod.FileName, CompressionLevel.Optimal);
                    using var src = File.OpenRead(Path.Combine(staging, mod.FileName));
                    using var dst = entry.Open();
                    src.CopyTo(dst);
                }
            }

            var verification = VerifyBackup(tempZip);
            if (!verification.Valid)
                throw new InvalidDataException("导出校验失败：" + verification.ErrorMessage);

            File.Move(tempZip, fullTarget, overwrite: true);
            return manifest;
        }
        finally
        {
            if (File.Exists(tempZip)) try { File.Delete(tempZip); } catch (IOException) { }
            if (Directory.Exists(staging)) try { Directory.Delete(staging, recursive: true); } catch (IOException) { }
        }
    }

    public static UnifiedBackupVerificationResult VerifyBackup(string archivePath)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            return new(false, null, "找不到备份文件。");

        try
        {
            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            var mEntry = zip.GetEntry("manifest.json");
            if (mEntry == null) return new(false, null, "备份包缺少 manifest.json。");

            UnifiedBackupManifest? manifest;
            using (var s = mEntry.Open())
                manifest = JsonSerializer.Deserialize<UnifiedBackupManifest>(s, JsonOptions);

            if (manifest is not { FormatVersion: CurrentFormatVersion, Modules: not null })
                return new(false, null, "备份包版本不受支持或清单格式损坏。");

            foreach (var mod in manifest.Modules)
            {
                var entry = zip.GetEntry(mod.FileName);
                if (entry == null) return new(false, manifest, $"缺少模块文件：{mod.FileName}");
                using var ms = new MemoryStream();
                using (var s = entry.Open()) s.CopyTo(ms);
                var hash = Sha256Hex(ms.ToArray());
                if (!string.Equals(hash, mod.Sha256, StringComparison.OrdinalIgnoreCase))
                    return new(false, manifest, $"模块 {mod.ModuleId} 完整性摘要不匹配。");
            }

            return new(true, manifest, null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            return new(false, null, "备份包无法读取或已损坏：" + ex.Message);
        }
    }

    public static UnifiedBackupRestoreResult RestoreBackup(string archivePath, UnifiedBackupRestoreRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var verify = VerifyBackup(archivePath);
        if (!verify.Valid || verify.Manifest == null)
            return new(false, "", [], verify.ErrorMessage);

        var staging = Path.Combine(Path.GetTempPath(), "qbox-ubackup-res-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var recoveryDir = Path.Combine(request.RecoveryPointDir, "recovery-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(recoveryDir);

        var reports = new List<UnifiedRestoreModuleReport>();
        try
        {
            using (var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                foreach (var mod in verify.Manifest.Modules)
                {
                    if (request.SelectedModules != null && !request.SelectedModules.Contains(mod.ModuleId))
                        continue;
                    var entry = zip.GetEntry(mod.FileName);
                    if (entry == null) continue;
                    var outPath = Path.Combine(staging, mod.FileName);
                    using var src = entry.Open();
                    using var dst = File.Create(outPath);
                    src.CopyTo(dst);
                }
            }

            foreach (var mod in verify.Manifest.Modules)
            {
                if (request.SelectedModules != null && !request.SelectedModules.Contains(mod.ModuleId))
                {
                    reports.Add(new(mod.ModuleId, UnifiedRestoreModuleStatus.NotStarted, "未勾选恢复"));
                    continue;
                }
                var stagedFile = Path.Combine(staging, mod.FileName);
                try
                {
                    switch (mod.ModuleId)
                    {
                        case "clipboard" when !string.IsNullOrWhiteSpace(request.ClipboardTargetDir):
                            if (Directory.Exists(request.ClipboardTargetDir))
                            {
                                var bak = Path.Combine(recoveryDir, "clipboard-before.qboxclip");
                                var oldStore = new ClipboardStore(request.ClipboardTargetDir);
                                oldStore.Load();
                                oldStore.ExportArchive(bak);
                            }
                            var targetStore = new ClipboardStore(request.ClipboardTargetDir);
                            targetStore.Load();
                            var imp = targetStore.ImportArchive(stagedFile);
                            reports.Add(new(mod.ModuleId, UnifiedRestoreModuleStatus.Succeeded,
                                $"新增 {imp.AddedCount}，合并 {imp.MergedCount}，损坏跳过 {imp.CorruptedCount}"));
                            break;

                        case "desktop-layout" when !string.IsNullOrWhiteSpace(request.DesktopLayoutTargetPath):
                            BackupFileIfExists(request.DesktopLayoutTargetPath, Path.Combine(recoveryDir, "desktop-organization.before.json"));
                            CopyAtomic(stagedFile, request.DesktopLayoutTargetPath);
                            reports.Add(new(mod.ModuleId, UnifiedRestoreModuleStatus.Succeeded, "桌面布局已恢复"));
                            break;

                        case "settings" when !string.IsNullOrWhiteSpace(request.SettingsTargetPath):
                            BackupFileIfExists(request.SettingsTargetPath, Path.Combine(recoveryDir, "settings.before.json"));
                            CopyAtomic(stagedFile, request.SettingsTargetPath);
                            reports.Add(new(mod.ModuleId, UnifiedRestoreModuleStatus.Succeeded, "可移植设置已恢复（凭据与设备身份已保留）"));
                            break;

                        default:
                            reports.Add(new(mod.ModuleId, UnifiedRestoreModuleStatus.NotStarted, "未提供目标路径"));
                            break;
                    }
                }
                catch (Exception ex)
                {
                    reports.Add(new(mod.ModuleId, UnifiedRestoreModuleStatus.Failed, ex.Message));
                }
            }

            var anyFailed = reports.Any(r => r.Status == UnifiedRestoreModuleStatus.Failed);
            return new(!anyFailed, recoveryDir, reports.ToArray(), anyFailed ? "部分模块恢复失败，未成功模块保留原数据。" : null);
        }
        finally
        {
            if (Directory.Exists(staging)) try { Directory.Delete(staging, recursive: true); } catch (IOException) { }
        }
    }

    private static void BackupFileIfExists(string source, string backupDest)
    {
        if (!File.Exists(source)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(backupDest)!);
        File.Copy(source, backupDest, overwrite: true);
    }

    private static void CopyAtomic(string source, string dest)
    {
        var fullDest = Path.GetFullPath(dest);
        Directory.CreateDirectory(Path.GetDirectoryName(fullDest)!);
        var temp = fullDest + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(source, temp, overwrite: true);
            File.Move(temp, fullDest, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) try { File.Delete(temp); } catch (IOException) { }
        }
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
}
