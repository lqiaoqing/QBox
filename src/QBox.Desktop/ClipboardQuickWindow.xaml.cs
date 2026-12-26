using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using QBox.Core.Clipboard;
using QBox.Core.Search;
using QBox.Windows.Clipboard;

namespace QBox.Desktop;

/// <summary>
/// 独立剪贴板快捷浮窗：靠近光标/输入点弹出，支持模糊筛选、行内管理、快速预览/编辑与一键粘贴回原窗口。
/// </summary>
public partial class ClipboardQuickWindow : Window
{
    private const int WmActivate = 0x0006;
    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;
    private readonly ClipboardService _service;
    private readonly Action<string, ClipboardFilterKind, string?> _expandToWorkbench;
    private readonly Action<string> _openTranslation;
    private readonly Action<string?, string, byte[]?>? _saveToNotes;
    private readonly MouseHookCallback _mouseCallback;
    private ClipboardFilterKind _filter = ClipboardFilterKind.All;
    private ClipboardTargetPaster.TargetAnchor _target;
    private HwndSource? _hwndSource;
    private nint _mouseHook;
    private bool _dragging, _closing, _suppressHideOnDeactivate, _stayOpen, _contextMenuOpen;
    private bool _hidingForPaste, _pasteInFlight;
    private nint _queueTargetWindow;
    private bool _queuePausedOnTargetChange;
    private string? _selectedId, _editingId;
    private readonly LatestQueryGate _queries = new();
    private readonly ClipboardPasteQueue _pasteQueue = new();
    private (int Index, bool Plain)? _pendingPaste;
    private int _pasteGeneration;

    internal ClipboardQuickWindow(
        ClipboardService service,
        Action<string, ClipboardFilterKind, string?> expandToWorkbench,
        Action<string> openTranslation,
        Action<string?, string, byte[]?>? saveToNotes = null)
    {
        _service = service;
        _expandToWorkbench = expandToWorkbench;
        _openTranslation = openTranslation;
        _saveToNotes = saveToNotes;
        _mouseCallback = OnGlobalMouse;
        InitializeComponent();
        IsVisibleChanged += OnVisibilityChanged;
        _service.Changed += OnServiceChanged;
    }

    public void ShowAtTarget()
    {
        var newTarget = ClipboardTargetPaster.CaptureTarget();
        var queueTargetChanged = _pasteQueue.IsActive && _queueTargetWindow != 0 && newTarget.WindowHandle != _queueTargetWindow;
        System.Threading.Interlocked.Increment(ref _pasteGeneration);
        var cursor = System.Windows.Forms.Cursor.Position;
        _target = newTarget;
        if (!_pasteQueue.IsActive)
        {
            _queueTargetWindow = newTarget.WindowHandle;
            _queuePausedOnTargetChange = false;
        }
        else if (queueTargetChanged)
        {
            _queuePausedOnTargetChange = true;
        }
        CloseOverlay();
        SearchBox.Text = "";
        _filter = ClipboardFilterKind.All;
        FilterAll.IsChecked = true;
        _selectedId = null;
        RefreshList();
        UpdateQueueBar();
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        PositionWindow(hwnd, cursor);
        Show();
        WindowState = WindowState.Normal;
        PositionWindow(hwnd, cursor);
        EnsureHwndHook();
        ActivateWindow();
        FocusSearchBox();
    }

    public void ShutdownClose()
    {
        _closing = true;
        _pasteQueue.Clear();
        System.Threading.Interlocked.Increment(ref _pasteGeneration);
        UninstallMouseHook();
        _service.Changed -= OnServiceChanged;
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        Close();
    }

    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible) InstallMouseHook();
        else
        {
            // 仅在真正放弃本次操作时取消粘贴与清空队列；正常粘贴交还焦点与活动队列回焦期间保留状态。
            if (!_hidingForPaste && !_pasteInFlight)
            {
                if (!_pasteQueue.IsActive)
                {
                    System.Threading.Interlocked.Increment(ref _pasteGeneration);
                }
            }
            _queries.Cancel();
            UninstallMouseHook();
        }
    }

    private void InstallMouseHook()
    {
        if (_mouseHook != 0 || _closing) return;
        // 仅在浮窗可见期间挂载全局鼠标监听，弥补高权限窗口或后台未夺焦时 Deactivated 不触发的问题。
        _mouseHook = SetWindowsHookExW(WhMouseLl, _mouseCallback, GetModuleHandleW(null), 0);
    }

    private void UninstallMouseHook()
    {
        if (_mouseHook == 0) return;
        UnhookWindowsHookEx(_mouseHook);
        _mouseHook = 0;
    }

    private nint OnGlobalMouse(int code, nint message, nint data)
    {
        if (code >= 0 && (message == WmLButtonDown || message == WmRButtonDown || message == WmMButtonDown) &&
            IsVisible && !_stayOpen && !_dragging && !_contextMenuOpen)
        {
            var hwnd = _hwndSource?.Handle ?? new WindowInteropHelper(this).Handle;
            if (hwnd != 0 && GetWindowRect(hwnd, out var rect))
            {
                var x = Marshal.ReadInt32(data, 0);
                var y = Marshal.ReadInt32(data, 4);
                if ((x < rect.Left || x >= rect.Right || y < rect.Top || y >= rect.Bottom) &&
                    !RadialMenuTracker.ContainsScreenPoint(x, y))
                    Dispatcher.BeginInvoke(HideIfAllowed);
            }
        }
        return CallNextHookEx(_mouseHook, code, message, data);
    }

    private void EnsureHwndHook()
    {
        if (_hwndSource != null) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            _hwndSource = HwndSource.FromHwnd(hwnd);
            _hwndSource?.AddHook(WndProc);
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        // 监听 Win32 WM_ACTIVATE(WA_INACTIVE)，确保 Topmost 浮窗在点击外部任何窗口时稳定收起。
        if (msg == WmActivate && (wParam.ToInt64() & 0xFFFF) == 0)
            HideIfAllowed();
        return 0;
    }

    private void OnServiceChanged()
    {
        if (!IsVisible) return;
        Dispatcher.BeginInvoke(() => { if (IsVisible) RefreshList(); });
    }

    private async void RefreshList()
    {
        using var request = _queries.Begin();
        _pendingPaste = null;
        HistoryList.IsEnabled = false;
        IReadOnlyList<ClipboardEntry> entries;
        try { entries = await _service.QueryAsync(SearchBox.Text, _filter, 120, request.Token); }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { return; }
        if (!_queries.IsCurrent(request)) return;
        HistoryList.IsEnabled = true;
        var lastPinnedIndex = -1;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].IsPinned) lastPinnedIndex = i;
            else break;
        }
        var hasUnpinned = lastPinnedIndex >= 0 && lastPinnedIndex < entries.Count - 1;
        var rows = entries.Select((entry, i) =>
        {
            var row = new ClipboardItemRow(entry, i, hasUnpinned && i == lastPinnedIndex);
            if (entry.Kind == ClipboardEntryKind.Image && _service.TryGetCachedThumbnail(entry.Id, out var cached) && cached != null)
            {
                row.Thumbnail = cached;
                row.TryMarkThumbnailRequested();
            }
            return row;
        }).ToArray();

        HistoryList.ItemsSource = rows;
        EmptyHint.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var index = _selectedId == null ? -1 : Array.FindIndex(rows, r => r.Id == _selectedId);
        HistoryList.SelectedIndex = rows.Length == 0 ? -1 : index >= 0 ? index : 0;
        if (HistoryList.SelectedItem is ClipboardItemRow selected)
        {
            _selectedId = selected.Id;
            HistoryList.ScrollIntoView(selected);
        }
        if (_pendingPaste is { } paste && IsVisible && IsActive)
        {
            _pendingPaste = null;
            if (paste.Index < 0)
            {
                if (_pasteQueue.IsActive) PasteCurrentQueueEntry(paste.Plain);
                else PasteSelected(paste.Plain);
            }
            else if (paste.Index < rows.Length) PasteEntry(rows[paste.Index].Entry, paste.Plain);
        }
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        System.Threading.Interlocked.Increment(ref _pasteGeneration);
        _selectedId = null;
        RefreshList();
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || sender is not RadioButton { Tag: string tag }) return;
        System.Threading.Interlocked.Increment(ref _pasteGeneration);
        _filter = Enum.TryParse<ClipboardFilterKind>(tag, out var parsed) ? parsed : ClipboardFilterKind.All;
        _selectedId = null;
        RefreshList();
        FocusSearchBox();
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
            if (image != null && IsVisible) row.Thumbnail = image;
        });
    }

    private void OnListPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        // 点中行内按钮时不覆盖按钮自身点击，仅更新选中行并保留搜索框输入焦点。
        if (FindAncestor<ButtonBase>(source) != null) return;
        if (ItemsControl.ContainerFromElement(HistoryList, source) is ListBoxItem { DataContext: ClipboardItemRow row })
        {
            HistoryList.SelectedItem = row;
            _selectedId = row.Id;
            FocusSearchBox();
        }
    }

    private void OnListPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        if (ItemsControl.ContainerFromElement(HistoryList, source) is not ListBoxItem { DataContext: ClipboardItemRow row }) return;
        HistoryList.SelectedItem = row;
        _selectedId = row.Id;
        ShowRowContextMenu(row);
        e.Handled = true;
    }

    private void ShowRowContextMenu(ClipboardItemRow row)
    {
        var menu = new ContextMenu { Background = (Brush)FindResource("WarmSurface"), BorderBrush = (Brush)FindResource("WarmBorder") };
        void Add(string header, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("粘贴到原窗口 (Enter)", () => PasteEntry(row.Entry, plainTextOnly: false));
        if (NativeClipboard.CanWriteAsPlainText(row.Entry)) Add("纯文本粘贴 (Shift+Enter)", () => PasteEntry(row.Entry, plainTextOnly: true));
        Add(_pasteQueue.Contains(row.Id) ? "移出连续粘贴队列 (Ctrl+Space)" : "加入连续粘贴队列 (Ctrl+Space)",
            () => ToggleQueueEntry(row.Id));
        menu.Items.Add(new Separator());
        Add(row.IsPinned ? "取消置顶 (Ctrl+P)" : "置顶 (Ctrl+P)", () => { _selectedId = row.Id; _service.TogglePin(row.Id); });
        Add("上移 (Ctrl+↑)", () => MoveRow(row.Id, -1));
        Add("下移 (Ctrl+↓)", () => MoveRow(row.Id, 1));
        menu.Items.Add(new Separator());
        Add("快速预览 (F3)", () => OpenOverlay(row, edit: false));
        if (row.CanEdit)
        {
            Add("编辑文本 (Ctrl+E)", () => OpenOverlay(row, edit: true));
            Add("翻译", () => TranslateRow(row));
        }
        if (_saveToNotes != null) Add("存为速记", () => SaveRowToNotes(row));
        Add("删除", () => _service.Delete(row.Id));

        _contextMenuOpen = true;
        menu.Closed += (_, _) =>
        {
            _contextMenuOpen = false;
            if (IsVisible && OverlayPanel.Visibility != Visibility.Visible) FocusSearchBox();
        };
        menu.IsOpen = true;
    }

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;

        if (OverlayPanel.Visibility == Visibility.Visible)
        {
            if (key == Key.Escape || (key == Key.F3 && _editingId == null))
            {
                e.Handled = true;
                CloseOverlay();
                FocusSearchBox();
            }
            else if (modifiers == ModifierKeys.Control && key == Key.Enter && _editingId != null)
            {
                e.Handled = true;
                SaveOverlayEdit();
            }
            return;
        }

        if (key == Key.Escape)
        {
            e.Handled = true;
            if (_pasteQueue.IsActive)
            {
                _pasteQueue.Clear();
                UpdateQueueBar();
                return;
            }
            CloseAndRestoreFocus();
            return;
        }
        // 快速输入后立刻回车时，只允许粘贴本次查询的结果，禁止操作旧列表。
        if (!HistoryList.IsEnabled)
        {
            if (key == Key.Enter) _pendingPaste = (-1, modifiers.HasFlag(ModifierKeys.Shift));
            else if (modifiers == ModifierKeys.Alt && key >= Key.D1 && key <= Key.D9)
                _pendingPaste = ((int)key - (int)Key.D1, false);
            else return;
            e.Handled = true;
            return;
        }
        if (key == Key.Enter)
        {
            e.Handled = true;
            var plain = (modifiers & ModifierKeys.Shift) != 0;
            if (_pasteQueue.IsActive) PasteCurrentQueueEntry(plain);
            else PasteSelected(plainTextOnly: plain);
            return;
        }
        if (modifiers == ModifierKeys.Control && key == Key.Space && HistoryList.SelectedItem is ClipboardItemRow queueRow)
        {
            e.Handled = true;
            ToggleQueueEntry(queueRow.Id);
            return;
        }
        if (modifiers == ModifierKeys.Alt && key >= Key.D1 && key <= Key.D9)
        {
            var idx = (int)key - (int)Key.D1;
            if (idx < HistoryList.Items.Count && HistoryList.Items[idx] is ClipboardItemRow targetRow)
            {
                e.Handled = true;
                PasteEntry(targetRow.Entry, plainTextOnly: false);
            }
            return;
        }
        if (modifiers == ModifierKeys.Control && (key == Key.Up || key == Key.Down) && HistoryList.SelectedItem is ClipboardItemRow moveRow)
        {
            e.Handled = true;
            MoveRow(moveRow.Id, key == Key.Up ? -1 : 1);
            return;
        }
        if ((key == Key.Up || key == Key.Down) && HistoryList.Items.Count > 0)
        {
            e.Handled = true;
            var count = HistoryList.Items.Count;
            var next = (HistoryList.SelectedIndex + (key == Key.Down ? 1 : -1) + count) % count;
            HistoryList.SelectedIndex = next;
            if (HistoryList.SelectedItem is ClipboardItemRow row)
            {
                _selectedId = row.Id;
                HistoryList.ScrollIntoView(row);
            }
            return;
        }
        if (HistoryList.SelectedItem is ClipboardItemRow currentRow)
        {
            if (modifiers == ModifierKeys.Control && key == Key.P)
            {
                e.Handled = true;
                _selectedId = currentRow.Id;
                _service.TogglePin(currentRow.Id);
                return;
            }
            if (modifiers == ModifierKeys.Control && key == Key.E && currentRow.CanEdit)
            {
                e.Handled = true;
                OpenOverlay(currentRow, edit: true);
                return;
            }
            if (key == Key.F3 || (key == Key.Space && SearchBox.Text.Length == 0))
            {
                e.Handled = true;
                OpenOverlay(currentRow, edit: false);
                return;
            }
            if ((key == Key.Delete && SearchBox.Text.Length == 0) || (key == Key.Delete && modifiers == ModifierKeys.Control))
            {
                e.Handled = true;
                _service.Delete(currentRow.Id);
            }
        }
    }

    private void OnItemDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindAncestor<ButtonBase>(source) == null &&
            ItemsControl.ContainerFromElement(HistoryList, source) is ListBoxItem)
            PasteSelected(plainTextOnly: (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
    }

    private void OnRowPinClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardItemRow row })
        {
            _selectedId = row.Id;
            _service.TogglePin(row.Id);
            FocusSearchBox();
        }
    }

    private void OnRowMoveUpClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardItemRow row })
        {
            MoveRow(row.Id, -1);
            FocusSearchBox();
        }
    }

    private void OnRowMoveDownClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardItemRow row })
        {
            MoveRow(row.Id, 1);
            FocusSearchBox();
        }
    }

    private void OnRowEditClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardItemRow row } && row.CanEdit)
            OpenOverlay(row, edit: true);
    }

    private void OnRowTranslateClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardItemRow row }) TranslateRow(row);
        e.Handled = true;
    }

    private void TranslateRow(ClipboardItemRow row)
    {
        if (!row.CanEdit) return;
        var text = _service.Store.ReadText(row.Entry);
        if (string.IsNullOrWhiteSpace(text)) return;
        Hide();
        _openTranslation(text);
    }

    private void SaveRowToNotes(ClipboardItemRow row)
    {
        if (_saveToNotes == null) return;
        if (row.Entry.Kind == ClipboardEntryKind.Image)
        {
            var path = _service.Store.GetImageBlobPath(row.Entry);
            var bytes = path != null ? System.IO.File.ReadAllBytes(path) : null;
            if (bytes is { Length: > 0 })
                _saveToNotes(row.Entry.Summary, "来自剪贴板", bytes);
            return;
        }
        var text = _service.Store.ReadText(row.Entry);
        if (!string.IsNullOrWhiteSpace(text))
            _saveToNotes(text, "来自剪贴板", null);
    }

    private void OnRowDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardItemRow row })
        {
            _service.Delete(row.Id);
            FocusSearchBox();
        }
    }

    private void MoveRow(string id, int delta)
    {
        _selectedId = id;
        if (delta < 0) _service.MoveUp(id);
        else _service.MoveDown(id);
    }

    private void OpenOverlay(ClipboardItemRow row, bool edit)
    {
        _selectedId = row.Id;
        if (row.IsImage)
        {
            _editingId = null;
            OverlayTitle.Text = "图片预览 · " + row.Summary;
            OverlayEditor.Visibility = Visibility.Collapsed;
            OverlaySaveBtn.Visibility = Visibility.Collapsed;
            OverlayImage.Source = _service.LoadFullImage(row.Entry);
            OverlayImage.Visibility = Visibility.Visible;
        }
        else
        {
            _editingId = edit && row.CanEdit ? row.Id : null;
            OverlayTitle.Text = _editingId != null ? "编辑文本 (Ctrl+Enter 保存)" : "内容预览";
            OverlayImage.Visibility = Visibility.Collapsed;
            OverlayImage.Source = null;
            OverlayEditor.Text = _service.Store.ReadText(row.Entry);
            OverlayEditor.IsReadOnly = _editingId == null;
            OverlayEditor.Visibility = Visibility.Visible;
            OverlaySaveBtn.Visibility = _editingId != null ? Visibility.Visible : Visibility.Collapsed;
        }
        OverlayPanel.Visibility = Visibility.Visible;
        if (_editingId != null)
        {
            OverlayEditor.Focus();
            OverlayEditor.CaretIndex = OverlayEditor.Text.Length;
        }
    }

    private void SaveOverlayEdit()
    {
        if (_editingId == null) return;
        _selectedId = _editingId;
        _service.UpdateText(_editingId, OverlayEditor.Text);
        CloseOverlay();
        FocusSearchBox();
    }

    private void CloseOverlay()
    {
        _editingId = null;
        OverlayImage.Source = null;
        OverlayPanel.Visibility = Visibility.Collapsed;
    }

    private void OnOverlaySaveClick(object sender, RoutedEventArgs e) => SaveOverlayEdit();

    private void OnOverlayCloseClick(object sender, RoutedEventArgs e)
    {
        CloseOverlay();
        FocusSearchBox();
    }

    private void ToggleQueueEntry(string id)
    {
        var wasEmpty = !_pasteQueue.IsActive;
        _pasteQueue.ToggleEnqueue(id, entryId => _service.Store.FindById(entryId)?.CreatedAt ?? DateTimeOffset.MinValue);
        if (wasEmpty && _pasteQueue.IsActive) _queueTargetWindow = _target.WindowHandle;
        if (!_pasteQueue.IsActive) _queueTargetWindow = 0;
        UpdateQueueBar();
        FocusSearchBox();
    }

    private void UpdateQueueBar()
    {
        if (!_pasteQueue.IsActive)
        {
            _queuePausedOnTargetChange = false;
            QueueResumeBtn.Visibility = Visibility.Collapsed;
            QueueBar.Visibility = Visibility.Collapsed;
            return;
        }
        QueueResumeBtn.Visibility = _queuePausedOnTargetChange ? Visibility.Visible : Visibility.Collapsed;
        QueueOrderBtn.Content = _pasteQueue.OrderMode == ClipboardQueueOrderMode.SelectionOrder ? "按选择" : "按时间";
        if (_queuePausedOnTargetChange)
        {
            QueueStatusText.Text = $"目标窗口已切换，队列已暂停（剩余 {_pasteQueue.RemainingCount} 项）";
            QueueBar.Visibility = Visibility.Visible;
            return;
        }
        var total = _pasteQueue.EntryIds.Count;
        var done = _pasteQueue.CurrentIndex;
        var next = _pasteQueue.CurrentEntryId != null ? _service.Store.FindById(_pasteQueue.CurrentEntryId) : null;
        var nextLabel = next?.Summary ?? "（条目已删除）";
        QueueStatusText.Text = $"队列 {done + 1}/{total} · 下一项：{nextLabel}";
        QueueBar.Visibility = Visibility.Visible;
    }

    private void OnQueueOrderToggle(object sender, RoutedEventArgs e)
    {
        var next = _pasteQueue.OrderMode == ClipboardQueueOrderMode.SelectionOrder
            ? ClipboardQueueOrderMode.CopyTimeOrder
            : ClipboardQueueOrderMode.SelectionOrder;
        _pasteQueue.SetOrderMode(next, entryId => _service.Store.FindById(entryId)?.CreatedAt ?? DateTimeOffset.MinValue);
        UpdateQueueBar();
        FocusSearchBox();
    }

    private void OnQueueSkip(object sender, RoutedEventArgs e)
    {
        _pasteQueue.SkipCurrent();
        UpdateQueueBar();
        FocusSearchBox();
    }

    private void OnQueueResumeNewTarget(object sender, RoutedEventArgs e)
    {
        if (!_pasteQueue.IsActive) return;
        _queueTargetWindow = _target.WindowHandle;
        _queuePausedOnTargetChange = false;
        UpdateQueueBar();
        FocusSearchBox();
    }

    private void OnQueueClear(object sender, RoutedEventArgs e)
    {
        _pasteQueue.Clear();
        _queueTargetWindow = 0;
        _queuePausedOnTargetChange = false;
        UpdateQueueBar();
        FocusSearchBox();
    }

    private async void OnQueueMergePaste(object sender, RoutedEventArgs e)
    {
        if (!_pasteQueue.IsActive || _pasteInFlight) return;
        if (_queuePausedOnTargetChange)
        {
            QueueStatusText.Text = "目标窗口已切换，请先点击「继续队列」确认新目标或按 Esc 清空。";
            return;
        }
        var (merged, skippedIds) = _pasteQueue.InspectMerge(id =>
        {
            var entry = _service.Store.FindById(id);
            return entry != null && NativeClipboard.CanWriteAsPlainText(entry) ? _service.Store.ReadText(entry) : null;
        }, Environment.NewLine);
        if (skippedIds.Length > 0)
        {
            System.Windows.MessageBox.Show($"队列包含 {skippedIds.Length} 项无法合并为纯文本（如图片或已删除项），已中止合并并保留队列。", "QBox");
            return;
        }
        if (string.IsNullOrEmpty(merged)) return;
        var status = _service.TryPublishCapturedTextGuarded(merged, "QBox 队列合并", out var seq, expectedSequence: null);
        if (status != ClipboardWriteStatus.Written)
        {
            System.Windows.MessageBox.Show("无法写入系统剪贴板，队列已保留。", "QBox");
            return;
        }
        var target = _target.WindowHandle;
        var pasteGen = System.Threading.Interlocked.Increment(ref _pasteGeneration);
        _pasteInFlight = true;
        try
        {
            if (!_stayOpen)
            {
                _hidingForPaste = true;
                try { Hide(); }
                finally { _hidingForPaste = false; }
            }
            var pasteStatus = await Task.Run(() => ClipboardTargetPaster.PasteToWindow(
                target,
                seq,
                () => System.Threading.Volatile.Read(ref _pasteGeneration) == pasteGen));
            if (pasteStatus == ClipboardPasteStatus.Injected)
            {
                _pasteQueue.Clear();
                _queueTargetWindow = 0;
                UpdateQueueBar();
            }
            else if (pasteStatus != ClipboardPasteStatus.Cancelled)
            {
                System.Windows.MessageBox.Show("目标窗口已切换或剪贴板已变化，合并粘贴未完成，队列已完整保留。", "QBox");
            }
        }
        finally
        {
            _pasteInFlight = false;
        }
    }

    private async void PasteCurrentQueueEntry(bool plainTextOnly)
    {
        if (_pasteInFlight) return;
        if (_queuePausedOnTargetChange)
        {
            QueueStatusText.Text = "目标窗口已切换，队列已暂停（点击「继续队列」确认新目标或按 Esc 清空）。";
            return;
        }
        var currentId = _pasteQueue.CurrentEntryId;
        if (currentId == null) return;
        var current = _service.Store.FindById(currentId);
        if (current == null)
        {
            System.Windows.MessageBox.Show("当前队列项已删除，未自动跳项；可点击「跳过」。", "QBox");
            UpdateQueueBar();
            return;
        }
        if (plainTextOnly && !NativeClipboard.CanWriteAsPlainText(current))
        {
            System.Windows.MessageBox.Show("图片条目不支持纯文本粘贴。", "QBox");
            return;
        }
        if (!_service.TryCopyToClipboard(current, plainTextOnly, out var seq))
        {
            System.Windows.MessageBox.Show("无法写入系统剪贴板，队列保持在当前位置。", "QBox");
            return;
        }
        var target = _target.WindowHandle;
        var pasteGen = System.Threading.Interlocked.Increment(ref _pasteGeneration);
        _pasteInFlight = true;
        try
        {
            if (!_stayOpen)
            {
                _hidingForPaste = true;
                try { Hide(); }
                finally { _hidingForPaste = false; }
            }
            var status = await Task.Run(() => ClipboardTargetPaster.PasteToWindow(
                target,
                seq,
                () => System.Threading.Volatile.Read(ref _pasteGeneration) == pasteGen));
            if (status == ClipboardPasteStatus.Injected)
            {
                _pasteQueue.AdvanceOnSuccess();
                if (!_pasteQueue.IsActive) _queueTargetWindow = 0;
                UpdateQueueBar();
                return;
            }
            if (status != ClipboardPasteStatus.Cancelled)
                System.Windows.MessageBox.Show("目标窗口已切换或剪贴板已变化，已停在当前队列项。", "QBox");
        }
        finally
        {
            _pasteInFlight = false;
        }
    }

    private void PasteSelected(bool plainTextOnly)
    {
        if (HistoryList.SelectedItem is not ClipboardItemRow row) return;
        PasteEntry(row.Entry, plainTextOnly);
    }

    private async void PasteEntry(ClipboardEntry entry, bool plainTextOnly)
    {
        if (_pasteInFlight) return;
        // 统一检查纯文本能力，避免图片在 Shift+Enter / 双击时发送摘要文字。
        if (plainTextOnly && !NativeClipboard.CanWriteAsPlainText(entry))
        {
            System.Windows.MessageBox.Show("图片条目不支持纯文本粘贴，请按 Enter 粘贴原图。", "QBox");
            return;
        }
        // 按记录 ID 重新读取最新条目，确保未在查询期间被删除或变更。
        var current = _service.Store.FindById(entry.Id);
        if (current == null)
        {
            System.Windows.MessageBox.Show("该条记录已不存在。", "QBox");
            return;
        }
        if (!_service.TryCopyToClipboard(current, plainTextOnly, out var seq))
        {
            System.Windows.MessageBox.Show("无法写入系统剪贴板（内容缺失或剪贴板正忙）。", "QBox");
            return;
        }
        var target = _target.WindowHandle;
        var pasteGen = System.Threading.Interlocked.Increment(ref _pasteGeneration);
        _pasteInFlight = true;
        try
        {
            if (!_stayOpen)
            {
                _hidingForPaste = true;
                try { Hide(); }
                finally { _hidingForPaste = false; }
            }
            var status = await Task.Run(() => ClipboardTargetPaster.PasteToWindow(
                target,
                seq,
                () => System.Threading.Volatile.Read(ref _pasteGeneration) == pasteGen));
            if (status is ClipboardPasteStatus.Injected or ClipboardPasteStatus.Cancelled) return;
            var message = status switch
            {
                ClipboardPasteStatus.ClipboardChanged => "剪贴板内容已变化，已取消自动粘贴。",
                ClipboardPasteStatus.TargetUnavailable => "目标窗口已切换或关闭，已取消自动粘贴。",
                _ => "已复制到剪贴板，请手动粘贴。"
            };
            System.Windows.MessageBox.Show(message, "QBox");
        }
        finally
        {
            _pasteInFlight = false;
        }
    }

    private void CloseAndRestoreFocus()
    {
        var target = _target.WindowHandle;
        _pasteQueue.Clear();
        _queueTargetWindow = 0;
        _queuePausedOnTargetChange = false;
        UpdateQueueBar();
        System.Threading.Interlocked.Increment(ref _pasteGeneration);
        Hide();
        if (target != 0)
            ClipboardTargetPaster.RestoreFocus(target);
    }

    private void OnToggleStayOpen(object sender, RoutedEventArgs e)
    {
        _stayOpen = !_stayOpen;
        StayOpenButton.Background = (Brush)FindResource(_stayOpen ? "WarmSelected" : "WarmSurface");
        StayOpenButton.Foreground = (Brush)FindResource(_stayOpen ? "WarmSelectedText" : "WarmInk");
        StayOpenButton.ToolTip = _stayOpen ? "已固定窗口（点击取消）" : "固定窗口（不自动收起）";
        FocusSearchBox();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseAndRestoreFocus();

    private void OnExpandClick(object sender, RoutedEventArgs e)
    {
        var query = SearchBox.Text;
        var filter = _filter;
        var selected = (HistoryList.SelectedItem as ClipboardItemRow)?.Id;
        Hide();
        _expandToWorkbench(query, filter, selected);
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) != null ||
            FindAncestor<TextBoxBase>(e.OriginalSource as DependencyObject) != null ||
            FindAncestor<ListBox>(e.OriginalSource as DependencyObject) != null ||
            FindAncestor<ScrollBar>(e.OriginalSource as DependencyObject) != null)
            return;
        _dragging = true;
        try
        {
            DragMove();
        }
        catch (InvalidOperationException) { }
        finally { _dragging = false; }
    }

    private void OnDeactivated(object? sender, EventArgs e) => HideIfAllowed();

    private void HideIfAllowed()
    {
        if (_closing || _dragging || _suppressHideOnDeactivate || _stayOpen || _contextMenuOpen || _pasteInFlight || !IsVisible) return;
        Hide();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closing) return;
        e.Cancel = true;
        Hide();
    }

    private static void PositionWindow(nint hwnd, System.Drawing.Point cursor)
    {
        var work = System.Windows.Forms.Screen.FromPoint(cursor).WorkingArea;
        if (!GetWindowRect(hwnd, out var bounds)) return;
        const int margin = 8;
        // 鼠标和显示器工作区都是物理像素，避免把主屏 DPI 套用到副屏坐标。
        var left = Math.Clamp(cursor.X + margin, work.Left + margin,
            Math.Max(work.Left + margin, work.Right - (bounds.Right - bounds.Left) - margin));
        var top = Math.Clamp(cursor.Y + margin, work.Top + margin,
            Math.Max(work.Top + margin, work.Bottom - (bounds.Bottom - bounds.Top) - margin));
        const uint noSizeOrActivation = 0x0015; // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
        SetWindowPos(hwnd, 0, left, top, 0, 0, noSizeOrActivation);
    }

    private void ActivateWindow()
    {
        _suppressHideOnDeactivate = true;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
            {
                var fg = GetForegroundWindow();
                var curThread = GetCurrentThreadId();
                var fgThread = fg != 0 && fg != hwnd ? GetWindowThreadProcessId(fg, out _) : 0;
                if (fgThread != 0 && fgThread != curThread && AttachThreadInput(curThread, fgThread, true))
                {
                    try { BringWindowToTop(hwnd); SetForegroundWindow(hwnd); }
                    finally { AttachThreadInput(curThread, fgThread, false); }
                }
                else
                {
                    BringWindowToTop(hwnd);
                    SetForegroundWindow(hwnd);
                }
            }
            Activate();
        }
        finally { _suppressHideOnDeactivate = false; }
    }

    private void FocusSearchBox()
    {
        if (OverlayPanel.Visibility == Visibility.Visible) return;
        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsVisible || OverlayPanel.Visibility == Visibility.Visible) return;
            if (!IsActive) ActivateWindow();
            if (!SearchBox.IsKeyboardFocused)
            {
                SearchBox.Focus();
                Keyboard.Focus(SearchBox);
            }
        });
    }

    private static T? FindAncestor<T>(DependencyObject? item) where T : DependencyObject
    {
        for (; item != null; item = item is Visual ? VisualTreeHelper.GetParent(item) : LogicalTreeHelper.GetParent(item))
            if (item is T match) return match;
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    private delegate nint MouseHookCallback(int code, nint message, nint data);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool attach);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SetWindowsHookExW(int kind, MouseHookCallback callback, nint module, uint thread);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? name);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
