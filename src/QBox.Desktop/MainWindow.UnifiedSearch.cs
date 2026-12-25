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
    private SearchSourceKind _resultSource = SearchSourceKind.FilesAndApps;
    private readonly Dictionary<SearchSourceKind, string?> _sourceSelectionIds = new();
    private bool _updatingSourceUi;

    private void UpdateSourceBarVisibility()
    {
        if (SourceBar == null) return;
        var show = _page == "Search" &&
                   (_searchSource != SearchSourceKind.FilesAndApps ||
                    QueryBox.Text.Length > 0 ||
                    _chrome.Kind == SearchChromeKind.Full);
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
            if (SourceSelector == null) return;
            var targetTag = _searchSource.ToString();
            for (var i = 0; i < SourceSelector.Items.Count; i++)
            {
                if (SourceSelector.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Tag as string, targetTag, StringComparison.Ordinal))
                {
                    SourceSelector.SelectedIndex = i;
                    break;
                }
            }
        }
        finally { _updatingSourceUi = false; }
    }

    private async void OnSearchSourceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingSourceUi || !_loaded || _quitting) return;
        if (SourceSelector?.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !Enum.TryParse<SearchSourceKind>(tag, out var next))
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
                var pinned = _settings.PinnedToolCommands;
                var cmds = ToolCommandCatalog.Search(query, pinned);
                var pinnedSet = pinned is { Length: > 0 } ? new HashSet<string>(pinned, StringComparer.Ordinal) : null;
                foreach (var cmd in cmds)
                {
                    var displayTitle = cmd.Id == "desktop-organize"
                        ? (DesktopOrganization.ArrangementActive ? "恢复桌面（退出桌面整理）" : "一键整理桌面")
                        : cmd.Title;
                    var label = pinnedSet != null && pinnedSet.Contains(cmd.Id) ? $"★ {displayTitle}" : displayTitle;
                    var candidate = new SearchCandidate(
                        "cmd:" + cmd.Id,
                        label,
                        cmd.Id,
                        SearchItemKind.Application);
                    items.Add(new SearchHit(candidate, new MatchResult(true, 100, []), RankGroup.Ordinary, default));
                }
                if (items.Count == 0) emptyMessage = "未找到匹配的工具命令";
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error)
        {
            _store.Log(error);
            emptyMessage = "查询失败：" + error.Message;
        }

        if (version != _inputVersion || token.IsCancellationRequested || source != _searchSource) return;
        _resultSource = source;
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

    private void CopyUnifiedCandidate(SearchCandidate candidate)
    {
        if (candidate.Id.StartsWith("clip:", StringComparison.Ordinal))
            CopyUnifiedClipboardEntry(candidate.Target, plain: false);
        else if (candidate.Id.StartsWith("note:", StringComparison.Ordinal))
        {
            var (storageDir, cardId) = SplitNoteTarget(candidate.Target);
            CopyUnifiedNoteContent(storageDir, cardId);
        }
        else if (candidate.Id.StartsWith("cmd:", StringComparison.Ordinal))
            CopyTextNotice(candidate.Name, "已复制命令名称");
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
        if (candidate.Id.StartsWith("cmd:", StringComparison.Ordinal))
        {
            var cmdId = candidate.Target;
            var registered = ToolCommandCatalog.IsRegistered(cmdId);
            var isPinned = _settings.PinnedToolCommands?.Contains(cmdId, StringComparer.Ordinal) == true;
            return
            [
                new("运行工具命令 (Enter)", registered, () => ExecuteToolCommand(cmdId)),
                new(isPinned ? "取消固定常用" : "固定为常用", registered, () => TogglePinToolCommand(cmdId))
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
        if (candidate.Id.StartsWith("cmd:", StringComparison.Ordinal))
        {
            ExecuteToolCommand(candidate.Target);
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
        ExpandNotesToWorkbench(cardId);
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

    private void ExecuteToolCommand(string commandId)
    {
        if (!ToolCommandCatalog.IsRegistered(commandId))
        {
            _notice = "未注册的工具命令，已拒绝执行";
            RefreshStatus();
            return;
        }
        switch (commandId)
        {
            case "capture":
                if (_capture == null) { _notice = "截图服务不可用"; RefreshStatus(); return; }
                _capture.StartCapture();
                break;
            case "pin-clipboard":
                if (_capture == null) { _notice = "贴图服务不可用"; RefreshStatus(); return; }
                _capture.PinFromClipboard();
                break;
            case "clipboard":
                if (_clipboard == null) { _notice = "剪贴板服务不可用"; RefreshStatus(); return; }
                ToggleClipboard();
                break;
            case "translate":
                OpenTranslateWithText("");
                break;
            case "notes":
                if (_notes == null) { _notice = "速记服务不可用"; RefreshStatus(); return; }
                ToggleNotes();
                break;
            case "desktop-organize":
                if (_desktopOrganizer == null) { _notice = "桌面整理服务不可用"; RefreshStatus(); return; }
                _desktopOrganizer.ToggleArrangement();
                break;
            case "settings":
                ExpandSettingsToWorkbench();
                break;
        }
    }

    private void TogglePinToolCommand(string commandId)
    {
        if (!ToolCommandCatalog.IsRegistered(commandId)) return;
        var current = (_settings.PinnedToolCommands ?? []).ToList();
        if (!current.Remove(commandId)) current.Insert(0, commandId);
        var next = _settings with { PinnedToolCommands = current.ToArray() };
        try { _store.Save(next); }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        {
            _store.Log(error);
            _notice = "常用命令收藏保存失败，请重试";
            RefreshStatus();
            return;
        }
        _settings = next;
        _ = SearchAsync();
    }

    private void ExpandSettingsToWorkbench()
    {
        var wasVisible = IsVisible;
        if (!wasVisible) { _chrome.ShowFromHidden(); Show(); }
        _chrome.TryExpandToFull();
        SetPage("Settings");
        ApplyChromeAfterKindChange();
        if (!wasVisible) PlaceWindow(true);
        WindowState = WindowState.Normal;
        ActivateWindow();
    }

    private static (string StorageDir, string CardId) SplitNoteTarget(string target)
    {
        var idx = target.LastIndexOf('|');
        return idx < 0 ? ("", target) : (target[..idx], target[(idx + 1)..]);
    }
}
