using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using QBox.Core.Notes;
using QBox.Windows.Clipboard;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Notes;

/// <summary>
/// Ctrl+3 唤起的独立速记快捷浮窗：支持原位卡片编辑、带图标搜索框、卡片文字划选、一键回贴与复制/编辑直出图标。
/// </summary>
internal sealed class NotesQuickWindow : Window
{
    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;

    private readonly NotesService _service;
    private readonly Action _expandToWorkbench;
    private readonly Action<double, double> _savePosition;
    private readonly Func<(double? Left, double? Top)> _loadPosition;
    private readonly TextBox _searchBox;
    private readonly Button _stayButton;
    private readonly Button _syncBadgeButton;
    private readonly NoteComposerControl _composer;
    private readonly NoteScrollViewer _scroll;
    private readonly StackPanel _cardList;
    private readonly TextBlock _footerStatus;
    private readonly MouseHookCallback _mouseCallback;
    private readonly System.Windows.Threading.DispatcherTimer _idleSuspendTimer;
    private ClipboardTargetPaster.TargetAnchor _target;
    private nint _mouseHook;
    private bool _stayOpen, _closing, _dragging;
    private string? _selectedTag;
    private string? _editingCardId;
    private NoteComposerControl? _inlineEditor;
    private readonly HashSet<string> _expandedCardIds = [];
    private bool _focusEdit;

    public NotesQuickWindow(
        NotesService service,
        Action expandToWorkbench,
        Func<(double? Left, double? Top)> loadPosition,
        Action<double, double> savePosition)
    {
        _service = service;
        _expandToWorkbench = expandToWorkbench;
        _loadPosition = loadPosition;
        _savePosition = savePosition;
        _mouseCallback = OnGlobalMouse;

        Title = "QBox 速记";
        Width = 528;
        Height = 576;
        MinWidth = 440;
        MinHeight = 420;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        AllowsTransparency = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        SetResourceReference(BackgroundProperty, "WarmCanvas");
        SetResourceReference(ForegroundProperty, "WarmInk");

        var shell = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(11) };
        shell.SetResourceReference(Border.BackgroundProperty, "WarmCanvas");
        shell.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var dock = new DockPanel { LastChildFill = true };

        var topBar = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(12, 8, 10, 8) };
        topBar.SetResourceReference(Border.BackgroundProperty, "WarmShell");
        topBar.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        topBar.MouseLeftButtonDown += OnHeaderDrag;

        var topDock = new DockPanel { LastChildFill = true };

        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _syncBadgeButton = NotesThemeHelpers.CreatePillButton("", () =>
        {
            // 2.1.8: 浮窗状态按钮直接复用统一同步入口，不隐藏浮窗、不丢失草稿或输入焦点。
            _ = _service.RunConfiguredSyncAsync(System.Threading.CancellationToken.None);
        }, cornerRadius: 6);
        _syncBadgeButton.Focusable = false;
        _syncBadgeButton.FontSize = 11;
        _syncBadgeButton.Padding = new Thickness(7, 3, 7, 3);
        _syncBadgeButton.Margin = new Thickness(0, 0, 4, 0);
        _syncBadgeButton.Visibility = Visibility.Collapsed;
        rightButtons.Children.Add(_syncBadgeButton);
        var grabBtn = NotesThemeHelpers.CreatePillButton("抓取", () => _ = GrabSelectionAsync(), cornerRadius: 6);
        grabBtn.FontSize = 11.5;
        grabBtn.Padding = new Thickness(8, 3.5, 8, 3.5);
        grabBtn.Margin = new Thickness(0, 0, 4, 0);
        grabBtn.ToolTip = "抓取唤起浮窗前的前台窗口选中文字";

        _stayButton = NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.PinGlyph, null, "固定浮窗（点击外部不自动收起）", ToggleStayOpen, size: 27);
        var expandBtn = NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.ExpandGlyph, null, "展开到工作台", () =>
        {
            Hide();
            _expandToWorkbench();
        }, size: 27);
        expandBtn.Margin = new Thickness(0);

        rightButtons.Children.Add(grabBtn);
        rightButtons.Children.Add(_stayButton);
        rightButtons.Children.Add(expandBtn);
        DockPanel.SetDock(rightButtons, Dock.Right);
        topDock.Children.Add(rightButtons);

        var titleText = new TextBlock { Text = "速记", FontSize = 13.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        DockPanel.SetDock(titleText, Dock.Left);
        topDock.Children.Add(titleText);

        var (searchWrap, searchInput) = NotesThemeHelpers.CreateSearchBox("搜索卡片或 #标签...", _ => RefreshList(), fontSize: 12, height: 28);
        searchWrap.Margin = new Thickness(0, 0, 8, 0);
        _searchBox = searchInput;
        topDock.Children.Add(searchWrap);

        topBar.Child = topDock;
        DockPanel.SetDock(topBar, Dock.Top);
        dock.Children.Add(topBar);

        var composerWrap = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(11, 10, 11, 10) };
        composerWrap.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        _composer = new NoteComposerControl(_service, compact: true);
        _composer.SearchRequested += () => { _searchBox.Focus(); _searchBox.SelectAll(); };
        _composer.SubmittedNotice += SetFooterStatus;
        composerWrap.Child = _composer;
        DockPanel.SetDock(composerWrap, Dock.Top);
        dock.Children.Add(composerWrap);

        var footer = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(12, 5, 12, 5) };
        footer.SetResourceReference(Border.BackgroundProperty, "WarmShell");
        footer.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        var footerDock = new DockPanel { LastChildFill = true };
        var escHint = new TextBlock { Text = "Esc 收起 · 自动保留草稿", FontSize = 11 };
        escHint.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        DockPanel.SetDock(escHint, Dock.Right);
        footerDock.Children.Add(escHint);
        _footerStatus = new TextBlock { Text = "悬停卡片可一键回贴、复制或原位编辑", FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        _footerStatus.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        footerDock.Children.Add(_footerStatus);
        footer.Child = footerDock;
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);

        _scroll = new NoteScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(11, 11, 11, 8) };
        _cardList = new StackPanel();
        _scroll.Content = _cardList;
        var listHost = new Grid();
        listHost.Children.Add(_scroll);
        dock.Children.Add(listHost);

        _service.SyncStatusChanged += UpdateCompactSyncBadge;
        Closed += (_, _) => _service.SyncStatusChanged -= UpdateCompactSyncBadge;
        UpdateCompactSyncBadge(_service.SyncStatus);

        Loaded += (_, _) => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () =>
        {
            if (_inlineEditor != null || !IsVisible || !_cardList.Children.OfType<NoteCardControl>().Any()) return;
            var editor = GetInlineEditor();
            // 在列表视口内预热，避免占用卡片流高度。
            editor.Visibility = Visibility.Hidden;
            listHost.Children.Add(editor);
        });
        shell.Child = dock;
        Content = shell;

        PreviewKeyDown += OnWindowKeyDown;
        Deactivated += (_, _) => HideIfAllowed();
        IsVisibleChanged += OnVisibilityChanged;
        _service.Changed += OnCardsChanged;

        // 浮窗隐藏 5 秒后挂起 WebView2 渲染进程（效能模式），再次按 Ctrl+3 时自动无缝唤醒。
        _idleSuspendTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _idleSuspendTimer.Tick += (_, _) =>
        {
            _idleSuspendTimer.Stop();
            if (!IsVisible && !_closing)
            {
                _composer.SuspendIdleEditor();
                _inlineEditor?.SuspendIdleEditor();
            }
        };
    }

    public void ShowAtTarget()
    {
        CapturePasteTarget();
        _selectedTag = null;
        _editingCardId = null;
        _searchBox.Text = "";
        _composer.LoadDraft();
        RefreshList();

        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        PositionWindow(hwnd);
        Show();
        WindowState = WindowState.Normal;
        Activate();
        _composer.FocusInput();
    }

    /// <summary>
    /// 记录回贴目标：从桌面助手或速记浮窗自身唤起时不把 QBox/桌面宿主记录为目标，保留上一个有效外部目标。
    /// </summary>
    private void CapturePasteTarget()
    {
        var captured = ClipboardTargetPaster.CaptureTarget();
        if (!IsSelfOrDesktopHost(captured.WindowHandle))
        {
            _target = captured;
            return;
        }
        if (_target.WindowHandle != 0 && IsSelfOrDesktopHost(_target.WindowHandle)) _target = default;
    }

    private static bool IsSelfOrDesktopHost(nint hwnd)
    {
        if (hwnd == 0) return false;
        _ = GetWindowThreadProcessId(hwnd, out var processId);
        if (processId == (uint)Environment.ProcessId) return true;
        var className = new char[128];
        var length = GetClassNameW(hwnd, className, className.Length);
        if (length <= 0) return false;
        var name = new string(className, 0, length);
        return name is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    public void ShutdownClose()
    {
        _closing = true;
        _idleSuspendTimer.Stop();
        UninstallMouseHook();
        _composer.Detach();
        _service.FlushDraft();
        _service.Changed -= OnCardsChanged;
        _inlineEditor?.Detach();
        Close();
    }

    private NoteComposerControl GetInlineEditor()
    {
        if (_inlineEditor != null) return _inlineEditor;
        _inlineEditor = new NoteComposerControl(_service, compact: true, inlineEdit: true,
            onCancelInline: () => { _editingCardId = null; RefreshList(); },
            onSavedInline: () => _editingCardId = null)
        { Margin = new Thickness(0, 0, 0, 10) };
        _inlineEditor.SubmittedNotice += SetFooterStatus;
        _inlineEditor.SearchRequested += () => { _searchBox.Focus(); _searchBox.SelectAll(); };
        _inlineEditor.AttachScrollClip(_scroll);
        return _inlineEditor;
    }

    private void OnCardsChanged()
    {
        // 隐藏期间不构造卡片，ShowAtTarget 会重新查询。
        if (IsVisible) RefreshList();
    }

    private void RefreshList()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RefreshList);
            return;
        }
        var cards = _service.Query(new NoteQuery(_searchBox.Text, NoteFilterKind.All, _selectedTag));
        _cardList.Children.Clear();

        if (cards.Length == 0)
        {
            var empty = new TextBlock
            {
                Text = _selectedTag != null ? $"标签 #{_selectedTag} 下暂无卡片（再次点击清除筛选）" : "暂无速记卡片，在上方输入内容并按 Ctrl+Enter 存入。",
                FontSize = 12.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 26, 0, 14),
                TextWrapping = TextWrapping.Wrap
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            _cardList.Children.Add(empty);
            return;
        }

        var limit = Math.Min(cards.Length, 40);
        for (var i = 0; i < limit; i++)
        {
            var card = cards[i];
            if (string.Equals(_editingCardId, card.Id, StringComparison.Ordinal))
            {
                var editor = GetInlineEditor();
                if (editor.Parent is Grid host) host.Children.Remove(editor);
                editor.Visibility = Visibility.Visible;
                editor.LoadCardForEdit(card);
                _cardList.Children.Add(editor);
                if (_focusEdit)
                {
                    _focusEdit = false;
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, editor.FocusInput);
                }
                continue;
            }

            _cardList.Children.Add(new NoteCardControl(
                card,
                _service,
                showPasteBack: true,
                batchMode: false,
                isSelected: false,
                onSelectChanged: null,
                onEdit: c =>
                {
                    _focusEdit = true;
                    _editingCardId = c.Id;
                    RefreshList();
                },
                onPasteBack: PasteCardBack,
                onSelectTag: tag =>
                {
                    _selectedTag = string.Equals(_selectedTag, tag, StringComparison.OrdinalIgnoreCase) ? null : tag;
                    _editingCardId = null;
                    SetFooterStatus(_selectedTag != null ? $"已按 #{_selectedTag} 筛选" : "已显示全部卡片");
                    RefreshList();
                },
                onNotify: SetFooterStatus,
                searchText: _searchBox.Text,
                isExpanded: _expandedCardIds.Contains(card.Id),
                onToggleExpand: (id, expanded) =>
                {
                    if (expanded) _expandedCardIds.Add(id);
                    else _expandedCardIds.Remove(id);
                }));
        }
    }

    private void PasteCardBack(NoteCard card)
    {
        var target = _target.WindowHandle;
        Hide();
        _service.PasteCardToTarget(card, target);
    }

    private async Task GrabSelectionAsync()
    {
        if (_target.WindowHandle == 0)
        {
            SetFooterStatus("未检测到可抓取的前台窗口");
            return;
        }
        var prevStay = _stayOpen;
        _stayOpen = true;
        try
        {
            SetFooterStatus("正在抓取选中文字…");
            var (text, title) = await _service.GrabSelectionFromWindowAsync(_target.WindowHandle);
            if (!IsVisible) Show();
            Activate();
            if (string.IsNullOrWhiteSpace(text))
            {
                SetFooterStatus("未检测到选中文字");
            }
            else
            {
                _composer.AppendGrabbedText(text, string.IsNullOrWhiteSpace(title) ? "划词摘录" : title);
                SetFooterStatus("已抓取选中文字到输入框");
            }
        }
        finally { _stayOpen = prevStay; }
    }

    private void ToggleStayOpen()
    {
        _stayOpen = !_stayOpen;
        if (_stayOpen)
        {
            _stayButton.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
            _stayButton.Content = NotesThemeHelpers.CreateGlyph(NotesThemeHelpers.PinGlyph, 14.5, "WarmSelectedText");
        }
        else
        {
            _stayButton.Background = Brushes.Transparent;
            _stayButton.Content = NotesThemeHelpers.CreateGlyph(NotesThemeHelpers.PinGlyph, 14.5, "WarmMuted");
        }
        SetFooterStatus(_stayOpen ? "已固定浮窗（点击外部不自动收起）" : "已恢复点击外部自动收起");
    }

    private void UpdateCompactSyncBadge(QBox.Core.Notes.Sync.SyncStatusSnapshot status)
    {
        var (visible, text, tip, fgKey) = NotesSyncSettingsView.FormatCompactCloudStatus(_service, status);
        _syncBadgeButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        _syncBadgeButton.Content = text;
        _syncBadgeButton.ToolTip = tip;
        _syncBadgeButton.SetResourceReference(Control.ForegroundProperty, fgKey);
    }

    private void SetFooterStatus(string message) => _footerStatus.Text = message;

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            _searchBox.Focus();
            _searchBox.SelectAll();
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (_editingCardId != null && _inlineEditor?.IsVisible == true)
            {
                e.Handled = true;
                _inlineEditor?.CancelEdit();
                return;
            }
            e.Handled = true;
            Hide();
            if (_target.WindowHandle != 0)
                ClipboardTargetPaster.RestoreFocus(_target.WindowHandle);
        }
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && FindParentButtonOrTextBox(dep)) return;
        _dragging = true;
        try
        {
            DragMove();
            _savePosition(Left, Top);
        }
        catch { }
        finally { _dragging = false; }
    }

    private static bool FindParentButtonOrTextBox(DependencyObject? current)
    {
        while (current != null)
        {
            if (current is Button or TextBox) return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void PositionWindow(nint hwnd)
    {
        var saved = _loadPosition();
        var cursor = System.Windows.Forms.Cursor.Position;
        var screen = Screen.FromPoint(cursor).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX <= 0 ? 1 : dpi.DpiScaleX;
        var scaleY = dpi.DpiScaleY <= 0 ? 1 : dpi.DpiScaleY;

        var areaLeft = screen.Left / scaleX;
        var areaTop = screen.Top / scaleY;
        var areaRight = screen.Right / scaleX;
        var areaBottom = screen.Bottom / scaleY;

        double left, top;
        if (saved.Left.HasValue && saved.Top.HasValue &&
            saved.Left.Value >= areaLeft - 40 && saved.Left.Value <= areaRight - 80 &&
            saved.Top.Value >= areaTop - 20 && saved.Top.Value <= areaBottom - 80)
        {
            left = saved.Left.Value;
            top = saved.Top.Value;
        }
        else
        {
            left = (cursor.X / scaleX) + 14;
            top = (cursor.Y / scaleY) + 14;
        }

        Left = Math.Clamp(left, areaLeft + 8, Math.Max(areaLeft + 8, areaRight - Width - 8));
        Top = Math.Clamp(top, areaTop + 8, Math.Max(areaTop + 8, areaBottom - Height - 8));
    }

    private void HideIfAllowed()
    {
        if (_closing || _stayOpen || _dragging || NotesThemeHelpers.HasOpenPopup || !IsVisible) return;
        _service.FlushDraft();
        Hide();
    }

    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            _idleSuspendTimer.Stop();
            InstallMouseHook();
        }
        else
        {
            _service.FlushDraft();
            UninstallMouseHook();
            if (!_closing) _idleSuspendTimer.Start();
        }
    }

    private void InstallMouseHook()
    {
        if (_mouseHook != 0 || _closing) return;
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
            IsVisible && !_stayOpen && !_dragging && !NotesThemeHelpers.HasOpenPopup)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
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

    private delegate nint MouseHookCallback(int code, nint message, nint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SetWindowsHookExW(int kind, MouseHookCallback callback, nint module, uint thread);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hwnd, [Out] char[] className, int maxCount);
}
