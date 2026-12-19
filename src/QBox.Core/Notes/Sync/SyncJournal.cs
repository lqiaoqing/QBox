using System.Text;
using System.Text.Json;

namespace QBox.Core.Notes.Sync;

/// <summary>
/// 事务日志恢复报告。
/// </summary>
public sealed record JournalRecoveryReport(
    SyncJournalEntry[] MaterializedEntries,
    SyncJournalEntry[] PendingMaterializeEntries,
    int DiscardedPreparedCount,
    bool HasCorruptTail,
    string? QuarantineEvidencePath);

/// <summary>
/// 只追加本地持久化事务日志（<notesDir>/.qbox-sync/journal.jsonl）：
/// 采用“准备 -> 提交（刷盘） -> 物化”状态机，启动恢复时丢弃未提交条目、重放已提交未物化条目、隔离损坏尾段。
/// </summary>
public sealed class SyncJournal
{
    private readonly Lock _gate = new();
    private readonly string _syncDir;
    private readonly string _journalPath;
    private readonly string _quarantineDir;

    public SyncJournal(string notesDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(notesDirectory);
        _syncDir = Path.Combine(Path.GetFullPath(notesDirectory), SyncProtocolConstants.LocalSyncFolderName);
        _journalPath = Path.Combine(_syncDir, SyncProtocolConstants.JournalFileName);
        _quarantineDir = Path.Combine(_syncDir, SyncProtocolConstants.QuarantineFolderName);
    }

    public string SyncDirectory => _syncDir;
    public string JournalPath => _journalPath;

    /// <summary>
    /// 写入并刷盘一条事务记录（自动附加条目校验和）。
    /// </summary>
    public SyncJournalEntry Append(SyncJournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var checksum = SyncCanonical.ComputeJournalChecksum(entry);
        var stamped = entry with { EntryChecksum = checksum };
        var line = JsonSerializer.Serialize(stamped, SyncCanonical.JsonOptions) + "\n";
        var bytes = Encoding.UTF8.GetBytes(line);

        lock (_gate)
        {
            Directory.CreateDirectory(_syncDir);
            using var stream = new FileStream(_journalPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        return stamped;
    }

    /// <summary>
    /// 启动时扫描并恢复日志：同一 TxId 取最后有效状态。
    /// 若发现损坏尾段，保存原始证据副本至 quarantine/ 并标记 HasCorruptTail。
    /// </summary>
    public JournalRecoveryReport Recover()
    {
        lock (_gate)
        {
            if (!File.Exists(_journalPath))
                return new([], [], 0, false, null);

            var rawLines = File.ReadAllLines(_journalPath, Encoding.UTF8);
            var latestByTx = new Dictionary<string, SyncJournalEntry>(StringComparer.Ordinal);
            var order = new List<string>();
            var hasCorruptTail = false;
            string? quarantinePath = null;
            var corruptLines = new List<string>();

            for (var i = 0; i < rawLines.Length; i++)
            {
                var line = rawLines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var parsed = JsonSerializer.Deserialize<SyncJournalEntry>(line, SyncCanonical.JsonOptions);
                    if (parsed == null || string.IsNullOrWhiteSpace(parsed.TxId) || string.IsNullOrWhiteSpace(parsed.EntryChecksum))
                        throw new InvalidDataException("日志条目缺少必要字段");
                    var expected = SyncCanonical.ComputeJournalChecksum(parsed);
                    if (!string.Equals(expected, parsed.EntryChecksum, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("日志条目校验和不匹配");

                    if (!latestByTx.ContainsKey(parsed.TxId))
                        order.Add(parsed.TxId);
                    latestByTx[parsed.TxId] = parsed;
                }
                catch (Exception error) when (error is JsonException or InvalidDataException)
                {
                    hasCorruptTail = true;
                    corruptLines.Add($"[line {i + 1}] {error.Message}: {line}");
                }
            }

            if (hasCorruptTail && corruptLines.Count > 0)
            {
                Directory.CreateDirectory(_quarantineDir);
                quarantinePath = Path.Combine(_quarantineDir, $"journal-corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}.txt");
                File.WriteAllLines(quarantinePath, corruptLines, new UTF8Encoding(false));
            }

            var materialized = new List<SyncJournalEntry>();
            var pendingMaterialize = new List<SyncJournalEntry>();
            var discardedPrepared = 0;

            foreach (var txId in order)
            {
                var entry = latestByTx[txId];
                switch (entry.State)
                {
                    case JournalEntryState.Materialized:
                        materialized.Add(entry);
                        break;
                    case JournalEntryState.Committed:
                        pendingMaterialize.Add(entry);
                        break;
                    case JournalEntryState.Prepared:
                        discardedPrepared++;
                        break;
                }
            }

            return new([.. materialized], [.. pendingMaterialize], discardedPrepared, hasCorruptTail, quarantinePath);
        }
    }

    public bool HasUnmaterializedCommit()
    {
        var report = Recover();
        return report.PendingMaterializeEntries.Length > 0;
    }

    public void MarkMaterialized(SyncJournalEntry committedEntry)
    {
        Append(committedEntry with
        {
            State = JournalEntryState.Materialized,
            CreatedAt = DateTimeOffset.UtcNow
        });
    }
}
