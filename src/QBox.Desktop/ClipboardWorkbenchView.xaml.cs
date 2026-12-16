using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using QBox.Core.Clipboard;
using QBox.Core.Search;

namespace QBox.Desktop;

/// <summary>
/// 工作台剪贴板视图：提供双栏卡片布局、胶囊筛选、富信息行及完整详情编辑管理。
/// </summary>
public partial class ClipboardWorkbenchView : UserControl
{
    private readonly ClipboardService _service;
    private readonly Action _openQuickPanel;
    private readonly Action<string> _openTranslation;
    private readonly Action<string?, string, byte[]?>? _saveToNotes;
    private readonly Action<string, string, string> _syncState;
    private string _searchText;
    private string _filterLabel;
    private string _selectedId;
    private bool _updatingList;
    private string _loadedEditorText = "";
    private readonly LatestQueryGate _queries = new();
    private ClipboardEntry? _editing;
    private bool _detached;

    internal ClipboardWorkbenchView(
        ClipboardService service,
        string initialSearch,
        string initialFilter,
        string initialSelectedId,
        string hotkeyDisplay,
        Action openQuickPanel,
        Action<string, string, string> syncState,
        Action<string> openTranslation,
        Action<string?, string, byte[]?>? saveToNotes = null)
    {
        _service = service;
        _searchText = initialSearch;
        _filterLabel = initialFilter;
        _selectedId = initialSelectedId;
        _openQuickPanel = openQuickPanel;
        _syncState = syncState;
        _openTranslation = openTranslation;
        _saveToNotes = saveToNotes;

        InitializeComponent();
        QuickPanelBtn.Content = hotkeyDisplay == "已禁用" ? "快捷面板" : $"快捷面板 ({hotkeyDisplay})";

        SearchBox.Text = _searchText;
        (initialFilter switch
        {
            "文字" => FilterText,
            "图片" => FilterImage,
            "文件" => FilterFiles,
            "置顶" => FilterPinned,
            _ => FilterAll
        }).IsChecked = true;

        _service.Changed += OnServiceChanged;
        RefreshList();
    }

    public void Detach()
    {
        RememberDraft();
        _detached = true;
        _queries.Dispose();
        _service.Changed -= OnServiceChanged;
    }

    private void OnServiceChanged()
    {
        Dispatcher.BeginInvoke(RefreshList);
    }

    private async void RefreshList()
    {
        if (_detached) return;
        using var request = _queries.Begin();
        var filterKind = _filterLabel switch
        {
            "文字" => ClipboardFilterKind.Text,
            "图片" => ClipboardFilterKind.Image,
            "文件" => ClipboardFilterKind.Files,
            _ => ClipboardFilterKind.All
        };

        IReadOnlyList<ClipboardEntry> raw;
        HistoryList.IsEnabled = false;
        try { raw = await _service.QueryAsync(_searchText, filterKind, 300, request.Token); }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { return; }
        if (!_queries.IsCurrent(request)) return;
        HistoryList.IsEnabled = true;
        if (_filterLabel == "置顶")
            raw = raw.Where(e => e.IsPinned).ToArray();

        var lastPinnedIndex = -1;
        for (var i = 0; i < raw.Count; i++)
        {
            if (raw[i].IsPinned) lastPinnedIndex = i;
            else break;
        }
        var hasUnpinned = lastPinnedIndex >= 0 && lastPinnedIndex < raw.Count - 1;

        var rows = raw.Select((entry, i) =>
        {
            var row = new ClipboardItemRow(entry, i, hasUnpinned && i == lastPinnedIndex);
            if (entry.Kind == ClipboardEntryKind.Image && _service.TryGetCachedThumbnail(entry.Id, out var cached) && cached != null)
            {
                row.Thumbnail = cached;
                row.TryMarkThumbnailRequested();
            }
            return row;
        }).ToArray();

        _updatingList = true;
        try
        {
            HistoryList.ItemsSource = rows;
            EmptyListHint.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var selected = rows.FirstOrDefault(r => r.Id == _selectedId) ?? rows.FirstOrDefault();
            HistoryList.SelectedItem = selected;
            ShowDetail(selected);
        }
        finally
        {
            _updatingList = false;
        }
    }

    private void RememberDraft()
    {
        if (_editing is not { } entry) return;
        if (DetailEditor.Text == _loadedEditorText) _service.Drafts.Remove(entry.Id);
        else _service.Drafts.AddOrUpdate(entry.Id, new(DetailEditor.Text, DetailEditor.SelectionStart, DetailEditor.SelectionLength));
    }

    private void ShowDetail(ClipboardItemRow? row)
    {
        // 同一条目的元数据更新不重写 TextBox，保留输入法组合、光标、选区和撤销栈。
        var keepEditor = _editing != null && row?.Id == _editing.Id &&
            (row.Entry.Hash == _editing.Hash || DetailEditor.Text != _loadedEditorText);
        if (!keepEditor)
        {
            RememberDraft();
            _editing = row?.CanEdit == true ? row.Entry : null;
        }
        ActionNotice.Text = "";
        TranslateBtn.Visibility = row?.CanEdit == true ? Visibility.Visible : Visibility.Collapsed;
        if (row == null)
        {
            _selectedId = "";
            DetailMeta.Text = "暂无选中的剪贴板记录";
            EditorSurface.Visibility = Visibility.Collapsed;
            ImageSurface.Visibility = Visibility.Collapsed;
            EmptyDetailHint.Visibility = Visibility.Visible;
            DetailImage.Source = null;
            CopyBtn.IsEnabled = PlainCopyBtn.IsEnabled = SaveEditBtn.IsEnabled = PinToggleBtn.IsEnabled = DetailMoreBtn.IsEnabled = false;
            OpenFolderBtn.Visibility = Visibility.Collapsed;
            SyncHostState();
            return;
        }

        _selectedId = row.Id;
        var entry = row.Entry;
        DetailMeta.Text = $"{row.TypeBadge} · {row.MetaText} · {entry.ByteSize:N0} 字节";
        EmptyDetailHint.Visibility = Visibility.Collapsed;
        CopyBtn.IsEnabled = PinToggleBtn.IsEnabled = DetailMoreBtn.IsEnabled = true;
        PinToggleBtn.Content = entry.IsPinned ? "取消置顶" : "置顶";

        if (entry.Kind == ClipboardEntryKind.Image)
        {
            EditorSurface.Visibility = Visibility.Collapsed;
            DetailImage.Source = _service.LoadFullImage(entry);
            ImageSurface.Visibility = DetailImage.Source != null ? Visibility.Visible : Visibility.Collapsed;
            PlainCopyBtn.Visibility = Visibility.Collapsed;
            SaveEditBtn.Visibility = Visibility.Collapsed;
            OpenFolderBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            ImageSurface.Visibility = Visibility.Collapsed;
            DetailImage.Source = null;
            if (!keepEditor)
            {
                _loadedEditorText = _service.Store.ReadText(entry);
                _service.Drafts.TryGetValue(entry.Id, out var draft);
                DetailEditor.Text = draft?.Text ?? _loadedEditorText;
                if (draft != null) DetailEditor.Select(draft.Start, draft.Length);
            }
            DetailEditor.IsReadOnly = entry.Kind == ClipboardEntryKind.Files;
            EditorSurface.Visibility = Visibility.Visible;
            PlainCopyBtn.Visibility = Visibility.Visible;
            PlainCopyBtn.IsEnabled = true;
            SaveEditBtn.Visibility = entry.Kind is ClipboardEntryKind.Text or ClipboardEntryKind.Html ? Visibility.Visible : Visibility.Collapsed;
            SaveEditBtn.IsEnabled = _editing != null && DetailEditor.Text != _loadedEditorText;
            OpenFolderBtn.Visibility = entry.Kind == ClipboardEntryKind.Files && entry.Files is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        }
        SyncHostState();
    }

    private void SyncHostState() => _syncState(_searchText, _filterLabel, _selectedId);

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingList) return;
        ShowDetail(HistoryList.SelectedItem as ClipboardItemRow);
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _searchText = SearchBox.Text;
        SyncHostState();
        RefreshList();
    }

    private void OnFilterChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton { Tag: string tag }) return;
        _filterLabel = tag;
        SyncHostState();
        RefreshList();
    }

    private void OnEditorTextChanged(object sender, TextChangedEventArgs e)
    {
        if (SaveEditBtn.Visibility == Visibility.Visible)
            SaveEditBtn.IsEnabled = !string.Equals(DetailEditor.Text, _loadedEditorText, StringComparison.Ordinal);
    }

    private void OnRowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardItemRow row }) RequestThumbnail(row);
    }

    private void OnRowDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is ClipboardItemRow row) RequestThumbnail(row);
    }

    private void RequestThumbnail(ClipboardItemRow row)
    {
        if (!row.IsImage || !row.TryMarkThumbnailRequested()) return;
        _service.LoadThumbnailAsync(row.Entry, image =>
        {
            if (image != null) row.Thumbnail = image;
        });
    }

    private void OnOpenQuickClick(object sender, RoutedEventArgs e) => _openQuickPanel();

    private void OnClearUnpinnedClick(object sender, RoutedEventArgs e)
    {
        var unpinnedCount = _service.Store.Query(null, ClipboardFilterKind.All, 5000).Count(entry => !entry.IsPinned);
        if (unpinnedCount == 0)
        {
            ActionNotice.Text = "暂无可清空的未置顶记录";
            return;
        }
        // 高危操作强制二次确认且默认焦点停在“否”，避免误按回车或空格清空历史。
        var confirm = MessageBox.Show(
            Window.GetWindow(this),
            $"将永久删除 {unpinnedCount} 条未置顶剪贴板记录（置顶条目会保留），确定继续吗？",
            "确认清空未置顶",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm == MessageBoxResult.Yes)
            _service.ClearUnpinned();
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (CopyVisible(false))
            ActionNotice.Text = "已复制";
    }

    private bool CopyVisible(bool plain)
    {
        if (_service.Store.FindById(_selectedId) is not { } entry) return false;
        // 编辑后的正文不再对应原来的富文本载荷，复制草稿时只发送当前文字。
        if (_editing?.Id == entry.Id && (DetailEditor.Text != _loadedEditorText || _editing.Hash != entry.Hash))
            entry = entry with { Kind = ClipboardEntryKind.Text, InlineText = DetailEditor.Text, TextBlobName = null, PayloadBlobName = null };
        return _service.CopyToClipboard(entry, plain);
    }

    private void OnPlainCopyClick(object sender, RoutedEventArgs e)
    {
        if (CopyVisible(true))
            ActionNotice.Text = "已按纯文本复制";
    }

    private void OnTranslateClick(object sender, RoutedEventArgs e)
    {
        var entry = _service.Store.FindById(_selectedId);
        if (entry?.Kind is not (ClipboardEntryKind.Text or ClipboardEntryKind.Html)) return;
        var text = DetailEditor.Text;
        if (!string.IsNullOrWhiteSpace(text)) _openTranslation(text);
    }

    private void OnSaveToNotesClick(object sender, RoutedEventArgs e)
    {
        if (_saveToNotes == null) return;
        var entry = _service.Store.FindById(_selectedId);
        if (entry == null) return;
        if (entry.Kind == ClipboardEntryKind.Image)
        {
            var path = _service.Store.GetImageBlobPath(entry);
            var bytes = path != null ? System.IO.File.ReadAllBytes(path) : null;
            if (bytes is { Length: > 0 })
            {
                _saveToNotes(entry.Summary, "来自剪贴板", bytes);
                ActionNotice.Text = "已存入速记";
            }
            return;
        }
        var text = entry.Kind is ClipboardEntryKind.Text or ClipboardEntryKind.Html ? DetailEditor.Text : _service.Store.ReadText(entry);
        if (string.IsNullOrWhiteSpace(text)) return;
        _saveToNotes(text, "来自剪贴板", null);
        ActionNotice.Text = "已存入速记";
    }

    private void OnSaveEditClick(object sender, RoutedEventArgs e)
    {
        if (_service.UpdateText(_selectedId, DetailEditor.Text) is { } saved)
        {
            _editing = saved;
            _service.Drafts.Remove(saved.Id);
            _loadedEditorText = DetailEditor.Text;
            SaveEditBtn.IsEnabled = false;
            ActionNotice.Text = "已保存修改";
        }
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (_service.Store.FindById(_selectedId) is not { Kind: ClipboardEntryKind.Files, Files: { Length: > 0 } files }) return;
        var first = files[0];
        var folder = Directory.Exists(first) ? first : Path.GetDirectoryName(first);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
        try { using var p = Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true }); }
        catch { ActionNotice.Text = "无法打开目录"; }
    }

    private void OnPinToggleClick(object sender, RoutedEventArgs e) => _service.TogglePin(_selectedId);

    private void OnDeleteClick(object sender, RoutedEventArgs e) => _service.Delete(_selectedId);

    private void OnItemDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (HistoryList.SelectedItem is ClipboardItemRow && CopyVisible(false))
            ActionNotice.Text = "已复制";
    }

    private void OnRowPinClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardItemRow row })
        {
            _selectedId = row.Id;
            _service.TogglePin(row.Id);
        }
    }

    private void OnRowMoveUpClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardItemRow row })
        {
            _selectedId = row.Id;
            _service.MoveUp(row.Id);
        }
    }

    private void OnRowMoveDownClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardItemRow row })
        {
            _selectedId = row.Id;
            _service.MoveDown(row.Id);
        }
    }

    private void OnContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 窄窗将预览放到列表下方，防止固定的双栏最小宽度把操作区推出窗口。
        var stacked = WorkbenchScroll.ActualWidth < 580;
        ContentCard.MinHeight = stacked ? 480 : 0;
        ListColumn.Width = stacked ? new GridLength(1, GridUnitType.Star) : new GridLength(1.15, GridUnitType.Star);
        DividerColumn.Width = new GridLength(stacked ? 0 : 1);
        PreviewColumn.Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        DividerRow.Height = new GridLength(stacked ? 1 : 0);
        PreviewRow.Height = stacked ? new GridLength(1.25, GridUnitType.Star) : new GridLength(0);
        Grid.SetRow(ContentDivider, stacked ? 1 : 0);
        Grid.SetColumn(ContentDivider, stacked ? 0 : 1);
        Grid.SetRow(PreviewArea, stacked ? 2 : 0);
        Grid.SetColumn(PreviewArea, stacked ? 0 : 2);
    }

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } context } button) return;
        context.PlacementTarget = button;
        context.IsOpen = true;
    }

    private void OnViewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
            return;
        }
        if (modifiers == ModifierKeys.Control && e.Key == Key.P && !string.IsNullOrEmpty(_selectedId))
        {
            _service.TogglePin(_selectedId);
            e.Handled = true;
            return;
        }
        if (modifiers == ModifierKeys.Control && e.Key == Key.S && SaveEditBtn.IsEnabled)
        {
            OnSaveEditClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }
}
