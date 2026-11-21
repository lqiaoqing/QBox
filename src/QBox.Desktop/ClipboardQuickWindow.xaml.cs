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
using QBox.Windows.Clipboard;

namespace QBox.Desktop;

/// <summary>
/// 独立剪贴板快捷浮窗：靠近光标/输入点弹出，支持模糊筛选、键盘直贴与无缝展开到工作台。
/// </summary>
public partial class ClipboardQuickWindow : Window
{
    private readonly ClipboardService _service;
    private readonly Action<string, ClipboardFilterKind, string?> _expandToWorkbench;
    private readonly Action<double, double> _savePosition;
    private ClipboardFilterKind _filter = ClipboardFilterKind.All;
    private ClipboardTargetPaster.TargetAnchor _target;
    private bool _dragging, _closing, _suppressHideOnDeactivate;
    private string? _selectedId;

    internal ClipboardQuickWindow(
        ClipboardService service,
        Action<string, ClipboardFilterKind, string?> expandToWorkbench,
        Action<double, double> savePosition)
    {
        _service = service;
        _expandToWorkbench = expandToWorkbench;
        _savePosition = savePosition;
        InitializeComponent();
        _service.Changed += OnServiceChanged;
    }

    public void ShowAtTarget(double? savedLeft, double? savedTop)
    {
        _target = ClipboardTargetPaster.CaptureTarget();
        SearchBox.Text = "";
        _filter = ClipboardFilterKind.All;
        FilterAll.IsChecked = true;
        _selectedId = null;
        RefreshList();
        PositionWindow(savedLeft, savedTop);
        Show();
        WindowState = WindowState.Normal;
        ActivateWindow();
        FocusSearchBox();
    }

    public void ShutdownClose()
    {
        _closing = true;
        _service.Changed -= OnServiceChanged;
        Close();
    }

    private void OnServiceChanged()
    {
        if (!IsVisible) return;
        Dispatcher.BeginInvoke(RefreshList);
    }

    private void RefreshList()
    {
        var entries = _service.Query(SearchBox.Text, _filter, 120);
        var rows = entries.Select(entry =>
        {
            var row = new ClipboardItemRow(entry);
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
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        _selectedId = null;
        RefreshList();
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || sender is not RadioButton { Tag: string tag }) return;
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

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        if (key == Key.Escape)
        {
            e.Handled = true;
            CloseAndRestoreFocus();
            return;
        }
        if (key == Key.Enter)
        {
            e.Handled = true;
            PasteSelected(plainTextOnly: (modifiers & ModifierKeys.Shift) != 0);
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
        if (modifiers == ModifierKeys.Control && key == Key.P && HistoryList.SelectedItem is ClipboardItemRow pinRow)
        {
            e.Handled = true;
            _selectedId = pinRow.Id;
            _service.TogglePin(pinRow.Id);
            return;
        }
        if (key == Key.Delete && modifiers == ModifierKeys.None && HistoryList.SelectedItem is ClipboardItemRow delRow)
        {
            e.Handled = true;
            _service.Delete(delRow.Id);
        }
    }

    private void OnItemClickUp(object sender, MouseButtonEventArgs e)
    {
        if (HistoryList.SelectedItem is ClipboardItemRow row)
            _selectedId = row.Id;
    }

    private void OnItemDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(HistoryList, source) is ListBoxItem)
            PasteSelected(plainTextOnly: (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
    }

    private void PasteSelected(bool plainTextOnly)
    {
        if (HistoryList.SelectedItem is not ClipboardItemRow row) return;
        if (!_service.CopyToClipboard(row.Entry, plainTextOnly)) return;
        var target = _target.WindowHandle;
        Hide();
        if (target != 0)
            _ = Task.Run(() => ClipboardTargetPaster.PasteToWindow(target));
    }

    private void CloseAndRestoreFocus()
    {
        var target = _target.WindowHandle;
        Hide();
        if (target != 0)
            ClipboardTargetPaster.RestoreFocus(target);
    }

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
        for (var item = e.OriginalSource as DependencyObject; item != null;
            item = item is Visual ? VisualTreeHelper.GetParent(item) : LogicalTreeHelper.GetParent(item))
        {
            if (item is ButtonBase or TextBoxBase or ListBox or ListBoxItem or ScrollBar or Thumb) return;
        }
        _dragging = true;
        try
        {
            DragMove();
            _savePosition(Left, Top);
        }
        catch (InvalidOperationException) { }
        finally { _dragging = false; }
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (_closing || _dragging || _suppressHideOnDeactivate || !IsVisible) return;
        Hide();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closing) return;
        e.Cancel = true;
        Hide();
    }

    private void PositionWindow(double? savedLeft, double? savedTop)
    {
        var work = SystemParameters.WorkArea;
        double left, top;
        if (savedLeft.HasValue && savedTop.HasValue &&
            savedLeft.Value >= work.Left - Width * 0.5 && savedLeft.Value <= work.Right - 40 &&
            savedTop.Value >= work.Top && savedTop.Value <= work.Bottom - 40)
        {
            left = savedLeft.Value;
            top = savedTop.Value;
        }
        else
        {
            var source = PresentationSource.FromVisual(this);
            var scaleX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
            var scaleY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;
            left = _target.ScreenX * scaleX + 8;
            top = _target.ScreenY * scaleY + 8;
        }

        Left = Math.Clamp(left, work.Left + 8, Math.Max(work.Left + 8, work.Right - Width - 8));
        Top = Math.Clamp(top, work.Top + 8, Math.Max(work.Top + 8, work.Bottom - Height - 8));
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
        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsVisible) return;
            if (!SearchBox.IsKeyboardFocused)
            {
                SearchBox.Focus();
                Keyboard.Focus(SearchBox);
            }
        });
    }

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
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
