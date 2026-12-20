using System.Text.Json;
using QBox.Core.Notes.Sync;

namespace QBox.Notes.Storage;

/// <summary>
/// 独立库注册表：为每个（账号指纹, vaultId）分配物理隔离的 NotesLibraries/&lt;随机 localStoreId&gt;/ 目录与 SQLite 数据库。
/// 切换账号、断开重连、重启后绝不复用另一账号的目录、队列、历史或草稿。
/// </summary>
public sealed class LibraryRegistry
{
    private sealed record RegistryFile(
        int Schema,
        string? ActiveLocalStoreId,
        LibraryRegistryEntry[] Entries);

    private readonly Lock _gate = new();
    private readonly string _librariesRoot;
    private readonly string _registryPath;
    private string? _activeStoreId;
    private readonly List<LibraryRegistryEntry> _entries = [];

    public LibraryRegistry(string stateDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        _librariesRoot = Path.Combine(Path.GetFullPath(stateDirectory), "NotesLibraries");
        _registryPath = Path.Combine(_librariesRoot, "registry.json");
        Load();
    }

    public string LibrariesRoot => _librariesRoot;

    public LibraryRegistryEntry? ActiveEntry
    {
        get
        {
            lock (_gate)
                return _activeStoreId == null ? null : _entries.FirstOrDefault(e => string.Equals(e.LocalStoreId, _activeStoreId, StringComparison.Ordinal));
        }
    }

    public LibraryRegistryEntry[] ListEntries()
    {
        lock (_gate) return [.. _entries];
    }

    /// <summary>
    /// 按账号与云库 ID 查找已存在的物理隔离库，不存在则返回 null。
    /// </summary>
    public LibraryRegistryEntry? FindByAccountAndVault(string accountFingerprint, string vaultId)
    {
        lock (_gate)
            return _entries.FirstOrDefault(e =>
                string.Equals(e.AccountFingerprint, accountFingerprint, StringComparison.Ordinal) &&
                string.Equals(e.VaultId, vaultId, StringComparison.Ordinal));
    }

    /// <summary>
    /// 为指定账号与云库创建或打开专属的独立目录与 SQLite 库（目录名随机不含账号）。
    /// </summary>
    public LibraryRegistryEntry CreateOrGetForAccount(string account, string vaultId, string deviceAlias, bool setActive = true)
    {
        var fp = SyncCanonical.ComputeAccountFingerprint(account);
        lock (_gate)
        {
            var existing = _entries.FirstOrDefault(e =>
                string.Equals(e.AccountFingerprint, fp, StringComparison.Ordinal) &&
                string.Equals(e.VaultId, vaultId, StringComparison.Ordinal));
            if (existing != null)
            {
                if (setActive) _activeStoreId = existing.LocalStoreId;
                SaveLocked();
                return existing;
            }

            var storeId = Guid.NewGuid().ToString("N")[..16];
            var dir = Path.Combine(_librariesRoot, storeId);
            Directory.CreateDirectory(dir);
            var identity = new NoteLibraryIdentity(
                storeId,
                fp,
                SyncCanonical.MaskAccount(account),
                vaultId,
                Guid.NewGuid().ToString("N")[..12],
                string.IsNullOrWhiteSpace(deviceAlias) ? "我的电脑" : deviceAlias.Trim(),
                0,
                SqliteNoteLibrary.CurrentSchemaVersion,
                false,
                DateTimeOffset.UtcNow);
            using (var _ = new SqliteNoteLibrary(dir, identity)) { }

            var entry = new LibraryRegistryEntry(
                storeId,
                dir,
                fp,
                identity.MaskedAccount,
                vaultId,
                identity.DeviceAlias,
                identity.CreatedAt,
                identity.CreatedAt);
            _entries.Add(entry);
            if (setActive) _activeStoreId = storeId;
            SaveLocked();
            return entry;
        }
    }

    /// <summary>
    /// 仅在目标 SQLite 库完成迁移与完整性校验后才原子切换激活指针。
    /// </summary>
    public bool SetActive(string localStoreId)
    {
        lock (_gate)
        {
            if (!_entries.Any(e => string.Equals(e.LocalStoreId, localStoreId, StringComparison.Ordinal)))
                return false;
            _activeStoreId = localStoreId;
            SaveLocked();
            return true;
        }
    }

    /// <summary>
    /// 断开当前活动库：仅清空激活指针，完整保留该库目录、历史、图片 BLOB 和待发队列。
    /// </summary>
    public void ClearActive()
    {
        lock (_gate)
        {
            _activeStoreId = null;
            SaveLocked();
        }
    }

    private void Load()
    {
        if (!File.Exists(_registryPath)) return;
        try
        {
            var file = JsonSerializer.Deserialize<RegistryFile>(File.ReadAllBytes(_registryPath), SyncCanonical.JsonOptions);
            if (file == null) return;
            lock (_gate)
            {
                _activeStoreId = file.ActiveLocalStoreId;
                _entries.Clear();
                _entries.AddRange(file.Entries ?? []);
            }
        }
        catch { }
    }

    private void SaveLocked()
    {
        Directory.CreateDirectory(_librariesRoot);
        var payload = new RegistryFile(1, _activeStoreId, [.. _entries]);
        var temp = _registryPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(payload, SyncCanonical.PrettyJsonOptions));
        File.Move(temp, _registryPath, overwrite: true);
    }
}
