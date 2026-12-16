using System.Text.Json;

namespace QBox.Core.DialogJump;

/// <summary>
/// 持久化管理文件对话框的「常用收藏目录」与「最近跳转历史」，并按优先级拼装快选列表。
/// </summary>
public sealed class DialogJumpStore
{
    public const int DefaultMaxRecent = 15;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _filePath;
    private readonly int _maxRecent;
    private readonly object _gate = new();
    private readonly List<string> _favorites = [];
    private readonly List<RecentRecord> _recent = [];

    public DialogJumpStore(string stateDirectory, int maxRecent = DefaultMaxRecent)
    {
        _filePath = Path.Combine(stateDirectory, "dialog-jump.json");
        _maxRecent = Math.Clamp(maxRecent, 5, 100);
        Load();
    }

    public IReadOnlyList<string> GetFavorites()
    {
        lock (_gate) return [.. _favorites];
    }

    public IReadOnlyList<string> GetRecent()
    {
        lock (_gate) return _recent.Select(item => item.Path).ToArray();
    }

    public bool IsFavorite(string? directoryPath)
    {
        var normalized = DialogJumpRules.NormalizeDirectoryPath(directoryPath);
        if (normalized.Length == 0) return false;
        lock (_gate) return _favorites.Any(item => string.Equals(item, normalized, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 记录一次成功跳转到的目录，自动去重并置顶到最近历史，同时原子落盘。
    /// </summary>
    public void RecordJump(string directoryPath, DateTimeOffset? now = null)
    {
        var normalized = DialogJumpRules.NormalizeDirectoryPath(directoryPath);
        if (normalized.Length == 0) return;

        var timestamp = now ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            _recent.RemoveAll(item => string.Equals(item.Path, normalized, StringComparison.OrdinalIgnoreCase));
            _recent.Insert(0, new RecentRecord(normalized, timestamp));
            if (_recent.Count > _maxRecent)
                _recent.RemoveRange(_maxRecent, _recent.Count - _maxRecent);
            SaveLocked();
        }
    }

    /// <summary>
    /// 切换目录收藏状态，返回切换后是否处于收藏态。
    /// </summary>
    public bool ToggleFavorite(string directoryPath)
    {
        var normalized = DialogJumpRules.NormalizeDirectoryPath(directoryPath);
        if (normalized.Length == 0) return false;

        lock (_gate)
        {
            var index = _favorites.FindIndex(item => string.Equals(item, normalized, StringComparison.OrdinalIgnoreCase));
            bool isNowFavorite;
            if (index >= 0)
            {
                _favorites.RemoveAt(index);
                isNowFavorite = false;
            }
            else
            {
                _favorites.Insert(0, normalized);
                isNowFavorite = true;
            }
            SaveLocked();
            return isNowFavorite;
        }
    }

    /// <summary>
    /// 按「已打开的资源管理器 → 收藏目录 → 最近跳转 → 系统常用目录」优先级合并去重。
    /// </summary>
    public IReadOnlyList<DialogJumpEntry> BuildQuickList(
        IReadOnlyList<string> openExplorerDirs,
        Func<string, bool>? directoryExists = null,
        IReadOnlyList<string>? systemDefaults = null)
    {
        var exists = directoryExists ?? Directory.Exists;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<DialogJumpEntry>();

        List<string> favoritesSnapshot;
        List<RecentRecord> recentSnapshot;
        lock (_gate)
        {
            favoritesSnapshot = [.. _favorites];
            recentSnapshot = [.. _recent];
        }

        var favoriteSet = new HashSet<string>(favoritesSnapshot, StringComparer.OrdinalIgnoreCase);

        void TryAdd(string rawPath, DialogJumpSource source, DateTimeOffset lastUsedAt)
        {
            var normalized = DialogJumpRules.NormalizeDirectoryPath(rawPath);
            if (normalized.Length == 0 || !seen.Add(normalized)) return;
            if (!exists(normalized)) return;
            result.Add(new DialogJumpEntry(
                normalized,
                DialogJumpRules.GetDisplayName(normalized),
                source,
                favoriteSet.Contains(normalized),
                lastUsedAt));
        }

        foreach (var path in openExplorerDirs)
            TryAdd(path, DialogJumpSource.Explorer, DateTimeOffset.UtcNow);

        foreach (var path in favoritesSnapshot)
            TryAdd(path, DialogJumpSource.Favorite, DateTimeOffset.MinValue);

        foreach (var record in recentSnapshot)
            TryAdd(record.Path, DialogJumpSource.Recent, record.LastUsedAt);

        var defaults = systemDefaults ?? DefaultSystemFolders();
        foreach (var path in defaults)
            TryAdd(path, DialogJumpSource.System, DateTimeOffset.MinValue);

        return result;
    }

    private static string[] DefaultSystemFolders()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = string.IsNullOrEmpty(profile) ? "" : Path.Combine(profile, "Downloads");
        return
        [
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            downloads,
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        ];
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            var bytes = File.ReadAllBytes(_filePath);
            var data = JsonSerializer.Deserialize<StoreSnapshot>(bytes, Json);
            if (data == null) return;

            var seenFav = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (data.Favorites != null)
            {
                foreach (var item in data.Favorites)
                {
                    var normalized = DialogJumpRules.NormalizeDirectoryPath(item);
                    if (normalized.Length > 0 && seenFav.Add(normalized))
                        _favorites.Add(normalized);
                }
            }

            var seenRecent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (data.Recent != null)
            {
                foreach (var item in data.Recent)
                {
                    var normalized = DialogJumpRules.NormalizeDirectoryPath(item.Path);
                    if (normalized.Length > 0 && seenRecent.Add(normalized))
                        _recent.Add(new RecentRecord(normalized, item.LastUsedAt));
                    if (_recent.Count >= _maxRecent) break;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // 数据损坏时不阻断启动，保留原文件等待下次有效写入覆盖。
        }
    }

    private void SaveLocked()
    {
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var tempPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var snapshot = new StoreSnapshot(1, [.. _favorites], [.. _recent]);
            try
            {
                File.WriteAllBytes(tempPath, JsonSerializer.SerializeToUtf8Bytes(snapshot, Json));
                File.Move(tempPath, _filePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 写盘失败不影响前台跳转体验。
        }
    }

    private sealed record StoreSnapshot(int Version, string[]? Favorites, RecentRecord[]? Recent);
    private sealed record RecentRecord(string Path, DateTimeOffset LastUsedAt);
}
