using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QBox.Core.Search;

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
        if (version != _inputVersion || token.IsCancellationRequested) return;
        await Task.CompletedTask;
        _resultVersion = version;
        _resultQuery = query;
        _searchElapsed = Stopwatch.GetElapsedTime(started);
        _total = 0;
        _rows = [];
        _searching = false;
        _silentRefresh = false;
        PublishSearchRows();
        EmptyPanel.Visibility = Visibility.Visible;
        var label = source switch
        {
            SearchSourceKind.Clipboard => "剪贴板历史",
            SearchSourceKind.Notes => "速记卡片",
            SearchSourceKind.Commands => "工具命令",
            _ => "文件与应用"
        };
        SetEmpty($"已切换至「{label}」", "将在下一步接入该来源的实时检索与专属动作。", false);
        RefreshStatus();
    }
}
