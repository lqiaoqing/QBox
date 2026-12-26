namespace QBox.Core.Clipboard;

/// <summary>
/// 连续粘贴队列排序模式：默认按用户选择顺序，也可切换为按复制时间顺序。
/// </summary>
public enum ClipboardQueueOrderMode
{
    SelectionOrder = 0,
    CopyTimeOrder = 1
}

/// <summary>
/// 管理剪贴板连续粘贴队列状态；粘贴失败时保持当前索引不自动跳项或重发。
/// </summary>
public sealed class ClipboardPasteQueue
{
    private readonly List<string> _selectionOrder = [];
    private readonly List<string> _activeOrder = [];
    private ClipboardQueueOrderMode _orderMode = ClipboardQueueOrderMode.SelectionOrder;

    public IReadOnlyList<string> EntryIds => _activeOrder;
    public ClipboardQueueOrderMode OrderMode => _orderMode;
    public bool IsActive => _activeOrder.Count > 0;
    public int RemainingCount => _activeOrder.Count;
    public string? CurrentEntryId => _activeOrder.Count > 0 ? _activeOrder[0] : null;

    public bool Contains(string entryId) =>
        !string.IsNullOrEmpty(entryId) && _selectionOrder.Contains(entryId, StringComparer.Ordinal);

    public bool ToggleEnqueue(string entryId, Func<string, DateTimeOffset>? getTimestamp = null)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return false;
        var existing = _selectionOrder.IndexOf(entryId);
        bool added;
        if (existing >= 0)
        {
            _selectionOrder.RemoveAt(existing);
            added = false;
        }
        else
        {
            _selectionOrder.Add(entryId);
            added = true;
        }
        RebuildOrder(getTimestamp);
        return added;
    }

    public void SetOrderMode(ClipboardQueueOrderMode mode, Func<string, DateTimeOffset>? getTimestamp = null)
    {
        _orderMode = mode;
        RebuildOrder(getTimestamp);
    }

    public void AdvanceOnSuccess() => RemoveCurrentAndAdvance();

    public void SkipCurrent() => RemoveCurrentAndAdvance();

    private void RemoveCurrentAndAdvance()
    {
        if (_activeOrder.Count == 0) return;
        var doneId = _activeOrder[0];
        _activeOrder.RemoveAt(0);
        _selectionOrder.Remove(doneId);
    }

    public void Clear()
    {
        _selectionOrder.Clear();
        _activeOrder.Clear();
    }

    /// <summary>
    /// 预检可合并的纯文本内容并列出无法合并的条目 ID，避免静默跳过图片或无效项。
    /// </summary>
    public (string MergedText, string[] SkippedIds) InspectMerge(Func<string, string?> readText, string separator)
    {
        ArgumentNullException.ThrowIfNull(readText);
        var sep = separator ?? Environment.NewLine;
        var parts = new List<string>(_activeOrder.Count);
        var skipped = new List<string>();
        foreach (var id in _activeOrder)
        {
            var text = readText(id);
            if (!string.IsNullOrEmpty(text)) parts.Add(text);
            else skipped.Add(id);
        }
        return (string.Join(sep, parts), skipped.ToArray());
    }

    private void RebuildOrder(Func<string, DateTimeOffset>? getTimestamp)
    {
        _activeOrder.Clear();
        if (_orderMode == ClipboardQueueOrderMode.CopyTimeOrder && getTimestamp != null)
            _activeOrder.AddRange(_selectionOrder.OrderBy(getTimestamp));
        else
            _activeOrder.AddRange(_selectionOrder);
    }
}
