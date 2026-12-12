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
/// Ctrl+3 唤起的独立速记快捷浮窗：打开即写、Esc 自动收起并保留草稿、支持按需抓取选词与卡片一键回贴。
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
    private readonly NoteComposerControl _composer;
    private readonly StackPanel _cardList;
    private readonly TextBlock _footerStatus;
    private readonly MouseHookCallback _mouseCallback;
    private ClipboardTargetPaster.TargetAnchor _target;
    private nint _mouseHook;
    private bool _stayOpen, _closing, _dragging;
    private string? _selectedTag;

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
        Width = 468;
        Height = 560;
        MinWidth = 380;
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

        var shell = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10) };
        shell.SetResourceReference(Border.BackgroundProperty, "WarmCanvas");
        shell.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var dock = new DockPanel { LastChildFill = true };

        // 顶部标题与控制条（支持拖动）
        var topBar = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(12, 8, 10, 8) };
        topBar.SetResourceReference(Border.BackgroundProperty, "WarmShell");
        topBar.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        topBar.MouseLeftButtonDown += OnHeaderDrag;

        var topDock = new DockPanel { LastChildFill = true };

        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var grabBtn = CardMarkdownRenderer.CreateMiniActionButton("抓取选词", () => _ = GrabSelectionAsync());
        grabBtn.ToolTip = "抓取唤起浮窗前的前台窗口选中文字";
        _stayButton = CardMarkdownRenderer.CreateMiniActionButton("固定", ToggleStayOpen);
        _stayButton.ToolTip = "固定浮窗（点击外部不自动收起）";
        var expandBtn = CardMarkdownRenderer.CreateMiniActionButton("工作台", () =>
        {
            Hide();
            _expandToWorkbench();
        });
        rightButtons.Children.Add(grabBtn);
        rightButtons.Children.Add(_stayButton);
        rightButtons.Children.Add(expandBtn);
        DockPanel.SetDock(rightButtons, Dock.Right);
        topDock.Children.Add(rightButtons);

        var titleText = new TextBlock { Text = "速记", FontSize = 13.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(titleText, Dock.Left);
        topDock.Children.Add(titleText);

        var searchWrap = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(0, 0, 6, 0)
        };
        searchWrap.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        searchWrap.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        _searchBox = new TextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "筛选卡片正文或 #标签"
        };
        _searchBox.SetResourceReference(Control.ForegroundProperty, "WarmInk");
        _searchBox.TextChanged += (_, _) => RefreshList();
        searchWrap.Child = _searchBox;
        topDock.Children.Add(searchWrap);

        topBar.Child = topDock;
        DockPanel.SetDock(topBar, Dock.Top);
        dock.Children.Add(topBar);

        // 顶部发卡框
        var composerWrap = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(10, 9, 10, 9) };
        composerWrap.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        _composer = new NoteComposerControl(_service, compact: true);
        _composer.SubmittedNotice += SetFooterStatus;
        composerWrap.Child = _composer;
        DockPanel.SetDock(composerWrap, Dock.Top);
        dock.Children.Add(composerWrap);

        // 底部提示栏
        var footer = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(12, 5, 12, 5) };
        footer.SetResourceReference(Border.BackgroundProperty, "WarmShell");
        footer.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        var footerDock = new DockPanel { LastChildFill = true };
        var escHint = new TextBlock { Text = "Esc 收起 · 自动保留草稿", FontSize = 11 };
        escHint.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        DockPanel.SetDock(escHint, Dock.Right);
        footerDock.Children.Add(escHint);
        _footerStatus = new TextBlock { Text = "点击卡片「回贴」可直接粘贴回上一个窗口", FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        _footerStatus.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        footerDock.Children.Add(_footerStatus);
        footer.Child = footerDock;
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);

        // 卡片流主体
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(10, 10, 10, 6) };
        _cardList = new StackPanel();
        scroll.Content = _cardList;
        dock.Children.Add(scroll);

        shell.Child = dock;
        Content = shell;

        PreviewKeyDown += OnWindowKeyDown;
        Deactivated += (_, _) => HideIfAllowed();
        IsVisibleChanged += OnVisibilityChanged;
        _service.Changed += RefreshList;
    }

    public void ShowAtTarget()
    {
        _target = ClipboardTargetPaster.CaptureTarget();
        _selectedTag = null;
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

    public void ShutdownClose()
    {
        _closing = true;
        UninstallMouseHook();
        _service.Changed -= RefreshList;
        Close();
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
                Text = _selectedTag != null ? $"标签 #{_selectedTag} 下暂无卡片（再次点击清除筛选）" : "暂无速记卡片，直接在上方输入并按 Ctrl+Enter 存入。",
                FontSize = 12.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 24, 0, 12),
                TextWrapping = TextWrapping.Wrap
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            _cardList.Children.Add(empty);
            return;
        }

        // 浮窗优先展示最近 40 张卡片，保持弹出与渲染毫秒级响应。
        var limit = Math.Min(cards.Length, 40);
        for (var i = 0; i < limit; i++)
        {
            var card = cards[i];
            _cardList.Children.Add(new NoteCardControl(
                card,
                _service,
                showPasteBack: true,
                batchMode: false,
                isSelected: false,
                onSelectChanged: null,
                onEdit: c => _composer.BeginEdit(c),
                onPasteBack: PasteCardBack,
                onSelectTag: tag =>
                {
                    _selectedTag = string.Equals(_selectedTag, tag, StringComparison.OrdinalIgnoreCase) ? null : tag;
                    SetFooterStatus(_selectedTag != null ? $"已按 #{_selectedTag} 筛选" : "已显示全部卡片");
                    RefreshList();
                },
                onNotify: SetFooterStatus));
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
        _stayButton.SetResourceReference(Control.BackgroundProperty, _stayOpen ? "WarmSelected" : "WarmResult");
        _stayButton.SetResourceReference(Control.ForegroundProperty, _stayOpen ? "WarmSelectedText" : "WarmInk");
        SetFooterStatus(_stayOpen ? "已固定浮窗（点击外部不自动收起）" : "已恢复点击外部自动收起");
    }

    private void SetFooterStatus(string message) => _footerStatus.Text = message;

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_composer.IsEditing)
        {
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
        if (_closing || _stayOpen || _dragging || !IsVisible) return;
        Hide();
    }

    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible) InstallMouseHook();
        else UninstallMouseHook();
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
            IsVisible && !_stayOpen && !_dragging)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0 && GetWindowRect(hwnd, out var rect))
            {
                var x = Marshal.ReadInt32(data, 0);
                var y = Marshal.ReadInt32(data, 4);
                if (x < rect.Left || x >= rect.Right || y < rect.Top || y >= rect.Bottom)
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
}
