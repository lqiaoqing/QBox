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
    string? CaptureHistoryDir = null,
    bool IncludeNotesLocal = false,
    string? NotesLocalDir = null);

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
    HashSet<string>? SelectedModules = null,
    string? CaptureHistoryTargetDir = null,
    string? NotesLocalRestoreParentDir = null);

public sealed record UnifiedBackupDryRunReport(
    bool Valid,
    string? ErrorMessage,
    string[] IncludedModules,
    string[] Warnings,
    string? NotesIsolatedTargetDir);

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
        "联网授权、排除应用与保留期策略",
        "设备身份",
        "搜索索引缓存",
        "运行日志"
    ];

    /// <summary>
    /// 双向严格白名单：仅允许可跨设备安全迁移的外观与交互偏好，导出与导入均强制过滤。
    /// </summary>
    private static readonly HashSet<string> AllowedPortableSettingsKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "appearance",
        "resultShortcuts",
        "useEnhancedOcrEngine",
        "translateGrabSelection",
        "translatePrimaryEngine",
        "translateCompareEngine",
        "translateCompareEnabled",
        "translateIdleMinutes",
        "translateOfflineBackend",
        "dialogJumpEnabled",
        "dialogJumpShowBar",
        "dialogJumpFileAction",
        "radialMenuEnabled",
        "radialMenuControlKey",
        "radialMenuHoldMilliseconds",
        "radialMenuAnimationEnabled",
        "radialMenuOrder",
        "radialMenuHidden",
        "notesSidebarCollapsed",
        "pinnedToolCommands"
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static Dictionary<string, JsonElement> FilterPortableSettings(IDictionary<string, JsonElement> rawSettings)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in rawSettings)
        {
            if (!AllowedPortableSettingsKeys.Contains(key)) continue;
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

            if (request.ClipboardDir != null)
            {
                if (string.IsNullOrWhiteSpace(request.ClipboardDir) || !Directory.Exists(request.ClipboardDir))
                    throw new DirectoryNotFoundException("所选剪贴板目录不存在，已中止导出并保留原备份。");
                var clipZip = Path.Combine(staging, "clipboard.qboxclip");
                // 使用只读快照导出，绝不触发默认策略裁剪或修改源库 index.json / blobs。
                var exported = ClipboardStore.ExportArchiveReadOnly(request.ClipboardDir, clipZip, pinnedOnly: false);
                var bytes = File.ReadAllBytes(clipZip);
                modules.Add(new("clipboard", "clipboard.qboxclip", exported.TotalCount, bytes.LongLength, Sha256Hex(bytes)));
            }

            if (request.DesktopLayoutPath != null)
            {
                if (string.IsNullOrWhiteSpace(request.DesktopLayoutPath) || !File.Exists(request.DesktopLayoutPath))
                    throw new FileNotFoundException("所选桌面布局文件不存在，已中止导出并保留原备份。");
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

            if (request.IncludeCaptureHistory)
            {
                if (string.IsNullOrWhiteSpace(request.CaptureHistoryDir) || !Directory.Exists(request.CaptureHistoryDir))
                    throw new DirectoryNotFoundException("所选截图历史目录不存在，已中止导出并保留原备份。");
                var capZip = Path.Combine(staging, "capture-history.zip");
                var count = CreateDirectorySnapshotZip(request.CaptureHistoryDir, capZip);
                var bytes = File.ReadAllBytes(capZip);
                modules.Add(new("capture-history", "capture-history.zip", count, bytes.LongLength, Sha256Hex(bytes)));
            }

            if (request.IncludeNotesLocal)
            {
                if (string.IsNullOrWhiteSpace(request.NotesLocalDir) || !Directory.Exists(request.NotesLocalDir))
                    throw new DirectoryNotFoundException("所选速记目录不存在，已中止导出并保留原备份。");
                var notesZip = Path.Combine(staging, "notes-local.zip");
                var count = CreateDirectorySnapshotZip(request.NotesLocalDir, notesZip);
                var bytes = File.ReadAllBytes(notesZip);
                modules.Add(new("notes-local", "notes-local.zip", count, bytes.LongLength, Sha256Hex(bytes)));
            }

            if (modules.Count == 0)
                throw new InvalidOperationException("未找到任何可导出的有效模块数据（请确认所选模块路径存在）。");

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

    /// <summary>
    /// 在正式写入前校验备份包并生成试还原报告，明确列出将应用的模块、孤立速记恢复目录及潜在风险提示。
    /// </summary>
    public static UnifiedBackupDryRunReport DryRunRestore(string archivePath, UnifiedBackupRestoreRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var verify = VerifyBackup(archivePath);
        if (!verify.Valid || verify.Manifest == null)
            return new(false, verify.ErrorMessage, [], [], null);

        var included = new List<string>();
        var warnings = new List<string>();
        string? notesIsolated = null;

        foreach (var mod in verify.Manifest.Modules)
        {
            if (request.SelectedModules != null && !request.SelectedModules.Contains(mod.ModuleId))
                continue;
            switch (mod.ModuleId)
            {
                case "clipboard":
                    if (string.IsNullOrWhiteSpace(request.ClipboardTargetDir)) warnings.Add("剪贴板未提供目标目录，将跳过。");
                    else included.Add($"clipboard ({mod.RecordCount} 条)");
                    break;
                case "desktop-layout":
                    if (string.IsNullOrWhiteSpace(request.DesktopLayoutTargetPath)) warnings.Add("桌面布局未提供目标路径，将跳过。");
                    else included.Add("desktop-layout");
                    break;
                case "settings":
                    if (string.IsNullOrWhiteSpace(request.SettingsTargetPath)) warnings.Add("可移植设置未提供目标路径，将跳过。");
                    else included.Add($"settings ({mod.RecordCount} 项偏好)");
                    break;
                case "capture-history":
                    if (string.IsNullOrWhiteSpace(request.CaptureHistoryTargetDir)) warnings.Add("截图历史未提供目标目录，将跳过。");
                    else included.Add($"capture-history ({mod.RecordCount} 个文件)");
                    break;
                case "notes-local":
                    if (string.IsNullOrWhiteSpace(request.NotesLocalRestoreParentDir)) warnings.Add("速记本地快照未提供隔离恢复父目录，将跳过。");
                    else
                    {
                        notesIsolated = Path.Combine(request.NotesLocalRestoreParentDir, "restored-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
                        included.Add($"notes-local ({mod.RecordCount} 个文件 → 隔离目录)");
                        warnings.Add($"速记本地快照仅还原到隔离目录：{notesIsolated}，不会覆盖在线同步库。");
                    }
                    break;
            }
        }
        return new(true, null, included.ToArray(), warnings.ToArray(), notesIsolated);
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
                                // 恢复点同样使用只读导出，禁止破坏现有源库。
                                ClipboardStore.ExportArchiveReadOnly(request.ClipboardTargetDir, bak);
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
                            MergePortableSettingsFile(stagedFile, request.SettingsTargetPath);
                            reports.Add(new(mod.ModuleId, UnifiedRestoreModuleStatus.Succeeded, "可移植设置已按白名单合并（本机凭据、设备身份与未知字段已保留）"));
                            break;

                        case "capture-history" when !string.IsNullOrWhiteSpace(request.CaptureHistoryTargetDir):
                            ExtractZipSnapshotSafe(stagedFile, request.CaptureHistoryTargetDir, overwriteExisting: false);
                            reports.Add(new(mod.ModuleId, UnifiedRestoreModuleStatus.Succeeded, "截图历史已补充还原（不覆盖现有同名文件）"));
                            break;

                        case "notes-local" when !string.IsNullOrWhiteSpace(request.NotesLocalRestoreParentDir):
                            var isolatedDir = Path.Combine(request.NotesLocalRestoreParentDir, "restored-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
                            ExtractZipSnapshotSafe(stagedFile, isolatedDir, overwriteExisting: true);
                            reports.Add(new(mod.ModuleId, UnifiedRestoreModuleStatus.Succeeded, $"已还原到隔离目录：{isolatedDir}（未覆盖在线速记库）"));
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
            var anySucceeded = reports.Any(r => r.Status == UnifiedRestoreModuleStatus.Succeeded);
            var overallOk = !anyFailed && anySucceeded;
            var errorMessage = anyFailed
                ? "部分模块恢复失败，未成功模块保留原数据。"
                : (!anySucceeded ? "未实际执行任何模块恢复（请确认已勾选模块并提供目标路径）。" : null);
            return new(overallOk, recoveryDir, reports.ToArray(), errorMessage);
        }
        finally
        {
            if (Directory.Exists(staging)) try { Directory.Delete(staging, recursive: true); } catch (IOException) { }
        }
    }

    private static void MergePortableSettingsFile(string stagedSettingsPath, string targetSettingsPath)
    {
        var incomingRaw = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllBytes(stagedSettingsPath), JsonOptions) ?? [];
        // 导入旧包或外部包时再次执行白名单过滤，防止非可移植字段混入本机配置。
        var incoming = FilterPortableSettings(incomingRaw);

        var merged = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(targetSettingsPath))
        {
            var existing = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllBytes(targetSettingsPath), JsonOptions);
            if (existing != null)
            {
                foreach (var (k, v) in existing)
                    merged[k] = v.Clone();
            }
        }
        foreach (var (k, v) in incoming)
            merged[k] = v.Clone();

        var fullTarget = Path.GetFullPath(targetSettingsPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullTarget)!);
        var temp = fullTarget + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(merged, JsonOptions);
            File.WriteAllBytes(temp, bytes);
            // 读回校验 JSON 合法性后再原子替换本机配置文件。
            using var _ = JsonDocument.Parse(File.ReadAllBytes(temp));
            File.Move(temp, fullTarget, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) try { File.Delete(temp); } catch (IOException) { }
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

    private static int CreateDirectorySnapshotZip(string sourceDir, string zipPath)
    {
        var fullRoot = Path.GetFullPath(sourceDir);
        var count = 0;
        using var fs = new FileStream(zipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        var pending = new Stack<string>();
        pending.Push(fullRoot);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            var dirInfo = new DirectoryInfo(current);
            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            foreach (var entry in dirInfo.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (entry is DirectoryInfo sub)
                {
                    pending.Push(sub.FullName);
                }
                else if (entry is FileInfo file && !file.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    var rel = Path.GetRelativePath(fullRoot, file.FullName).Replace('\\', '/');
                    var zEntry = zip.CreateEntry(rel, CompressionLevel.Optimal);
                    using var src = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var dst = zEntry.Open();
                    src.CopyTo(dst);
                    count++;
                }
            }
        }
        return count;
    }

    private static void ExtractZipSnapshotSafe(string zipPath, string targetDir, bool overwriteExisting)
    {
        var fullTarget = Path.GetFullPath(targetDir);
        Directory.CreateDirectory(fullTarget);
        using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var dest = Path.GetFullPath(Path.Combine(fullTarget, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
            if (!dest.StartsWith(fullTarget + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (!overwriteExisting && File.Exists(dest)) continue;
            entry.ExtractToFile(dest, overwriteExisting);
        }
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
}
