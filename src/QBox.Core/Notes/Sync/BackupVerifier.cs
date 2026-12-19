using System.Text;
using System.Text.Json;

namespace QBox.Core.Notes.Sync;

/// <summary>
/// 备份清单中单个文件的校验元数据。
/// </summary>
public sealed record BackupFileEntry(
    string RelativePath,
    long ByteLength,
    string Sha256);

/// <summary>
/// 本地一致性备份清单（绝不包含密码/凭据）。
/// </summary>
public sealed record BackupManifest(
    int Schema,
    string BackupId,
    string Reason,
    bool IsProtected,
    DateTimeOffset CreatedAt,
    int CardCount,
    int AssetCount,
    long TotalBytes,
    BackupFileEntry[] Files);

/// <summary>
/// 备份创建与校验结果。
/// </summary>
public sealed record BackupResult(
    bool Success,
    string? BackupDirectory,
    BackupManifest? Manifest,
    string? ErrorMessage = null);

/// <summary>
/// 本地一致性备份、SHA-256 校验、隔离试读与恢复器。
/// </summary>
public sealed class BackupVerifier
{
    private const string ManifestFileName = "backup-manifest.json";

    /// <summary>
    /// 备份指定速记目录到独立私有备份根目录（排除凭据），逐文件校验 SHA-256 并在隔离临时目录试读。
    /// </summary>
    public static BackupResult CreateAndVerifyBackup(
        string sourceNotesDirectory,
        string backupRootDirectory,
        string reason,
        bool isProtected,
        TimeProvider? timeProvider = null,
        Action<string>? faultBeforeCopy = null)
    {
        var time = timeProvider ?? TimeProvider.System;
        var sourceFull = Path.GetFullPath(sourceNotesDirectory);
        var backupRootFull = Path.GetFullPath(backupRootDirectory);

        if (backupRootFull.StartsWith(sourceFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(backupRootFull, sourceFull, StringComparison.OrdinalIgnoreCase))
        {
            return new(false, null, null, "备份目录必须独立于速记源目录之外");
        }

        var stamp = time.GetUtcNow().ToString("yyyyMMdd-HHmmss");
        var backupId = $"{stamp}-{Guid.NewGuid().ToString("N")[..8]}";
        var targetDir = Path.Combine(backupRootFull, isProtected ? $"protected-{reason}-{backupId}" : $"daily-{backupId}");
        string? tempDir = null;

        try
        {
            Directory.CreateDirectory(backupRootFull);
            tempDir = targetDir + ".tmp";
            Directory.CreateDirectory(tempDir);

            var files = new List<BackupFileEntry>();
            var assetCount = 0;
            long totalBytes = 0;

            if (Directory.Exists(sourceFull))
            {
                foreach (var srcPath in Directory.EnumerateFiles(sourceFull, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(sourceFull, srcPath).Replace('\\', '/');
                    // 排除临时文件与任何可能混入的敏感凭据文件名。
                    if (rel.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                        rel.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
                        rel.Contains("credential", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    faultBeforeCopy?.Invoke(rel);

                    var dstPath = SyncCanonical.ResolveSafeChildPath(tempDir, rel);
                    var dstParent = Path.GetDirectoryName(dstPath);
                    if (!string.IsNullOrEmpty(dstParent)) Directory.CreateDirectory(dstParent);

                    var bytes = File.ReadAllBytes(srcPath);
                    File.WriteAllBytes(dstPath, bytes);
                    var sha = SyncCanonical.ComputeSha256Hex(bytes);
                    files.Add(new BackupFileEntry(rel, bytes.Length, sha));
                    totalBytes += bytes.Length;
                    if (rel.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)) assetCount++;
                }
            }

            var cardCount = CountCardsInBackup(tempDir);
            var manifest = new BackupManifest(
                SyncProtocolConstants.SchemaVersion,
                backupId,
                reason,
                isProtected,
                time.GetUtcNow(),
                cardCount,
                assetCount,
                totalBytes,
                [.. files.OrderBy(f => f.RelativePath, StringComparer.Ordinal)]);

            var manifestPath = Path.Combine(tempDir, ManifestFileName);
            File.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, SyncCanonical.PrettyJsonOptions));

            // 立即校验写入后的每一个文件字节与哈希。
            var verify = VerifyBackup(tempDir);
            if (!verify.Success)
                return new(false, null, null, verify.ErrorMessage);

            // 若存在 index.json，则在独立隔离视图试读一次。
            var backupIndex = Path.Combine(tempDir, "index.json");
            if (File.Exists(backupIndex))
            {
                var probeStore = new NotesStore(tempDir);
                probeStore.LoadReadOnlyForVerification();
            }

            Directory.Move(tempDir, targetDir);
            tempDir = null;
            if (!isProtected) RotateDailyBackups(backupRootFull, SyncProtocolConstants.DailyBackupRetentionCount);
            return new(true, targetDir, manifest);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return new(false, null, null, $"备份失败：{error.Message}");
        }
        finally
        {
            if (tempDir != null && Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    /// <summary>
    /// 逐文件校验备份目录内每个字节的 SHA-256 与长度是否与清单完全一致。
    /// </summary>
    public static BackupResult VerifyBackup(string backupDirectory)
    {
        try
        {
            var full = Path.GetFullPath(backupDirectory);
            var manifestPath = Path.Combine(full, ManifestFileName);
            if (!File.Exists(manifestPath))
                return new(false, full, null, "备份清单 backup-manifest.json 缺失");

            var manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllBytes(manifestPath), SyncCanonical.JsonOptions);
            if (manifest is not { Schema: SyncProtocolConstants.SchemaVersion, Files: not null })
                return new(false, full, null, "备份清单格式无效");

            foreach (var entry in manifest.Files)
            {
                var filePath = SyncCanonical.ResolveSafeChildPath(full, entry.RelativePath);
                if (!File.Exists(filePath))
                    return new(false, full, manifest, $"备份文件缺失：{entry.RelativePath}");
                var bytes = File.ReadAllBytes(filePath);
                if (bytes.Length != entry.ByteLength)
                    return new(false, full, manifest, $"备份文件长度不一致：{entry.RelativePath}");
                if (!SyncCanonical.VerifySha256(bytes, entry.Sha256))
                    return new(false, full, manifest, $"备份文件 SHA-256 校验失败：{entry.RelativePath}");
            }

            return new(true, full, manifest);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return new(false, backupDirectory, null, $"备份校验失败：{error.Message}");
        }
    }

    /// <summary>
    /// 将已校验的备份还原到一个新的独立隔离目录（禁止直接覆盖在线同步库）。
    /// </summary>
    public static BackupResult RestoreToIsolatedDirectory(string backupDirectory, string destinationDirectory)
    {
        var check = VerifyBackup(backupDirectory);
        if (!check.Success || check.Manifest == null)
            return check;

        var destFull = Path.GetFullPath(destinationDirectory);
        try
        {
            Directory.CreateDirectory(destFull);
            if (Directory.EnumerateFileSystemEntries(destFull).Any())
                return new(false, destFull, check.Manifest, "恢复目标目录必须为空目录，避免覆盖现有数据");

            foreach (var entry in check.Manifest.Files)
            {
                var src = SyncCanonical.ResolveSafeChildPath(backupDirectory, entry.RelativePath);
                var dst = SyncCanonical.ResolveSafeChildPath(destFull, entry.RelativePath);
                var parent = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                File.Copy(src, dst, overwrite: false);
            }
            return new(true, destFull, check.Manifest);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new(false, destFull, check.Manifest, $"恢复失败：{error.Message}");
        }
    }

    public static BackupManifest[] ListBackups(string backupRootDirectory)
    {
        if (!Directory.Exists(backupRootDirectory)) return [];
        var list = new List<BackupManifest>();
        foreach (var dir in Directory.EnumerateDirectories(backupRootDirectory))
        {
            var manifestPath = Path.Combine(dir, ManifestFileName);
            if (!File.Exists(manifestPath)) continue;
            try
            {
                var m = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllBytes(manifestPath), SyncCanonical.JsonOptions);
                if (m != null) list.Add(m);
            }
            catch { }
        }
        return [.. list.OrderByDescending(m => m.CreatedAt)];
    }

    private static int CountCardsInBackup(string directory)
    {
        var indexPath = Path.Combine(directory, "index.json");
        if (!File.Exists(indexPath)) return 0;
        try
        {
            var snap = JsonSerializer.Deserialize<NotesIndexSnapshot>(File.ReadAllBytes(indexPath), SyncCanonical.JsonOptions);
            return snap?.Cards?.Length ?? 0;
        }
        catch { return 0; }
    }

    private static void RotateDailyBackups(string backupRootDirectory, int keepCount)
    {
        var daily = Directory.EnumerateDirectories(backupRootDirectory, "daily-*")
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
            .ToArray();
        foreach (var old in daily.Skip(Math.Max(1, keepCount)))
        {
            try { Directory.Delete(old, recursive: true); } catch { }
        }
    }
}
