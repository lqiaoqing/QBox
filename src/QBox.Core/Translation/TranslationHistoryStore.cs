using System.Text.Json;

namespace QBox.Core.Translation;

public sealed class TranslationHistoryStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly int _limit;
    private TranslationHistoryEntry[] _entries = [];
    private bool _damaged;
    private readonly bool _readBlocked;
    public string? LoadError { get; }

    public TranslationHistoryStore(string directory, int limit = 300, TimeProvider? time = null)
    {
        _path = Path.Combine(directory, "history.json");
        _limit = Math.Max(1, limit);
        _time = time ?? TimeProvider.System;
        try
        {
            if (File.Exists(_path))
            {
                var entries = JsonSerializer.Deserialize<TranslationHistoryEntry[]>(File.ReadAllBytes(_path), Json);
                if (entries == null || entries.Any(entry => entry == null
                    || string.IsNullOrEmpty(entry.Id) || entry.SourceText is null || entry.TranslatedText is null))
                    throw new JsonException("翻译历史含无效记录。");
                _entries = Trim(entries);
            }
        }
        catch (JsonException)
        {
            _damaged = true;
            LoadError = "翻译历史已损坏，原文件保留。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _readBlocked = true;
            LoadError = "翻译历史暂时无法读取。";
        }
    }

    public IReadOnlyList<TranslationHistoryEntry> Query(string? keyword = null, bool favoritesOnly = false)
    {
        lock (_gate)
        {
            var search = keyword?.Trim() ?? "";
            return _entries.Where(entry => (!favoritesOnly || entry.IsFavorite)
                && (entry.SourceText.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || entry.TranslatedText.Contains(search, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(entry => entry.IsFavorite).ThenByDescending(entry => entry.CreatedAtUtc).ToArray();
        }
    }

    public void Record(string sourceText, TranslationResult result)
    {
        if (result.ErrorMessage != null || string.IsNullOrWhiteSpace(result.TranslatedText)) return;
        lock (_gate)
        {
            var existing = _entries.FirstOrDefault(entry => entry.SourceText == sourceText
                && entry.SourceLanguage == result.DetectedSourceLanguage && entry.TargetLanguage == result.TargetLanguage
                && entry.EngineId == result.EngineId);
            var update = new TranslationHistoryEntry(existing?.Id ?? Guid.NewGuid().ToString("N"),
                sourceText, result.TranslatedText, result.DetectedSourceLanguage, result.TargetLanguage,
                result.EngineId, _time.GetUtcNow(), existing?.IsFavorite ?? false);
            Save(Trim(_entries.Where(entry => entry.Id != update.Id).Prepend(update)));
        }
    }

    public void ToggleFavorite(string id)
    {
        lock (_gate)
            Save(Trim(_entries.Select(entry => entry.Id == id ? entry with { IsFavorite = !entry.IsFavorite } : entry)));
    }

    public void Delete(string id)
    {
        lock (_gate) Save(_entries.Where(entry => entry.Id != id).ToArray());
    }

    public void ClearUnfavorited()
    {
        lock (_gate) Save(_entries.Where(entry => entry.IsFavorite).ToArray());
    }

    private TranslationHistoryEntry[] Trim(IEnumerable<TranslationHistoryEntry> entries)
    {
        var ordered = entries.OrderByDescending(entry => entry.IsFavorite)
            .ThenByDescending(entry => entry.CreatedAtUtc).ToArray();
        var take = Math.Max(_limit, ordered.Count(entry => entry.IsFavorite));
        return ordered.Take(take).ToArray();
    }

    private void Save(TranslationHistoryEntry[] entries)
    {
        if (_readBlocked)
            throw new IOException("翻译历史暂时无法读取，已保留原文件。");
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(entries, Json));
            // 第一次恢复写入时留存损坏原件，方便用户取回仍可读取的数据。
            if (_damaged && File.Exists(_path))
                File.Copy(_path, _path + "." + Guid.NewGuid().ToString("N") + ".corrupt");
            File.Move(temporary, _path, overwrite: true);
            _entries = entries;
            _damaged = false;
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
