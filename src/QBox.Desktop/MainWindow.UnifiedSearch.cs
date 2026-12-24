using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QBox.Core.Clipboard;
using QBox.Core.Matching;
using QBox.Core.Notes;
using QBox.Core.Search;
using QBox.Windows.Clipboard;

namespace QBox.Desktop;

public partial class MainWindow
{
    private SearchSourceKind _searchSource = SearchSourceKind.FilesAndApps;
    private readonly Dictionary<SearchSourceKind, string?> _sourceSelectionIds = new();
    private bool _updatingSourceUi;

    private void UpdateSourceBarVisibility()
    {
        if (SourceBar == null) return;
        var show = _searchSource != SearchSourceKind.FilesAndApps ||
                   QueryBox.Text.Length > 0 ||
                   _chrome.Kind == SearchChromeKind.Full;
        SourceBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SourceResetBtn.Visibility = _searchSource != SearchSourceKind.FilesAndApps
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ResetSearchSourceToDefault()
    {
        if (_searchSource == SearchSourceKind.FilesAndApps)
        {
            UpdateSourceBarVisibility();
            return;
        }
        _searchSource = SearchSourceKind.FilesAndApps;
        SyncSourceRadioButtons();
        UpdateSourceBarVisibility();
    }

    private void SyncSourceRadioButtons()
    {
        _updatingSourceUi = true;
        try
        {
            SourceFilesBtn.IsChecked = _searchSource == SearchSourceKind.FilesAndApps;
            SourceClipboardBtn.IsChecked = _searchSource == SearchSourceKind.Clipboard;
            SourceNotesBtn.IsChecked = _searchSource == SearchSourceKind.Notes;
            SourceCommandsBtn.IsChecked = _searchSource == SearchSourceKind.Commands;
        }
        finally { _updatingSourceUi = false; }
    }

    private async void OnSearchSourceChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingSourceUi || !_loaded || _quitting) return;
        if (sender is not RadioButton { Tag: string tag } || !Enum.TryParse<SearchSourceKind>(tag, out var next))
            return;
        await SwitchSearchSourceAsync(next);
    }

    private async void OnResetSearchSourceClick(object sender, RoutedEventArgs e) =>
        await SwitchSearchSourceAsync(SearchSourceKind.FilesAndApps);

    private async Task SwitchSearchSourceAsync(SearchSourceKind next)
    {
        if (_resultActionPopup != null) _resultActionPopup.IsOpen = false;
        if (Results.SelectedItem is ResultRow current)
            _sourceSelectionIds[_searchSource] = current.Hit.Candidate.Id;

        _searchSource = next;
        _selectionId = _sourceSelectionIds.GetValueOrDefault(next);
        SyncSourceRadioButtons();
        UpdateSourceBarVisibility();
        _queries.Cancel();
        await SearchAsync();
        FocusQueryBox();
    }

    private async Task SearchUnifiedSourceAsync(string query, SearchSourceKind source, long version, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        var items = new List<SearchHit>();
        string? emptyMessage = null;
        try
        {
            if (source == SearchSourceKind.Clipboard)
            {
                if (_clipboard == null)
                {
                    emptyMessage = "剪贴板服务未启用";
                }
                else
                {
                    var entries = await _clipboard.QueryAsync(query, ClipboardFilterKind.All, 80, token);
                    foreach (var entry in entries)
                    {
                        var candidate = new SearchCandidate(
                            "clip:" + entry.Id,
                            string.IsNullOrWhiteSpace(entry.Summary) ? "（空摘要）" : entry.Summary,
                            entry.Id,
                            SearchItemKind.File);
                        items.Add(new SearchHit(candidate, new MatchResult(true, 100, []), RankGroup.Ordinary, default));
                    }
                    if (items.Count == 0) emptyMessage = "未找到匹配的剪贴板记录";
                }
            }
            else if (source == SearchSourceKind.Notes)
            {
                if (_notes == null)
                {
                    emptyMessage = "速记服务未启用";
                }
                else
                {
                    // 捕获查询开始时的存储目录，避免切换速记库后旧结果仍可被打开。
                    var storageDir = _notes.StorageDirectory;
                    var cards = await Task.Run(() => _notes.Query(new NoteQuery(Text: query)), token);
                    if (_notes.StorageDirectory != storageDir) return;
                    foreach (var card in cards.Take(80))
                    {
                        var firstLine = card.Content.Replace('\r', ' ').Replace('\n', ' ').Trim();
                        var title = !string.IsNullOrWhiteSpace(firstLine)
                            ? (firstLine.Length > 80 ? firstLine[..80] : firstLine)
                            : (!string.IsNullOrWhiteSpace(card.SourceTitle) ? card.SourceTitle : "（无标题速记）");
                        var candidate = new SearchCandidate(
                            "note:" + card.Id,
                            string.IsNullOrWhiteSpace(title) ? "（无标题速记）" : title,
                            storageDir + "|" + card.Id,
                            SearchItemKind.File);
                        items.Add(new SearchHit(candidate, new MatchResult(true, 100, []), RankGroup.Ordinary, default));
                    }
                    if (items.Count == 0) emptyMessage = "未找到匹配的速记卡片";
                }
            }
            else
            {
                emptyMessage = "将在下一步接入工具命令检索";
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error)
        {
            _store.Log(error);
            emptyMessage = "查询失败：" + error.Message;
        }

        if (version != _inputVersion || token.IsCancellationRequested || source != _searchSource) return;
        _resultVersion = version;
        _resultQuery = query;
        _searchElapsed = Stopwatch.GetElapsedTime(started);
        _total = items.Count;
        var placeholder = (ImageSource)FindResource("FileIcon");
        _rows = items.Select((hit, i) => new ResultRow(hit, i, placeholder, _settings.ResultShortcuts)).ToArray();
        _searching = false;
        _silentRefresh = false;
        PublishSearchRows();
        EmptyPanel.Visibility = _rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_rows.Length == 0) SetEmpty(emptyMessage ?? "无匹配结果", "可切换来源或清空关键词返回默认搜索。", false);
        if (_chrome.Kind != SearchChromeKind.Compact) ApplyChrome();
        RefreshStatus();
    }

    private bool IsUnifiedCandidate(SearchCandidate candidate) =>
        candidate.Id.StartsWith("clip:", StringComparison.Ordinal) ||
        candidate.Id.StartsWith("note:", StringComparison.Ordinal) ||
        candidate.Id.StartsWith("cmd:", StringComparison.Ordinal);

    private List<ResultActionItem>? TryBuildUnifiedResultActions(SearchCandidate candidate)
    {
        if (candidate.Id.StartsWith("clip:", StringComparison.Ordinal))
        {
            var entryId = candidate.Target;
            var entry = _clipboard?.Store.FindById(entryId);
            var actions = new List<ResultActionItem>(4)
            {
                new("复制到剪贴板 (Enter)", entry != null, () => CopyUnifiedClipboardEntry(entryId, plain: false))
            };
            if (entry != null && NativeClipboard.CanWriteAsPlainText(entry))
                actions.Add(new("纯文本复制", true, () => CopyUnifiedClipboardEntry(entryId, plain: true)));
            actions.Add(new("打开剪贴板工作台", _clipboard != null, () => ExpandClipboardToWorkbench("", ClipboardFilterKind.All, entryId), SeparatorBefore: true));
            return actions;
        }
        if (candidate.Id.StartsWith("note:", StringComparison.Ordinal))
        {
            var (storageDir, cardId) = SplitNoteTarget(candidate.Target);
            var valid = _notes != null && _notes.StorageDirectory == storageDir;
            return
            [
                new("打开速记卡片 (Enter)", valid, () => OpenUnifiedNoteCard(storageDir, cardId)),
                new("复制速记正文", valid, () => CopyUnifiedNoteContent(storageDir, cardId))
            ];
        }
        return null;
    }

    private bool TryActivateUnifiedCandidate(SearchCandidate candidate)
    {
        if (candidate.Id.StartsWith("clip:", StringComparison.Ordinal))
        {
            CopyUnifiedClipboardEntry(candidate.Target, plain: false);
            return true;
        }
        if (candidate.Id.StartsWith("note:", StringComparison.Ordinal))
        {
            var (storageDir, cardId) = SplitNoteTarget(candidate.Target);
            OpenUnifiedNoteCard(storageDir, cardId);
            return true;
        }
        return false;
    }

    private void CopyUnifiedClipboardEntry(string entryId, bool plain)
    {
        var entry = _clipboard?.Store.FindById(entryId);
        if (entry == null)
        {
            _notice = "该条剪贴板记录已删除";
            RefreshStatus();
            return;
        }
        if (_clipboard!.TryCopyToClipboard(entry, plain, out _))
            _notice = plain ? "已纯文本复制剪贴板条目" : "已复制剪贴板条目";
        else
            _notice = "无法写入系统剪贴板";
        RefreshStatus();
    }

    private void OpenUnifiedNoteCard(string storageDir, string cardId)
    {
        if (_notes == null || _notes.StorageDirectory != storageDir)
        {
            _notice = "速记库已切换，请重新搜索";
            RefreshStatus();
            return;
        }
        var exists = _notes.Query(new NoteQuery()).Any(c => c.Id == cardId);
        if (!exists)
        {
            _notice = "该条速记卡片已删除";
            RefreshStatus();
            return;
        }
        ExpandNotesToWorkbench();
    }

    private void CopyUnifiedNoteContent(string storageDir, string cardId)
    {
        if (_notes == null || _notes.StorageDirectory != storageDir)
        {
            _notice = "速记库已切换，请重新搜索";
            RefreshStatus();
            return;
        }
        var card = _notes.Query(new NoteQuery()).FirstOrDefault(c => c.Id == cardId);
        if (card == null)
        {
            _notice = "该条速记卡片已删除";
            RefreshStatus();
            return;
        }
        CopyTextNotice(card.Content, "已复制速记正文");
    }

    private static (string StorageDir, string CardId) SplitNoteTarget(string target)
    {
        var idx = target.LastIndexOf('|');
        return idx < 0 ? ("", target) : (target[..idx], target[(idx + 1)..]);
    }
}
