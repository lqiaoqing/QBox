using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace QBox.Core.Notes.Sync;

/// <summary>
/// 版本化规范编码、SHA-256 指纹、安全路径校验、账号脱敏与跨重启请求预算管理。
/// </summary>
public static partial class SyncCanonical
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static readonly JsonSerializerOptions PrettyJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static readonly HashSet<string> WindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string ComputeSha256Hex(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string ComputeSha256Hex(string utf8Text)
    {
        var bytes = Encoding.UTF8.GetBytes(utf8Text);
        return ComputeSha256Hex(bytes);
    }

    public static bool VerifySha256(ReadOnlySpan<byte> bytes, string expectedHex)
    {
        if (!IsValidSha256Hex(expectedHex)) return false;
        var actual = ComputeSha256Hex(bytes);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(actual),
            Encoding.ASCII.GetBytes(expectedHex.ToLowerInvariant()));
    }

    public static bool IsValidSha256Hex(string? value) =>
        value is { Length: 64 } && Sha256Regex().IsMatch(value);

    public static bool IsValidId(string? value) =>
        value is { Length: >= 1 and <= 128 } && SafeIdRegex().IsMatch(value);

    /// <summary>
    /// 对卡片业务载荷计算版本化规范 SHA-256 指纹（稳定字段序、UTF-8、区分 null 与空值、保留换行和附件顺序）。
    /// </summary>
    public static string ComputeCardBusinessHash(CardSyncPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", SyncProtocolConstants.SchemaVersion);
            writer.WriteString("content", payload.Content);
            writer.WritePropertyName("attachments");
            writer.WriteStartArray();
            foreach (var item in payload.Attachments)
                writer.WriteStringValue(item);
            writer.WriteEndArray();
            writer.WritePropertyName("assetHashes");
            writer.WriteStartArray();
            foreach (var asset in payload.AssetRefs)
                writer.WriteStringValue($"{asset.Sha256}:{asset.ByteLength}:{asset.Extension.ToLowerInvariant()}");
            writer.WriteEndArray();
            writer.WriteString("sourceTitle", payload.SourceTitle);
            writer.WriteBoolean("isPinned", payload.IsPinned);
            writer.WriteBoolean("isArchived", payload.IsArchived);
            writer.WriteBoolean("isDeleted", payload.IsDeleted);
            if (payload.DeletedAt.HasValue)
                writer.WriteString("deletedAt", payload.DeletedAt.Value.ToUniversalTime().ToString("O"));
            else
                writer.WriteNull("deletedAt");
            writer.WriteEndObject();
        }
        return ComputeSha256Hex(stream.ToArray());
    }

    public static string ComputePayloadHash(SyncRevisionKind kind, SyncEntityType entityType, CardSyncPayload? card, PinTagPayload? pinTag)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", SyncProtocolConstants.SchemaVersion);
            writer.WriteString("entityType", entityType.ToString());
            writer.WriteString("kind", kind.ToString());
            if (card == null) writer.WriteNull("card");
            else writer.WriteString("cardHash", ComputeCardBusinessHash(card));
            if (pinTag == null) writer.WriteNull("pinTag");
            else
            {
                writer.WriteStartObject("pinTag");
                writer.WriteString("tag", pinTag.Tag);
                writer.WriteBoolean("isPinned", pinTag.IsPinned);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        return ComputeSha256Hex(stream.ToArray());
    }

    public static string ComputeConflictId(string vaultId, string entityId, IEnumerable<string> tipRevisionIds)
    {
        var sorted = string.Join(",", tipRevisionIds.OrderBy(x => x, StringComparer.Ordinal));
        return ComputeSha256Hex($"conflict:v1|{vaultId}|{entityId}|{sorted}")[..32];
    }

    public static string DeriveKeepBothCardId(string conflictId, string branchRevisionId)
    {
        return "cf" + ComputeSha256Hex($"keepboth:v1|{conflictId}|{branchRevisionId}")[..14];
    }

    public static string ComputeBatchDigest(IEnumerable<SyncPackRef> packs)
    {
        var joined = string.Join(";", packs.Select(p => $"{p.Sha256}:{p.ByteLength}:{p.RevisionCount}"));
        return ComputeSha256Hex($"batch:v1|{joined}");
    }

    public static string BuildAssetRemotePath(string vaultId, string sha256)
    {
        ValidateRemoteToken(vaultId, nameof(vaultId));
        if (!IsValidSha256Hex(sha256)) throw new ArgumentException("无效的图片 SHA-256", nameof(sha256));
        var lower = sha256.ToLowerInvariant();
        return $"{SyncProtocolConstants.RemoteRootPrefix}{vaultId}/assets/{lower[..2]}/{lower[2..4]}/{lower}";
    }

    public static string BuildPackRemotePath(string vaultId, string sha256)
    {
        ValidateRemoteToken(vaultId, nameof(vaultId));
        if (!IsValidSha256Hex(sha256)) throw new ArgumentException("无效的修订包 SHA-256", nameof(sha256));
        var lower = sha256.ToLowerInvariant();
        return $"{SyncProtocolConstants.RemoteRootPrefix}{vaultId}/packs/{lower[..2]}/{lower[2..4]}/{lower}";
    }

    public static string BuildCommitRemotePath(string vaultId, long seq)
    {
        ValidateRemoteToken(vaultId, nameof(vaultId));
        if (seq < 1) throw new ArgumentOutOfRangeException(nameof(seq), "提交序号必须从 1 开始");
        var bucket = (seq - 1) / SyncProtocolConstants.CommitsPerBucket;
        return $"{SyncProtocolConstants.RemoteRootPrefix}{vaultId}/commits/{bucket:D6}/{seq:D6}.json";
    }

    public static string BuildStagingRemotePath(string vaultId, string uuid)
    {
        ValidateRemoteToken(vaultId, nameof(vaultId));
        ValidateRemoteToken(uuid, nameof(uuid));
        return $"{SyncProtocolConstants.RemoteRootPrefix}{vaultId}/staging/{uuid}";
    }

    /// <summary>2.1.6 v2 单卡修订内容对象路径（支持单卡独立物理删除）。</summary>
    public static string BuildCardRevisionRemotePath(string vaultId, string cardId, string revisionId)
    {
        ValidateRemoteToken(vaultId, nameof(vaultId));
        ValidateRemoteToken(cardId, nameof(cardId));
        ValidateRemoteToken(revisionId, nameof(revisionId));
        return $"{SyncProtocolConstants.RemoteRootPrefix}{vaultId}/v2/cards/{cardId}/revs/{revisionId}";
    }

    /// <summary>2.1.6 v2 单卡专属图片副本路径（按卡独立存放，删除本卡不影响其他卡）。</summary>
    public static string BuildCardAssetRemotePath(string vaultId, string cardId, string sha256)
    {
        ValidateRemoteToken(vaultId, nameof(vaultId));
        ValidateRemoteToken(cardId, nameof(cardId));
        if (!IsValidSha256Hex(sha256)) throw new ArgumentException("无效的图片 SHA-256", nameof(sha256));
        return $"{SyncProtocolConstants.RemoteRootPrefix}{vaultId}/v2/cards/{cardId}/assets/{sha256.ToLowerInvariant()}";
    }

    /// <summary>2.1.6 v2 布局切换完成标记路径。</summary>
    public static string BuildV2ReadyRemotePath(string vaultId)
    {
        ValidateRemoteToken(vaultId, nameof(vaultId));
        return $"{SyncProtocolConstants.RemoteRootPrefix}{vaultId}/v2/ready.json";
    }

    public static void ValidateRemoteToken(string token, string paramName)
    {
        if (!IsValidId(token))
            throw new InvalidDataException($"远端路径标识不合法：{paramName}");
    }

    /// <summary>
    /// 校验并规范化本地相对路径（拒绝绝对路径、..、双重转义、UNC、盘符、ADS、设备名与非法扩展名）。
    /// </summary>
    public static string ValidateSafeRelativeAssetPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new InvalidDataException("附件相对路径为空");

        var decoded = relativePath;
        // 拒绝双重编码绕过。
        for (var i = 0; i < 2; i++)
        {
            var next = Uri.UnescapeDataString(decoded);
            if (string.Equals(next, decoded, StringComparison.Ordinal)) break;
            if (next.Contains('%')) throw new InvalidDataException("附件路径包含异常双重编码");
            decoded = next;
        }

        if (decoded.Contains(':') || decoded.Contains('\0') || decoded.StartsWith('\\') || decoded.StartsWith('/') || Path.IsPathRooted(decoded))
            throw new InvalidDataException("附件路径禁止绝对路径、盘符、UNC 或备用数据流");

        var normalized = decoded.Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
            throw new InvalidDataException("附件路径包含越界片段");

        foreach (var seg in segments)
        {
            var baseName = Path.GetFileNameWithoutExtension(seg);
            if (WindowsDeviceNames.Contains(baseName))
                throw new InvalidDataException("附件路径包含 Windows 保留设备名");
            if (seg.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0)
                throw new InvalidDataException("附件路径包含非法字符");
        }

        var ext = Path.GetExtension(segments[^1]);
        if (!SyncProtocolConstants.AllowedImageExtensions.Contains(ext))
            throw new InvalidDataException($"不支持的同步附件扩展名：{ext}");

        return string.Join('/', segments);
    }

    /// <summary>
    /// 严格校验目标路径在根目录内且不经过符号链接/重解析点。
    /// </summary>
    public static string ResolveSafeChildPath(string rootDirectory, string relativePath)
    {
        var safeRelative = relativePath.Replace('/', Path.DirectorySeparatorChar);
        var root = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, safeRelative));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("目标路径超出根目录范围");

        // 逐级检查重解析点，防止符号链接逃逸。
        var probe = full;
        while (probe.Length >= root.Length && probe.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(probe) || Directory.Exists(probe))
            {
                var attrs = File.GetAttributes(probe);
                if (attrs.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("禁止写入或读取重解析点路径");
            }
            var parent = Path.GetDirectoryName(probe);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, StringComparison.OrdinalIgnoreCase)) break;
            probe = parent;
        }
        return full;
    }

    public static string ComputeAccountFingerprint(string account)
    {
        var normalized = (account ?? "").Trim().ToLowerInvariant();
        return ComputeSha256Hex($"jianguoyun-account:v1|{normalized}");
    }

    public static string MaskAccount(string account)
    {
        var trimmed = (account ?? "").Trim();
        if (trimmed.Length == 0) return "";
        var at = trimmed.IndexOf('@');
        if (at > 0)
        {
            var local = trimmed[..at];
            var domain = trimmed[at..];
            var visible = local.Length <= 2 ? local[..1] : local[..2];
            return $"{visible}***{domain}";
        }
        return trimmed.Length <= 2 ? "***" : $"{trimmed[..2]}***";
    }

    public static string ComputeJournalChecksum(SyncJournalEntry entry)
    {
        var withoutChecksum = entry with { EntryChecksum = null };
        return ComputeSha256Hex(JsonSerializer.SerializeToUtf8Bytes(withoutChecksum, JsonOptions));
    }

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Regex();

    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex SafeIdRegex();
}

/// <summary>
/// 跨重启持久化的 30 分钟滚动请求预算控制器（统计所有请求含失败与重试）。
/// </summary>
public sealed class SyncRequestBudget
{
    private readonly Lock _gate = new();
    private readonly string? _persistPath;
    private readonly TimeProvider _time;
    private readonly int _limit;
    private readonly TimeSpan _window;
    private readonly List<DateTimeOffset> _timestamps = [];

    public SyncRequestBudget(
        string? persistPath = null,
        int limit = SyncProtocolConstants.DefaultBudgetRequestsPerWindow,
        TimeSpan? window = null,
        TimeProvider? timeProvider = null)
    {
        _persistPath = persistPath;
        _limit = Math.Max(1, limit);
        _window = window ?? SyncProtocolConstants.BudgetWindow;
        _time = timeProvider ?? TimeProvider.System;
        Load();
    }

    public int Limit => _limit;

    public bool TryConsume(out DateTimeOffset? retryAt)
    {
        lock (_gate)
        {
            PruneLocked(_time.GetUtcNow());
            if (_timestamps.Count >= _limit)
            {
                retryAt = _timestamps[0].Add(_window);
                return false;
            }
            _timestamps.Add(_time.GetUtcNow());
            SaveLocked();
            retryAt = null;
            return true;
        }
    }

    public void RecordExternalRequest()
    {
        lock (_gate)
        {
            PruneLocked(_time.GetUtcNow());
            _timestamps.Add(_time.GetUtcNow());
            SaveLocked();
        }
    }

    public int Remaining()
    {
        lock (_gate)
        {
            PruneLocked(_time.GetUtcNow());
            return Math.Max(0, _limit - _timestamps.Count);
        }
    }

    public int UsedInWindow()
    {
        lock (_gate)
        {
            PruneLocked(_time.GetUtcNow());
            return _timestamps.Count;
        }
    }

    private void PruneLocked(DateTimeOffset now)
    {
        var cutoff = now.Subtract(_window);
        _timestamps.RemoveAll(t => t <= cutoff);
    }

    private void Load()
    {
        if (string.IsNullOrEmpty(_persistPath) || !File.Exists(_persistPath)) return;
        try
        {
            var data = JsonSerializer.Deserialize<DateTimeOffset[]>(File.ReadAllBytes(_persistPath), SyncCanonical.JsonOptions);
            if (data == null) return;
            lock (_gate)
            {
                _timestamps.Clear();
                _timestamps.AddRange(data);
                PruneLocked(_time.GetUtcNow());
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // 预算文件损坏时保守计满一个窗口，避免重启瞬间打爆额度。
            lock (_gate)
            {
                _timestamps.Clear();
                var now = _time.GetUtcNow();
                for (var i = 0; i < Math.Min(_limit, 30); i++)
                    _timestamps.Add(now);
            }
        }
    }

    private void SaveLocked()
    {
        if (string.IsNullOrEmpty(_persistPath)) return;
        try
        {
            var dir = Path.GetDirectoryName(_persistPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = _persistPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(_timestamps, SyncCanonical.JsonOptions));
            File.Move(temp, _persistPath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
