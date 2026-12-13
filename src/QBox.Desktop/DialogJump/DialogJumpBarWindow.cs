using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using QBox.Core.DialogJump;
using QBox.Core.Search;

namespace QBox.Desktop.DialogJump;

/// <summary>
/// 吸附在系统「打开 / 保存 / 选择文件夹」对话框边缘的 WarmTheme 极简跳转轻条，
/// 内置本地 NTFS 快搜下拉、一键切到资源管理器与分组目录（1-9 键）快选菜单。
/// </summary>
internal sealed class DialogJumpBarWindow : Window
{
    private const double CardHeight = 38;
    private const double OuterPaddingLeft = 8;
    private const double OuterPaddingTop = 4;
    private const double OuterPaddingRight = 8;
    private const double OuterPaddingBottom = 10;

    private readonly Func<string, FileDialogKind, int, CancellationToken, Task<IReadOnlyList<SearchHit>>> _searchProvider;
    private readonly Func<bool> _isIndexReady;
    private readonly Action<string> _onJumpPath;
    private readonly Action _onExplorerButtonClick;
    private readonly Func<Task<IReadOnlyList<DialogJumpEntry>>> _loadQuickEntries;
    private readonly Func<string, bool> _onToggleFavorite;
    private readonly Action _onDismissForDialog;
    private readonly Action _onReturnFocusToDialog;

    private readonly Border _cardBorder;
    private readonly TextBox _searchBox;
    private readonly TextBlock _placeholderText;
    private readonly Button _explorerButton;
    private readonly TextBlock _explorerLabel;
    private readonly Border _hotkeyChip;
    private readonly TextBlock _hotkeyBadge;
    private readonly Button _menuButton;
    private readonly Border _toastOverlay;
    private readonly TextBlock _toastText;

    private readonly Popup _searchPopup;
    private readonly Border _searchPopupBorder;
    private readonly StackPanel _searchListPanel;
    private readonly TextBlock _searchEmptyText;

    private readonly Popup _menuPopup;
    private readonly Border _menuPopupBorder;
    private readonly StackPanel _menuListPanel;

    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromMilliseconds(2200) };
    private CancellationTokenSource? _searchCts;
    private readonly List<(Border Row, Border? KeyBadge, TextBlock? KeyNum, TextBlock NameBlock)> _menuRowVisuals = [];
    private readonly List<(Border Row, TextBlock NameBlock)> _searchRowVisuals = [];
    private IReadOnlyList<SearchHit> _searchHits = [];
    private int _selectedSearchIndex = -1;
    private IReadOnlyList<DialogJumpEntry> _menuEntries = [];
    private int _selectedMenuIndex = -1;
    private FileDialogKind _dialogKind = FileDialogKind.OpenFile;
    private DialogJumpFileAction _fileAction = DialogJumpFileAction.FillOnly;
    private string _hotkeyDisplay = "Ctrl+G";
    private long _menuClosedAtTicks;
    private bool _allowClose;

    public bool IsAnyPopupOpen => _searchPopup.IsOpen || _menuPopup.IsOpen;

    public DialogJumpBarWindow(
        Func<string, FileDialogKind, int, CancellationToken, Task<IReadOnlyList<SearchHit>>> searchProvider,
        Func<bool> isIndexReady,
        Action<string> onJumpPath,
        Action onExplorerButtonClick,
        Func<Task<IReadOnlyList<DialogJumpEntry>>> loadQuickEntries,
        Func<string, bool> onToggleFavorite,
        Action onDismissForDialog,
        Action onReturnFocusToDialog)
    {
        _searchProvider = searchProvider;
        _isIndexReady = isIndexReady;
        _onJumpPath = onJumpPath;
        _onExplorerButtonClick = onExplorerButtonClick;
        _loadQuickEntries = loadQuickEntries;
        _onToggleFavorite = onToggleFavorite;
        _onDismissForDialog = onDismissForDialog;
        _onReturnFocusToDialog = onReturnFocusToDialog;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Height = CardHeight + OuterPaddingTop + OuterPaddingBottom;
        Width = 560 + OuterPaddingLeft + OuterPaddingRight;

        // 构造主体吸附卡片，完全使用 WarmTheme 动态资源以实时同步浅色/深色模式。
        _cardBorder = new Border
        {
            Height = CardHeight,
            Margin = new Thickness(OuterPaddingLeft, OuterPaddingTop, OuterPaddingRight, OuterPaddingBottom),
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect
            {
                Color = Color.FromRgb(0x2B, 0x26, 0x23),
                BlurRadius = 12,
                ShadowDepth = 2,
                Opacity = 0.14
            }
        };
        _cardBorder.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        _cardBorder.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var rootGrid = new Grid();
        var mainGrid = new Grid { Margin = new Thickness(8, 0, 6, 0) };
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 品牌徽标 + 搜索图标
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 搜索输入
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 分隔线
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 资源管理器直达
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 目录菜单
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 临时隐藏

        // 左侧品牌徽标与搜索放大镜
        var brandWrap = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        var brandBadge = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(5),
            Margin = new Thickness(0, 0, 6, 0),
            ToolTip = "QBox 文件对话框极速跳转"
        };
        brandBadge.SetResourceReference(Border.BackgroundProperty, "WarmSelected");
        var brandLetter = new TextBlock
        {
            Text = "Q",
            FontFamily = new FontFamily("Bahnschrift"),
            FontWeight = FontWeights.Bold,
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        brandLetter.SetResourceReference(TextBlock.ForegroundProperty, "WarmSelectedText");
        brandBadge.Child = brandLetter;
        brandWrap.Children.Add(brandBadge);

        var searchIcon = CreateVectorIcon("M6.5,2 A4.5,4.5 0 1 0 6.5,11 A4.5,4.5 0 1 0 6.5,2 M10,10 L14.5,14.5", 13.5, "WarmMuted");
        brandWrap.Children.Add(searchIcon);
        Grid.SetColumn(brandWrap, 0);
        mainGrid.Children.Add(brandWrap);

        // 内嵌快搜框 + 占位提示
        var searchHost = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        _placeholderText = new TextBlock
        {
            Text = "输入目录或文件名极速跳转…",
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _placeholderText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");

        _searchBox = new TextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(0),
            CaretBrush = (Brush)Application.Current.FindResource("WarmAccent")
        };
        _searchBox.SetResourceReference(TextBox.ForegroundProperty, "WarmInk");
        _searchBox.SetResourceReference(TextBox.CaretBrushProperty, "WarmAccent");
        SpellCheck.SetIsEnabled(_searchBox, false);
        _searchBox.TextChanged += OnSearchTextChanged;
        _searchBox.PreviewKeyDown += OnSearchBoxKeyDown;
        _searchBox.GotKeyboardFocus += (_, _) => _cardBorder.SetResourceReference(Border.BorderBrushProperty, "WarmAccent");
        _searchBox.LostKeyboardFocus += (_, _) => _cardBorder.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        searchHost.Children.Add(_placeholderText);
        searchHost.Children.Add(_searchBox);
        Grid.SetColumn(searchHost, 1);
        mainGrid.Children.Add(searchHost);

        // 竖向分隔线
        var divider = new Border
        {
            Width = 1,
            Height = 16,
            Margin = new Thickness(2, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        divider.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
        Grid.SetColumn(divider, 2);
        mainGrid.Children.Add(divider);

        // 一键切到资源管理器按钮
        var explorerContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        explorerContent.Children.Add(CreateVectorIcon("M1.5,3.5 H6 L7.5,5.2 H14.5 V12.5 H1.5 Z", 13, "WarmAccent"));
        _explorerLabel = new TextBlock
        {
            Text = "常用目录",
            FontSize = 12,
            Margin = new Thickness(5, 0, 5, 0),
            MaxWidth = 116,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        _explorerLabel.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
        explorerContent.Children.Add(_explorerLabel);

        _hotkeyChip = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4, 1, 4, 1),
            VerticalAlignment = VerticalAlignment.Center
        };
        _hotkeyChip.SetResourceReference(Border.BackgroundProperty, "WarmShell");
        _hotkeyBadge = new TextBlock { Text = _hotkeyDisplay, FontSize = 10.5, FontWeight = FontWeights.Medium };
        _hotkeyBadge.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        _hotkeyChip.Child = _hotkeyBadge;
        explorerContent.Children.Add(_hotkeyChip);

        _explorerButton = CreateBarButton(explorerContent, "一键切换到最近打开的资源管理器目录");
        _explorerButton.Click += (_, _) => _onExplorerButtonClick();
        Grid.SetColumn(_explorerButton, 3);
        mainGrid.Children.Add(_explorerButton);

        // 目录菜单按钮
        var menuContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var menuText = new TextBlock { Text = "目录", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        menuText.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
        menuContent.Children.Add(menuText);
        var menuArrow = new TextBlock
        {
            Text = " ▾",
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        menuArrow.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        menuContent.Children.Add(menuArrow);
        _menuButton = CreateBarButton(menuContent, "查看已打开的资源管理器、收藏与最近跳转目录");
        _menuButton.Margin = new Thickness(2, 0, 2, 0);
        _menuButton.Click += async (_, _) => await ToggleQuickMenuAsync();
        Grid.SetColumn(_menuButton, 4);
        mainGrid.Children.Add(_menuButton);

        // 临时关闭按钮
        var closeText = new TextBlock { Text = "×", FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        closeText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        var closeButton = CreateBarButton(closeText, "本次对话框隐藏跳转条");
        closeButton.Padding = new Thickness(5, 2, 5, 2);
        closeButton.Click += (_, _) => _onDismissForDialog();
        Grid.SetColumn(closeButton, 5);
        mainGrid.Children.Add(closeButton);

        rootGrid.Children.Add(mainGrid);

        // 轻提示覆盖层（跳转成功 / 管理员降级时短暂展示，不打断操作）
        _toastOverlay = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 0, 12, 0),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _toastOverlay.SetResourceReference(Border.BackgroundProperty, "WarmSelected");
        var toastRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var toastDot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        toastDot.SetResourceReference(Ellipse.FillProperty, "WarmAccent");
        _toastText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _toastText.SetResourceReference(TextBlock.ForegroundProperty, "WarmSelectedText");
        toastRow.Children.Add(toastDot);
        toastRow.Children.Add(_toastText);
        _toastOverlay.Child = toastRow;
        rootGrid.Children.Add(_toastOverlay);

        _cardBorder.Child = rootGrid;
        Content = _cardBorder;

        // 内嵌快搜结果下拉浮层
        _searchListPanel = new StackPanel();
        _searchEmptyText = new TextBlock
        {
            Text = "未找到匹配的本地目录或文件",
            FontSize = 12,
            Padding = new Thickness(12, 10, 12, 10),
            Visibility = Visibility.Collapsed
        };
        _searchEmptyText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        var searchPopupContent = new StackPanel();
        searchPopupContent.Children.Add(_searchListPanel);
        searchPopupContent.Children.Add(_searchEmptyText);

        _searchPopupBorder = CreatePopupFrame(searchPopupContent);
        _searchPopup = new Popup
        {
            PlacementTarget = _cardBorder,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 4,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            Child = _searchPopupBorder
        };

        // 目录快选分组浮层（支持 1-9 数字键与星标收藏）
        _menuListPanel = new StackPanel();
        var menuScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = 360,
            Content = _menuListPanel
        };
        _menuPopupBorder = CreatePopupFrame(menuScroll);
        _menuPopupBorder.Width = 360;
        _menuPopupBorder.Focusable = true;
        _menuPopupBorder.PreviewKeyDown += OnQuickMenuKeyDown;

        _menuPopup = new Popup
        {
            PlacementTarget = _menuButton,
            Placement = PlacementMode.Bottom,
            HorizontalOffset = -270,
            VerticalOffset = 4,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            Child = _menuPopupBorder
        };
        _menuPopup.Opened += (_, _) =>
        {
            _menuPopupBorder.Focus();
            Keyboard.Focus(_menuPopupBorder);
        };
        _menuPopup.Closed += (_, _) => _menuClosedAtTicks = Environment.TickCount64;

        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _toastOverlay.Visibility = Visibility.Collapsed;
        };

        Closing += (_, args) =>
        {
            if (!_allowClose)
            {
                args.Cancel = true;
                HideBar();
            }
        };
    }

    public bool IsOwnedWindowHandle(nint hwnd)
    {
        if (hwnd == 0) return false;
        var myHandle = new WindowInteropHelper(this).Handle;
        if (myHandle != 0 && hwnd == myHandle) return true;
        if (_searchPopup.IsOpen && _searchPopup.Child != null &&
            PresentationSource.FromVisual(_searchPopup.Child) is HwndSource sp && sp.Handle == hwnd)
            return true;
        if (_menuPopup.IsOpen && _menuPopup.Child != null &&
            PresentationSource.FromVisual(_menuPopup.Child) is HwndSource mp && mp.Handle == hwnd)
            return true;
        return false;
    }

    public void UpdatePreferences(string hotkeyDisplay, DialogJumpFileAction fileAction)
    {
        _hotkeyDisplay = string.IsNullOrWhiteSpace(hotkeyDisplay) ? "未启用" : hotkeyDisplay;
        _fileAction = fileAction;
        _hotkeyBadge.Text = _hotkeyDisplay;
        _hotkeyChip.Visibility = string.IsNullOrWhiteSpace(hotkeyDisplay) ? Visibility.Collapsed : Visibility.Visible;
    }

    public void UpdateContext(FileDialogKind kind, string? topExplorerFolder)
    {
        _dialogKind = kind;
        _placeholderText.Text = kind switch
        {
            FileDialogKind.SaveFile => "输入目标文件夹，保存路径直达（保留文件名）…",
            FileDialogKind.SelectFolder => "输入目标文件夹名称极速定位…",
            _ => "输入目录或文件名极速跳转…"
        };

        if (!string.IsNullOrWhiteSpace(topExplorerFolder))
        {
            var shortName = DialogJumpRules.GetDisplayName(topExplorerFolder);
            _explorerLabel.Text = "切到 " + shortName;
            _explorerButton.ToolTip = $"一键跳转到资源管理器目录：{topExplorerFolder}";
        }
        else
        {
            _explorerLabel.Text = "常用目录";
            _explorerButton.ToolTip = "打开收藏与最近跳转目录菜单";
        }
    }

    /// <summary>
    /// 按目标对话框的物理屏幕矩形（DWM 可见边界）与目标窗口真实 DPI 精准定位吸附条，
    /// 兼容多显示器混合 DPI，并在底部空间不足时自动切到顶部。
    /// </summary>
    public void PositionForDialog(nint dialogHwnd, DialogJumpRect dialogPhysicalBounds, bool showWithoutActivating)
    {
        if (!dialogPhysicalBounds.IsValid) return;

        // 优先取目标对话框自身 DPI，避免吸附条未显示或跨屏时误用主屏 DPI 导致错位。
        var targetScale = GetDialogDpiScale(dialogHwnd);
        var dialogDipWidth = Math.Max(320, dialogPhysicalBounds.Width / targetScale);
        var cardDipWidth = Math.Clamp(dialogDipWidth, 420, 820);
        var totalDipWidth = cardDipWidth + OuterPaddingLeft + OuterPaddingRight;
        var totalDipHeight = CardHeight + OuterPaddingTop + OuterPaddingBottom;

        var physPadLeft = (int)Math.Round(OuterPaddingLeft * targetScale);
        var physPadTop = (int)Math.Round(OuterPaddingTop * targetScale);
        var physPadRight = (int)Math.Round(OuterPaddingRight * targetScale);
        var physCardHeight = (int)Math.Round(CardHeight * targetScale);
        var physTotalWidth = (int)Math.Round(totalDipWidth * targetScale);
        var physTotalHeight = (int)Math.Round(totalDipHeight * targetScale);
        var physGap = (int)Math.Round(4 * targetScale);
        var physCardWidth = physTotalWidth - physPadLeft - physPadRight;

        var workPhys = GetMonitorWorkAreaPhysical(dialogPhysicalBounds);
        var physLeft = dialogPhysicalBounds.Left + (dialogPhysicalBounds.Width - physCardWidth) / 2 - physPadLeft;
        var minPhysLeft = workPhys.Left - physPadLeft + physGap;
        var maxPhysLeft = Math.Max(minPhysLeft, workPhys.Right - physTotalWidth + physPadRight - physGap);
        physLeft = Math.Clamp(physLeft, minPhysLeft, maxPhysLeft);

        var preferBottomTop = dialogPhysicalBounds.Bottom + physGap - physPadTop;
        int physTop;
        if (preferBottomTop + physCardHeight + physPadTop <= workPhys.Bottom - 2)
            physTop = preferBottomTop;
        else
            physTop = Math.Max(workPhys.Top + 2, dialogPhysicalBounds.Top - physCardHeight - physGap - physPadTop);

        var handle = new WindowInteropHelper(this).EnsureHandle();
        var moved = GetWindowRect(handle, out var currentRect) &&
                    (Math.Abs(currentRect.Left - physLeft) > 2 || Math.Abs(currentRect.Top - physTop) > 2);
        if (!showWithoutActivating && moved)
        {
            // 对话框被拖动时先收起展开中的下拉浮层，避免浮层停留在旧坐标。
            _searchPopup.IsOpen = false;
            _menuPopup.IsOpen = false;
        }

        Width = totalDipWidth;
        Height = totalDipHeight;
        _searchPopupBorder.Width = cardDipWidth;

        if (!IsVisible && showWithoutActivating)
        {
            ShowActivated = false;
            Show();
        }

        // 直接以物理像素调用 SetWindowPos（SWP_NOACTIVATE），消除混合 DPI 跨屏时的 WPF 逻辑坐标偏移。
        if (handle != 0)
            SetWindowPos(handle, -1, physLeft, physTop, physTotalWidth, physTotalHeight, 0x0010 | (showWithoutActivating ? 0x0040U : 0U));
    }

    public void HideBar()
    {
        _searchCts?.Cancel();
        _searchPopup.IsOpen = false;
        _menuPopup.IsOpen = false;
        _toastTimer.Stop();
        _toastOverlay.Visibility = Visibility.Collapsed;
        if (_searchBox.Text.Length > 0)
            _searchBox.Text = "";
        if (IsVisible)
            Hide();
    }

    public void ShowToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _toastText.Text = message;
        _toastOverlay.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    public async Task OpenQuickMenuAsync()
    {
        _searchPopup.IsOpen = false;
        await ReloadQuickMenuAsync();
        if (!IsVisible) Show();
        // Ctrl+G 在外部对话框前台触发多目录快选时，需将吸附条置为前台以直接接收 1-9/方向键/Esc 输入。
        ActivateForInput();
        _menuPopup.IsOpen = true;
    }

    private void ActivateForInput()
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        if (handle != 0)
        {
            var fg = GetForegroundWindow();
            var curThread = GetCurrentThreadId();
            var fgThread = fg != 0 && fg != handle ? GetWindowThreadProcessId(fg, out _) : 0;
            if (fgThread != 0 && fgThread != curThread && AttachThreadInput(curThread, fgThread, true))
            {
                try { SetForegroundWindow(handle); }
                finally { AttachThreadInput(curThread, fgThread, false); }
            }
            else
            {
                SetForegroundWindow(handle);
            }
        }
        Activate();
    }

    public void ShutdownClose()
    {
        _allowClose = true;
        _searchCts?.Cancel();
        _toastTimer.Stop();
        Close();
    }

    private async Task ToggleQuickMenuAsync()
    {
        // StaysOpen=false 时二次点击按钮会先在 MouseDown 关闭 Popup，再触发 Click；短时间内不再重开实现正常开关切换。
        if (_menuPopup.IsOpen || Environment.TickCount64 - _menuClosedAtTicks < 220)
        {
            _menuPopup.IsOpen = false;
            return;
        }
        await OpenQuickMenuAsync();
    }

    private async Task ReloadQuickMenuAsync(string? preserveSelectedPath = null)
    {
        _menuEntries = await _loadQuickEntries();
        if (!string.IsNullOrEmpty(preserveSelectedPath))
        {
            var preserved = -1;
            for (var i = 0; i < _menuEntries.Count; i++)
            {
                if (string.Equals(_menuEntries[i].Path, preserveSelectedPath, StringComparison.OrdinalIgnoreCase))
                {
                    preserved = i;
                    break;
                }
            }
            _selectedMenuIndex = preserved >= 0 ? preserved : (_menuEntries.Count > 0 ? Math.Clamp(_selectedMenuIndex, 0, _menuEntries.Count - 1) : -1);
        }
        else
        {
            _selectedMenuIndex = _menuEntries.Count > 0 ? 0 : -1;
        }
        RenderQuickMenu();
    }

    private void RenderQuickMenu()
    {
        _menuListPanel.Children.Clear();
        _menuRowVisuals.Clear();
        if (_menuEntries.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "暂无可跳转目录，可直接在左侧输入搜索全盘目录",
                FontSize = 12,
                Padding = new Thickness(12, 14, 12, 14),
                TextWrapping = TextWrapping.Wrap
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            _menuListPanel.Children.Add(empty);
            return;
        }

        DialogJumpSource? currentGroup = null;
        for (var i = 0; i < _menuEntries.Count; i++)
        {
            var entry = _menuEntries[i];
            if (currentGroup != entry.Source)
            {
                currentGroup = entry.Source;
                var heading = new TextBlock
                {
                    Text = entry.Source switch
                    {
                        DialogJumpSource.Explorer => "已打开的资源管理器",
                        DialogJumpSource.Favorite => "收藏目录",
                        DialogJumpSource.Recent => "最近跳转",
                        _ => "常用目录"
                    },
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(10, i == 0 ? 6 : 10, 10, 4)
                };
                heading.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
                _menuListPanel.Children.Add(heading);
            }

            var rowIndex = i;
            var rowBorder = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(8, 6, 6, 6),
                Margin = new Thickness(4, 1, 4, 1),
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent
            };

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Border? keyBadge = null;
            TextBlock? keyNum = null;
            if (rowIndex < 9)
            {
                keyBadge = new Border
                {
                    Width = 19,
                    Height = 19,
                    CornerRadius = new CornerRadius(5),
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                keyNum = new TextBlock
                {
                    Text = (rowIndex + 1).ToString(),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                keyBadge.Child = keyNum;
                Grid.SetColumn(keyBadge, 0);
                rowGrid.Children.Add(keyBadge);
            }
            else
            {
                var folderIcon = CreateVectorIcon("M1.5,3.5 H6 L7.5,5.2 H14.5 V12.5 H1.5 Z", 14, "WarmMuted");
                folderIcon.Margin = new Thickness(2, 0, 9, 0);
                Grid.SetColumn(folderIcon, 0);
                rowGrid.Children.Add(folderIcon);
            }

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var nameBlock = new TextBlock
            {
                Text = entry.DisplayName,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var pathBlock = new TextBlock
            {
                Text = entry.Path,
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 1, 0, 0)
            };
            pathBlock.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            textStack.Children.Add(nameBlock);
            textStack.Children.Add(pathBlock);
            Grid.SetColumn(textStack, 1);
            rowGrid.Children.Add(textStack);

            // 收藏星标按钮（点击不关闭菜单，立即刷新分组）
            var starBtn = new Button
            {
                Content = entry.IsFavorite ? "★" : "☆",
                FontSize = 13,
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Focusable = false,
                ToolTip = entry.IsFavorite ? "取消收藏" : "收藏此目录"
            };
            starBtn.SetResourceReference(Button.ForegroundProperty, entry.IsFavorite ? "WarmAccent" : "WarmMuted");
            starBtn.Click += async (_, args) =>
            {
                args.Handled = true;
                _onToggleFavorite(entry.Path);
                await ReloadQuickMenuAsync(entry.Path);
            };
            Grid.SetColumn(starBtn, 2);
            rowGrid.Children.Add(starBtn);

            rowBorder.Child = rowGrid;
            _menuRowVisuals.Add((rowBorder, keyBadge, keyNum, nameBlock));

            rowBorder.MouseEnter += (_, _) =>
            {
                if (_selectedMenuIndex != rowIndex)
                {
                    _selectedMenuIndex = rowIndex;
                    UpdateQuickMenuSelectionVisuals();
                }
            };
            rowBorder.MouseLeftButtonUp += (_, args) =>
            {
                if (args.Handled) return;
                SelectQuickMenuEntry(rowIndex);
            };
            _menuListPanel.Children.Add(rowBorder);
        }

        UpdateQuickMenuSelectionVisuals();

        // 底部快捷键操作提示
        var footer = new Border
        {
            Margin = new Thickness(6, 6, 6, 4),
            Padding = new Thickness(6, 5, 6, 2),
            BorderThickness = new Thickness(0, 1, 0, 0)
        };
        footer.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        var hint = new TextBlock
        {
            Text = "按 1～9 一键跳转 · ↑↓ 选择 · Enter 确认 · 点击 ★ 收藏",
            FontSize = 10.5
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        footer.Child = hint;
        _menuListPanel.Children.Add(footer);
    }

    private void UpdateQuickMenuSelectionVisuals()
    {
        for (var i = 0; i < _menuRowVisuals.Count; i++)
        {
            var (row, badge, num, name) = _menuRowVisuals[i];
            var selected = i == _selectedMenuIndex;
            if (selected) row.SetResourceReference(Border.BackgroundProperty, "WarmSelected");
            else row.Background = Brushes.Transparent;
            name.SetResourceReference(TextBlock.ForegroundProperty, selected ? "WarmSelectedText" : "WarmInk");
            badge?.SetResourceReference(Border.BackgroundProperty, selected ? "WarmAccent" : "WarmShell");
            num?.SetResourceReference(TextBlock.ForegroundProperty, selected ? "WarmOnAccent" : "WarmMuted");
        }
    }

    private void OnQuickMenuKeyDown(object sender, KeyEventArgs e)
    {
        if (!_menuPopup.IsOpen) return;
        if (e.Key == Key.Escape)
        {
            _menuPopup.IsOpen = false;
            _onReturnFocusToDialog();
            e.Handled = true;
            return;
        }
        if (e.Key is >= Key.D1 and <= Key.D9)
        {
            var idx = (int)(e.Key - Key.D1);
            if (idx < _menuEntries.Count)
            {
                SelectQuickMenuEntry(idx);
                e.Handled = true;
            }
            return;
        }
        if (e.Key is >= Key.NumPad1 and <= Key.NumPad9)
        {
            var idx = (int)(e.Key - Key.NumPad1);
            if (idx < _menuEntries.Count)
            {
                SelectQuickMenuEntry(idx);
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.Down && _menuEntries.Count > 0)
        {
            _selectedMenuIndex = (_selectedMenuIndex + 1) % _menuEntries.Count;
            UpdateQuickMenuSelectionVisuals();
            e.Handled = true;
        }
        else if (e.Key == Key.Up && _menuEntries.Count > 0)
        {
            _selectedMenuIndex = (_selectedMenuIndex - 1 + _menuEntries.Count) % _menuEntries.Count;
            UpdateQuickMenuSelectionVisuals();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _selectedMenuIndex >= 0 && _selectedMenuIndex < _menuEntries.Count)
        {
            SelectQuickMenuEntry(_selectedMenuIndex);
            e.Handled = true;
        }
    }

    private void SelectQuickMenuEntry(int index)
    {
        if ((uint)index >= _menuEntries.Count) return;
        var path = _menuEntries[index].Path;
        _menuPopup.IsOpen = false;
        _onJumpPath(path);
    }

    private async void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        var query = _searchBox.Text.Trim();
        _placeholderText.Visibility = _searchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var previousCts = _searchCts;
        _searchCts = null;
        if (previousCts != null)
        {
            previousCts.Cancel();
            previousCts.Dispose();
        }

        if (query.Length == 0)
        {
            _searchHits = [];
            _selectedSearchIndex = -1;
            _searchPopup.IsOpen = false;
            return;
        }

        _menuPopup.IsOpen = false;
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        try
        {
            // 轻量防抖，避免中文输入法连续击键时每键触发全盘索引扫描。
            await Task.Delay(55, cts.Token);
            var hits = await _searchProvider(query, _dialogKind, 8, cts.Token);
            if (cts.IsCancellationRequested) return;
            _searchHits = hits;
            _selectedSearchIndex = hits.Count > 0 ? 0 : -1;
            _searchEmptyText.Text = _isIndexReady() ? "未找到匹配的本地目录或文件" : "索引正在加载中，请稍候…";
            RenderSearchResults();
            _searchPopup.IsOpen = true;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void RenderSearchResults()
    {
        _searchListPanel.Children.Clear();
        _searchRowVisuals.Clear();
        _searchEmptyText.Visibility = _searchHits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        for (var i = 0; i < _searchHits.Count; i++)
        {
            var idx = i;
            var hit = _searchHits[i];
            var isDir = hit.Candidate.Kind == SearchItemKind.Directory;

            var row = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(9, 6, 9, 6),
                Margin = new Thickness(4, 1, 4, 1),
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconData = isDir
                ? "M1.5,3.5 H6 L7.5,5.2 H14.5 V12.5 H1.5 Z"
                : "M3.5,1.5 H10 L13,4.5 V14.5 H3.5 Z M10,1.5 V4.5 H13";
            var icon = CreateVectorIcon(iconData, 14, isDir ? "WarmAccent" : "WarmMuted");
            icon.Margin = new Thickness(0, 0, 9, 0);
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);

            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            var nameBlock = new TextBlock
            {
                Text = hit.Candidate.Name,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var parentPath = System.IO.Path.GetDirectoryName(hit.Candidate.Target) ?? hit.Candidate.Target;
            var pathBlock = new TextBlock
            {
                Text = parentPath,
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 1, 0, 0)
            };
            pathBlock.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            stack.Children.Add(nameBlock);
            stack.Children.Add(pathBlock);
            Grid.SetColumn(stack, 1);
            grid.Children.Add(stack);

            var pill = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 2, 6, 2),
                VerticalAlignment = VerticalAlignment.Center
            };
            pill.SetResourceReference(Border.BackgroundProperty, isDir ? "WarmSelected" : "WarmShell");
            var pillText = new TextBlock
            {
                Text = isDir
                    ? "跳转目录"
                    : (_fileAction == DialogJumpFileAction.FillAndConfirm && _dialogKind == FileDialogKind.OpenFile ? "打开文件" : "定位文件"),
                FontSize = 10.5,
                FontWeight = FontWeights.Medium
            };
            pillText.SetResourceReference(TextBlock.ForegroundProperty, isDir ? "WarmSelectedText" : "WarmMuted");
            pill.Child = pillText;
            Grid.SetColumn(pill, 2);
            grid.Children.Add(pill);

            row.Child = grid;
            _searchRowVisuals.Add((row, nameBlock));

            row.MouseEnter += (_, _) =>
            {
                if (_selectedSearchIndex != idx)
                {
                    _selectedSearchIndex = idx;
                    UpdateSearchSelectionVisuals();
                }
            };
            row.MouseLeftButtonDown += (_, args) =>
            {
                args.Handled = true;
                ExecuteSearchJump(idx);
            };
            _searchListPanel.Children.Add(row);
        }

        UpdateSearchSelectionVisuals();
    }

    private void UpdateSearchSelectionVisuals()
    {
        for (var i = 0; i < _searchRowVisuals.Count; i++)
        {
            var (row, name) = _searchRowVisuals[i];
            var selected = i == _selectedSearchIndex;
            if (selected) row.SetResourceReference(Border.BackgroundProperty, "WarmSelected");
            else row.Background = Brushes.Transparent;
            name.SetResourceReference(TextBlock.ForegroundProperty, selected ? "WarmSelectedText" : "WarmInk");
        }
    }

    private void OnSearchBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_searchPopup.IsOpen || _searchBox.Text.Length > 0)
            {
                _searchPopup.IsOpen = false;
                _searchBox.Text = "";
            }
            else
            {
                _onReturnFocusToDialog();
            }
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Down && _searchHits.Count > 0)
        {
            _selectedSearchIndex = (_selectedSearchIndex + 1) % _searchHits.Count;
            UpdateSearchSelectionVisuals();
            e.Handled = true;
        }
        else if (e.Key == Key.Up && _searchHits.Count > 0)
        {
            _selectedSearchIndex = (_selectedSearchIndex - 1 + _searchHits.Count) % _searchHits.Count;
            UpdateSearchSelectionVisuals();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _selectedSearchIndex >= 0 && _selectedSearchIndex < _searchHits.Count)
        {
            ExecuteSearchJump(_selectedSearchIndex);
            e.Handled = true;
        }
    }

    private void ExecuteSearchJump(int index)
    {
        if ((uint)index >= _searchHits.Count) return;
        var target = _searchHits[index].Candidate.Target;
        _searchPopup.IsOpen = false;
        _searchBox.Text = "";
        _onJumpPath(target);
    }

    private static Button CreateBarButton(UIElement content, string tooltip)
    {
        var button = new Button
        {
            Content = content,
            Padding = new Thickness(7, 4, 7, 4),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = tooltip,
            VerticalAlignment = VerticalAlignment.Center
        };
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.Name = "BtnBg";
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        borderFactory.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));
        borderFactory.SetValue(Border.BackgroundProperty, Brushes.Transparent);

        var presenterFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        presenterFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenterFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(presenterFactory);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = borderFactory };
        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("WarmShell"), "BtnBg"));
        template.Triggers.Add(hoverTrigger);
        button.Template = template;
        return button;
    }

    private static Border CreatePopupFrame(UIElement child)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2, 4, 2, 4),
            Margin = new Thickness(6, 2, 6, 10),
            Child = child,
            Effect = new DropShadowEffect
            {
                Color = Color.FromRgb(0x2B, 0x26, 0x23),
                BlurRadius = 16,
                ShadowDepth = 4,
                Opacity = 0.16
            }
        };
        border.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        border.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        return border;
    }

    private static System.Windows.Shapes.Path CreateVectorIcon(string geometryData, double size, string brushResourceKey)
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(geometryData),
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.45,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false
        };
        path.SetResourceReference(System.Windows.Shapes.Path.StrokeProperty, brushResourceKey);
        return path;
    }

    private double GetDialogDpiScale(nint dialogHwnd)
    {
        if (dialogHwnd != 0)
        {
            try
            {
                var dpiVal = GetDpiForWindow(dialogHwnd);
                if (dpiVal >= 96) return dpiVal / 96.0;
            }
            catch (EntryPointNotFoundException)
            {
            }
        }
        var dpi = VisualTreeHelper.GetDpi(this);
        return dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
    }

    private static NativeRect GetMonitorWorkAreaPhysical(DialogJumpRect dialogRect)
    {
        var centerX = (dialogRect.Left + dialogRect.Right) / 2;
        var centerY = (dialogRect.Top + dialogRect.Bottom) / 2;
        var monitor = MonitorFromPoint(new NativePoint { X = centerX, Y = centerY }, 2);
        if (monitor != 0)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfoW(monitor, ref info))
                return info.WorkArea;
        }
        var work = SystemParameters.WorkArea;
        return new NativeRect
        {
            Left = (int)Math.Round(work.Left),
            Top = (int)Math.Round(work.Top),
            Right = (int)Math.Round(work.Right),
            Bottom = (int)Math.Round(work.Bottom)
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect MonitorArea;
        public NativeRect WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(NativePoint pt, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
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
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
