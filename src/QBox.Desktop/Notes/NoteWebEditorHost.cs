using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

// WebView2 先把加速键交给 WPF。外层滚动容器若处理方向键，浏览器就收不到原始键。
internal sealed class NoteScrollViewer : ScrollViewer
{
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.OriginalSource is WebView2 or NoteWebEditorHost || Keyboard.FocusedElement is WebView2) return;
        base.OnKeyDown(e);
    }
}

/// <summary>
/// 编辑器当前光标处的活动格式快照（用于驱动工具栏高亮状态灯）。
/// </summary>
internal readonly record struct NoteEditorFormatState(
    bool Bold,
    bool Italic,
    bool Underline,
    bool Strike,
    bool Highlight,
    string HighlightColor,
    int HeadingLevel);

/// <summary>
/// 前端上报的光标处 #标签 联想弹窗请求。
/// </summary>
internal readonly record struct NoteTagPopupRequest(
    bool Open,
    double CaretX,
    double CaretY,
    double LineHeight,
    string Query,
    bool FromTypedHash);

/// <summary>
/// WebView2 双视图速记编辑器宿主控件：
/// - 共享进程级懒加载 CoreWebView2Environment，首帧即预设背景色避免白屏闪烁；
/// - 维护 C# ↔ JS JSON 消息桥，支持排版视图 / Obsidian 源码视图实时互切、5 色高亮与自适应增高；
/// - 将 #标签 弹窗坐标与键盘导航桥接至 WPF 顶层 Popup，彻底避免被 WebView2 视口高度裁剪；
/// - 若系统缺少 WebView2 运行时，自动优雅降级为纯文本 TextBox 确保零崩溃。
/// </summary>
internal sealed class NoteWebEditorHost : Grid, IDisposable
{
    /// <summary>同一运行周期内记住用户上次选中的视图模式（false = 排版视图，true = Obsidian 源码视图）。</summary>
    public static bool LastPreferredSourceMode { get; set; }

    private string _storageDirectory;
    private readonly bool _inline;
    private int _document;
    private (nint Handle, int Left, int Top, int Right, int Bottom)? _lastClip;
    private readonly double _fontSize;
    private readonly double _minEditorHeight;
    private readonly double _maxEditorHeight;
    internal static int ActiveViews { get; private set; }
    private WebView2? _webView;
    private TextBox? _fallbackBox;
    private ScrollViewer? _clipScrollViewer;
    private bool _webReady;
    private bool _suspended;
    private bool _disposed;
    private bool _initializing;
    private int _initEpoch;
    private System.Threading.CancellationTokenSource? _initCts;
    private EventHandler<CoreWebView2WebMessageReceivedEventArgs>? _webMessageHandler;
    private EventHandler<CoreWebView2NavigationCompletedEventArgs>? _navigationCompletedHandler;
    private EventHandler<CoreWebView2ProcessFailedEventArgs>? _processFailedHandler;
    private bool _pendingFocus;
    private bool _pendingFocusToEnd;
    private bool _isSourceMode;
    private bool _expanded;
    private string _currentMarkdown = "";

    /// <summary>富文本编辑器等待 ready 的默认超时，超时自动降级到基础文本框。</summary>
    internal static TimeSpan ReadyTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public NoteWebEditorHost(string storageDirectory, bool compact, bool inline)
    {
        _storageDirectory = storageDirectory;
        _fontSize = compact ? 13.0 : 13.5;
        _minEditorHeight = compact ? 56.0 : 72.0;
        _inline = inline;
        _maxEditorHeight = inline ? double.PositiveInfinity : compact ? 156.0 : 240.0;
        _isSourceMode = LastPreferredSourceMode;

        MinHeight = _minEditorHeight;
        MaxHeight = _maxEditorHeight;
        Height = _minEditorHeight;

        // 禁止 WPF 外层 ScrollViewer / KeyboardNavigation 拦截方向键与 Tab，确保 WebView2 内光标移动畅通。
        KeyboardNavigation.SetDirectionalNavigation(this, KeyboardNavigationMode.None);
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.None);

        QBoxTheme.Current.PropertyChanged += OnThemeChanged;
        Loaded += OnHostLoaded;
    }

    public event Action<bool>? ReadyChanged;
    public event Action<bool, NoteWebEditorFailureReason, string?>? FallbackStateChanged;
    public event Action<string, int>? MarkdownChanged;
    public event Action<int>? LiveWordCountChanged;
    public event Action<NoteEditorFormatState>? ActiveFormatChanged;
    public event Action<bool>? ModeChanged;
    public event Action<bool>? EditorFocusChanged;
    public event Action<NoteTagPopupRequest>? TagPopupRequested;
    public event Action<string>? TagPopupNavigationKey;
    public event Action? SubmitRequested;
    public event Action? EscapeRequested;
    public event Action? PasteImageRequested;
    public event Action<string>? PreviewImageRequested;
    public event Action? ExpandToggleRequested;
    public event Action? SearchRequested;

    public bool IsSourceMode => _isSourceMode;
    public bool IsFallbackActive => _fallbackBox != null;
    public string CurrentMarkdown => _fallbackBox != null ? _fallbackBox.Text : _currentMarkdown;

    public void SetDirectory(string directory)
    {
        if (_storageDirectory == directory) return;
        _storageDirectory = directory;
        if (_webView?.CoreWebView2 is not { } core) return;
        // WebView2 在导航时应用虚拟目录映射；仅修改映射会让当前页面继续读取旧目录。
        ResumeIfSuspended();
        _webReady = false;
        ReadyChanged?.Invoke(false);
        MapAssets(core);
        _webView.NavigateToString(NoteEditorHtml.Document);
    }

    private void MapAssets(CoreWebView2 core)
    {
        var assets = Path.Combine(_storageDirectory, "assets");
        Directory.CreateDirectory(assets);
        core.SetVirtualHostNameToFolderMapping("qbox-assets.local", assets, CoreWebView2HostResourceAccessKind.Allow);
    }

    public void SetMarkdown(string markdown)
    {
        _document++;
        _currentMarkdown = markdown ?? "";
        if (_fallbackBox != null)
        {
            if (_fallbackBox.Text != _currentMarkdown)
                _fallbackBox.Text = _currentMarkdown;
            return;
        }
        if (_webReady)
        {
            ResumeIfSuspended();
            PostJson(new { type = "setMarkdown", markdown = _currentMarkdown, documentId = _document });
        }
    }

    public void SetMode(bool sourceMode)
    {
        _isSourceMode = sourceMode;
        LastPreferredSourceMode = sourceMode;
        if (_webReady)
        {
            ResumeIfSuspended();
            PostJson(new { type = "setMode", isSourceMode = _isSourceMode });
            RestoreWebViewFocus();
        }
        ModeChanged?.Invoke(_isSourceMode);
    }

    public void ToggleMode() => SetMode(!_isSourceMode);

    public void ExecuteCommand(string command, string? arg = null)
    {
        if (_fallbackBox != null)
        {
            ExecuteFallbackCommand(command, arg);
            return;
        }
        if (_webReady)
        {
            ResumeIfSuspended();
            PostJson(new { type = "exec", cmd = command, arg });
            RestoreWebViewFocus();
        }
    }

    public void NotifyTagPopupState(bool open)
    {
        if (_webReady)
            PostJson(new { type = "tagPopupState", open });
    }

    public void SetExpandedMode(bool expanded)
    {
        if (_expanded == expanded) return;
        _expanded = expanded;
        if (_fallbackBox != null)
        {
            _fallbackBox.MaxHeight = expanded ? double.PositiveInfinity : _maxEditorHeight;
            MaxHeight = expanded ? double.PositiveInfinity : _maxEditorHeight;
            Height = double.NaN;
            return;
        }
        if (expanded)
        {
            MaxHeight = double.PositiveInfinity;
            Height = double.NaN;
            VerticalAlignment = VerticalAlignment.Stretch;
        }
        else
        {
            MaxHeight = _maxEditorHeight;
            VerticalAlignment = VerticalAlignment.Top;
            Height = _minEditorHeight;
        }
        if (_webReady)
            PostJson(new { type = "setExpanded", expanded });
    }

    public void InsertInlineImage(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return;
        var normalized = relativePath.Trim().Replace('\\', '/');
        if (_fallbackBox != null)
        {
            var insert = $"\n![]({normalized})\n";
            var start = _fallbackBox.SelectionStart;
            _fallbackBox.SelectedText = insert;
            _fallbackBox.CaretIndex = start + insert.Length;
            _fallbackBox.Focus();
            return;
        }
        if (_webReady)
        {
            ResumeIfSuspended();
            PostJson(new { type = "insertImage", src = normalized });
            RestoreWebViewFocus();
        }
    }

    public void InsertTag(string tagName, bool fromTypedHash)
    {
        if (_fallbackBox != null)
        {
            var start = _fallbackBox.SelectionStart;
            var insert = "#" + tagName + " ";
            _fallbackBox.SelectedText = insert;
            _fallbackBox.CaretIndex = start + insert.Length;
            _fallbackBox.Focus();
            return;
        }
        if (_webReady)
        {
            ResumeIfSuspended();
            PostJson(new { type = "insertTag", tag = tagName, fromTypedHash });
            RestoreWebViewFocus();
        }
    }

    public void FocusEditor(bool toEnd = true)
    {
        if (_fallbackBox != null)
        {
            _fallbackBox.Focus();
            if (toEnd) _fallbackBox.CaretIndex = _fallbackBox.Text.Length;
            return;
        }
        if (_webReady && _webView != null)
        {
            ResumeIfSuspended();
            PostJson(new { type = "focus", toEnd });
            RestoreWebViewFocus();
        }
        else
        {
            _pendingFocus = true;
            _pendingFocusToEnd = toEnd;
        }
    }

    /// <summary>
    /// 安全归还 Win32 焦点至 WebView2 子窗口，彻底消除输入法跳到桌面左上角 (0,0)：
    /// - 若当前 Win32 GetFocus() 已在 WebView2 子窗口树内（Chrome_WidgetWin_1 等），绝不调用 ClearFocus() 打断，
    ///   避免在异步 MoveFocus 完成前制造 20~100ms 焦点真空期；
    /// - 仅当焦点确实脱落（例如关闭独立 HWND 的 Popup 后落回 WPF 主窗口）时，直接通过 TabInto 触发 MoveFocus。
    /// </summary>
    private void RestoreWebViewFocus()
    {
        if (_disposed || _webView == null) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (_disposed || _webView == null || !_webView.IsLoaded || !_webView.IsVisible) return;
            var hostHwnd = _webView.Handle;
            var focused = GetFocus();
            if (hostHwnd != 0 && focused != 0 && (focused == hostHwnd || IsChild(hostHwnd, focused)))
                return;
            if (_webView is IKeyboardInputSink sink)
                sink.TabInto(new TraversalRequest(FocusNavigationDirection.First));
            if (!ReferenceEquals(Keyboard.FocusedElement, _webView))
                Keyboard.Focus(_webView);
        });
    }

    /// <summary>
    /// 供浮层（高亮色板、标题层级、#标签联想）取消关闭后调用，确保编辑态焦点不丢失。
    /// </summary>
    public void EnsureWebViewFocus()
    {
        if (_disposed || _fallbackBox != null) return;
        if (_webReady && _webView != null && _webView.IsVisible)
            RestoreWebViewFocus();
    }

    /// <summary>
    /// 将内嵌在 ScrollViewer 中的原生 WebView2 HWND 按视口边界进行 DPI 感知裁切，
    /// 彻底解决原位编辑卡片滚动时穿透遮挡顶部搜索栏或标题栏的 Airspace 问题。
    /// </summary>
    public void AttachScrollClip(ScrollViewer scrollViewer)
    {
        if (_disposed) return;
        DetachScrollClip();
        _clipScrollViewer = scrollViewer;
        _clipScrollViewer.ScrollChanged += OnClipHostChanged;
        _clipScrollViewer.SizeChanged += OnClipHostChanged;
        LayoutUpdated += OnClipLayoutUpdated;
        UpdateScrollClipRegion();
    }

    private void DetachScrollClip()
    {
        if (_clipScrollViewer != null)
        {
            _clipScrollViewer.ScrollChanged -= OnClipHostChanged;
            _clipScrollViewer.SizeChanged -= OnClipHostChanged;
            _clipScrollViewer = null;
            _lastClip = null;
        }
        LayoutUpdated -= OnClipLayoutUpdated;
    }

    private void OnClipHostChanged(object? sender, EventArgs e) => UpdateScrollClipRegion();
    private void OnClipLayoutUpdated(object? sender, EventArgs e) => UpdateScrollClipRegion();

    private void UpdateScrollClipRegion()
    {
        if (_disposed || _clipScrollViewer == null || _webView == null || !_webView.IsVisible || !_webView.IsLoaded || !_clipScrollViewer.IsLoaded)
            return;
        var hwnd = _webView.Handle;
        if (hwnd == 0) return;

        try
        {
            var source = PresentationSource.FromVisual(_webView);
            if (source?.CompositionTarget == null) return;
            var dpiX = source.CompositionTarget.TransformToDevice.M11;
            var dpiY = source.CompositionTarget.TransformToDevice.M22;

            var webW = _webView.ActualWidth;
            var webH = _webView.ActualHeight;
            if (webW <= 0 || webH <= 0) return;

            // 计算 WebView2 左上角相对 ScrollViewer 内容视口的坐标，取两者交集转为物理像素区域。
            var topLeft = _webView.TranslatePoint(new Point(0, 0), _clipScrollViewer);
            var viewW = _clipScrollViewer.ActualWidth - _clipScrollViewer.Padding.Right;
            var viewH = _clipScrollViewer.ActualHeight - _clipScrollViewer.Padding.Bottom;

            var visLeft = Math.Max(0, _clipScrollViewer.Padding.Left - topLeft.X);
            var visTop = Math.Max(0, _clipScrollViewer.Padding.Top - topLeft.Y);
            var visRight = Math.Min(webW, viewW - topLeft.X);
            var visBottom = Math.Min(webH, viewH - topLeft.Y);

            // LayoutUpdated 也会被无关控件触发，只有物理裁剪矩形改变时才要求 HWND 重绘。
            var clip = (hwnd, (int)Math.Floor(visLeft * dpiX), (int)Math.Floor(visTop * dpiY),
                (int)Math.Ceiling(visRight * dpiX), (int)Math.Ceiling(visBottom * dpiY));
            if (visRight <= visLeft || visBottom <= visTop) clip = (hwnd, 0, 0, 0, 0);
            if (_lastClip == clip) return;
            var rgn = CreateRectRgn(clip.Item2, clip.Item3, clip.Item4, clip.Item5);
            if (rgn == 0) return;
            if (SetWindowRgn(hwnd, rgn, true) == 0) DeleteObject(rgn);
            else
            {
                _lastClip = clip;
                // 内嵌编辑器高于滚动视口，网页必须按实际可见区定位表格菜单。
                if (_webReady) PostJson(new { type = "clip", top = visTop, bottom = visBottom });
            }
        }
        catch
        {
            // 视觉树切换瞬间忽略坐标变换异常。
        }
    }

    public async void SuspendIfIdle()
    {
        if (_disposed || !_webReady || _suspended || _webView?.CoreWebView2 == null) return;
        try
        {
            _suspended = await _webView.CoreWebView2.TrySuspendAsync();
        }
        catch
        {
            _suspended = false;
        }
    }

    private void ResumeIfSuspended()
    {
        if (!_suspended || _disposed || _webView?.CoreWebView2 == null) return;
        try
        {
            _webView.CoreWebView2.Resume();
            _suspended = false;
        }
        catch { }
    }

    private void OnHostLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed || _initializing || _webView != null || _fallbackBox != null) return;
        StartInitialize(forceRetry: false);
    }

    public void RetryWebEditor()
    {
        if (_disposed || _initializing) return;
        if (_fallbackBox != null)
        {
            _currentMarkdown = _fallbackBox.Text;
            _fallbackBox = null;
        }
        Children.Clear();
        FallbackStateChanged?.Invoke(false, NoteWebEditorFailureReason.None, null);
        StartInitialize(forceRetry: true);
    }

    private async void StartInitialize(bool forceRetry)
    {
        if (_disposed || _initializing) return;
        _initializing = true;
        var epoch = System.Threading.Interlocked.Increment(ref _initEpoch);
        CancelInitTimeout();
        var cts = new System.Threading.CancellationTokenSource();
        _initCts = cts;
        // 从环境创建阶段起即启动就绪超时，避免创建悬挂导致永不降级。
        _ = WaitForReadyTimeoutAsync(epoch, cts.Token);
        try
        {
            await InitializeWebViewAsync(epoch, forceRetry, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _disposed || epoch != _initEpoch)
        {
        }
        catch (Exception error)
        {
            if (!_disposed && epoch == _initEpoch)
                ActivateFallbackTextBox(NoteWebEditorFailureReason.EnvironmentCreateFailed, error.Message);
        }
        finally
        {
            if (epoch == _initEpoch) _initializing = false;
        }
    }

    private async Task InitializeWebViewAsync(int epoch, bool forceRetry, System.Threading.CancellationToken token)
    {
        var envResult = await NoteWebEditorEnvironment.TryGetOrCreateAsync(_storageDirectory, forceRetry);
        if (_disposed || epoch != _initEpoch || token.IsCancellationRequested) return;
        if (envResult.Environment == null)
        {
            ActivateFallbackTextBox(envResult.FailureReason, envResult.Detail);
            return;
        }

        var wv = new WebView2
        {
            DefaultBackgroundColor = ToDrawingColor(QBoxTheme.Current["Surface"])
        };
        KeyboardNavigation.SetDirectionalNavigation(wv, KeyboardNavigationMode.None);
        KeyboardNavigation.SetTabNavigation(wv, KeyboardNavigationMode.None);
        _webView = wv;
        ActiveViews++;
        Children.Clear();
        Children.Add(wv);

        await wv.EnsureCoreWebView2Async(envResult.Environment);
        if (_disposed || epoch != _initEpoch || token.IsCancellationRequested || wv.CoreWebView2 == null) return;

        // 启用低内存目标级别，显著降低速记编辑器的 Chromium 渲染进程常驻占用。
        wv.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;

        var settings = wv.CoreWebView2.Settings;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        // 保持 AreBrowserAcceleratorKeysEnabled = true，确保 WebView2 正常接管方向键/编辑键不被 WPF ScrollViewer 抢走；
        // 多余的浏览器快捷键（F5/F12/Ctrl+R/Ctrl+P 等）由前端 keydown 精准拦截。
        settings.AreBrowserAcceleratorKeysEnabled = true;
        settings.IsBuiltInErrorPageEnabled = false;

        // 映射本地 assets 目录至离线虚拟域名，使正文任意位置插入的图片可直接零拷贝渲染。
        MapAssets(wv.CoreWebView2);

        _webMessageHandler = (s, args) => OnWebMessageReceived(s, args, epoch);
        _navigationCompletedHandler = (_, args) =>
        {
            if (_disposed || epoch != _initEpoch || _webReady || args.IsSuccess) return;
            ActivateFallbackTextBox(NoteWebEditorFailureReason.NavigationFailed, args.WebErrorStatus.ToString());
        };
        _processFailedHandler = (_, args) =>
        {
            if (_disposed || epoch != _initEpoch) return;
            ActivateFallbackTextBox(NoteWebEditorFailureReason.ProcessExited, args.ProcessFailedKind.ToString());
        };

        wv.CoreWebView2.WebMessageReceived += _webMessageHandler;
        wv.CoreWebView2.NavigationCompleted += _navigationCompletedHandler;
        wv.CoreWebView2.ProcessFailed += _processFailedHandler;
        wv.CoreWebView2.NewWindowRequested += (_, args) => args.Handled = true;
        wv.NavigateToString(NoteEditorHtml.Document);
        if (_clipScrollViewer != null)
            _ = Dispatcher.BeginInvoke(UpdateScrollClipRegion);
    }

    private async Task WaitForReadyTimeoutAsync(int epoch, System.Threading.CancellationToken token)
    {
        try
        {
            await Task.Delay(ReadyTimeout, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_disposed || epoch != _initEpoch || _webReady || _fallbackBox != null) return;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_disposed || epoch != _initEpoch || _webReady || _fallbackBox != null) return;
            ActivateFallbackTextBox(NoteWebEditorFailureReason.ReadyTimeout, "富文本编辑器未在预期时间内就绪");
        });
    }

    private void CancelInitTimeout()
    {
        var cts = _initCts;
        _initCts = null;
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    private void DetachAndDisposeWebView()
    {
        if (_webView == null) return;
        var wv = _webView;
        _webView = null;
        try
        {
            if (wv.CoreWebView2 != null)
            {
                if (_webMessageHandler != null) wv.CoreWebView2.WebMessageReceived -= _webMessageHandler;
                if (_navigationCompletedHandler != null) wv.CoreWebView2.NavigationCompleted -= _navigationCompletedHandler;
                if (_processFailedHandler != null) wv.CoreWebView2.ProcessFailed -= _processFailedHandler;
            }
            wv.Dispose();
        }
        catch { }
        _webMessageHandler = null;
        _navigationCompletedHandler = null;
        _processFailedHandler = null;
        ActiveViews--;
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e, int epoch)
    {
        // 严格按初始化轮次与当前宿主实例隔离，避免降级或切换后的迟到消息覆盖用户草稿。
        if (_disposed || _fallbackBox != null || epoch != _initEpoch || !ReferenceEquals(sender, _webView?.CoreWebView2))
            return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp)) return;
            var type = typeProp.GetString();
            // 复用浏览器后，上一张卡片的延迟消息不能覆盖新卡片。
            if (type != "ready" && root.TryGetProperty("documentId", out var id) && id.GetInt32() != _document) return;

            switch (type)
            {
                case "ready":
                    _webReady = true;
                    CancelInitTimeout();
                    _lastClip = null;
                    UpdateScrollClipRegion();
                    PushThemeToWeb();
                    PostJson(new { type = "setExpanded", expanded = _expanded });
                    if (_isSourceMode)
                        PostJson(new { type = "setMode", isSourceMode = true });
                    PostJson(new { type = "setMarkdown", markdown = _currentMarkdown, documentId = _document });
                    ReadyChanged?.Invoke(true);
                    if (_pendingFocus)
                    {
                        _pendingFocus = false;
                        FocusEditor(_pendingFocusToEnd);
                    }
                    break;

                case "changed":
                    _currentMarkdown = GetString(root, "markdown");
                    var wc = root.TryGetProperty("wordCount", out var wcProp) && wcProp.TryGetInt32(out var parsedWc)
                        ? parsedWc
                        : NoteMarkdownParser.CountWords(_currentMarkdown);
                    MarkdownChanged?.Invoke(_currentMarkdown, wc);
                    break;

                case "wordCount":
                    if (root.TryGetProperty("wordCount", out var liveWc) && liveWc.TryGetInt32(out var lwc))
                        LiveWordCountChanged?.Invoke(lwc);
                    break;

                case "format":
                    ActiveFormatChanged?.Invoke(new NoteEditorFormatState(
                        Bold: GetBool(root, "bold"),
                        Italic: GetBool(root, "italic"),
                        Underline: GetBool(root, "underline"),
                        Strike: GetBool(root, "strike"),
                        Highlight: GetBool(root, "highlight"),
                        HighlightColor: GetString(root, "highlightColor"),
                        HeadingLevel: root.TryGetProperty("heading", out var hProp) && hProp.TryGetInt32(out var hl) ? hl : 0));
                    break;

                case "mode":
                    var nextMode = GetBool(root, "isSourceMode");
                    if (nextMode != _isSourceMode)
                    {
                        _isSourceMode = nextMode;
                        LastPreferredSourceMode = nextMode;
                        ModeChanged?.Invoke(_isSourceMode);
                    }
                    break;

                case "wheel":
                    if (_clipScrollViewer is { } scroll)
                        scroll.ScrollToVerticalOffset(scroll.VerticalOffset + GetDouble(root, "delta"));
                    break;

                case "caret":
                    if (_inline && IsVisible)
                    {
                        var y = GetDouble(root, "y");
                        var tail = GetBool(root, "tail");
                        var version = _document;
                        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
                        {
                            if (_disposed || !IsVisible || version != _document || _clipScrollViewer is not { } viewer) return;
                            var top = TranslatePoint(new Point(), viewer).Y;
                            var bottom = top + (tail ? ActualHeight + 60 : y + 34);
                            if (bottom > viewer.ActualHeight - 12)
                                viewer.ScrollToVerticalOffset(viewer.VerticalOffset + bottom - viewer.ActualHeight + 12);
                            else if (!tail && top + y < 14)
                                viewer.ScrollToVerticalOffset(viewer.VerticalOffset + top + y - 14);
                        });
                    }
                    break;

                case "height":
                    if (!_expanded && root.TryGetProperty("height", out var heightProp) && heightProp.TryGetDouble(out var h))
                    {
                        var clamped = Math.Clamp(h, _minEditorHeight, _maxEditorHeight);
                        if (Math.Abs(Height - clamped) > 1.5)
                            Height = clamped;
                    }
                    break;

                case "tagPopup":
                    TagPopupRequested?.Invoke(new NoteTagPopupRequest(
                        Open: GetBool(root, "open"),
                        CaretX: GetDouble(root, "x"),
                        CaretY: GetDouble(root, "y"),
                        LineHeight: Math.Max(18, GetDouble(root, "lineHeight", 20)),
                        Query: GetString(root, "query"),
                        FromTypedHash: GetBool(root, "fromTypedHash")));
                    break;

                case "tagNav":
                    TagPopupNavigationKey?.Invoke(GetString(root, "key"));
                    break;

                case "focus":
                    EditorFocusChanged?.Invoke(GetBool(root, "focused"));
                    break;

                case "submit":
                    SubmitRequested?.Invoke();
                    break;

                case "escape":
                    EscapeRequested?.Invoke();
                    break;

                case "pasteImage":
                    PasteImageRequested?.Invoke();
                    break;

                case "previewImage":
                    var imgSrc = GetString(root, "src");
                    if (!string.IsNullOrWhiteSpace(imgSrc))
                        PreviewImageRequested?.Invoke(imgSrc);
                    break;

                case "toggleExpand":
                    ExpandToggleRequested?.Invoke();
                    break;

                case "search":
                    SearchRequested?.Invoke();
                    break;
            }
        }
        catch
        {
            // 忽略单条畸形前端消息，避免影响主线程稳定性。
        }
    }

    private void OnThemeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnThemeChanged(sender, e));
            return;
        }
        if (_webView != null)
            _webView.DefaultBackgroundColor = ToDrawingColor(QBoxTheme.Current["Surface"]);
        if (_webReady)
            PushThemeToWeb();
    }

    private void PushThemeToWeb()
    {
        var theme = QBoxTheme.Current;
        var isDark = theme["Canvas"].R < 0x80;
        PostJson(new
        {
            type = "setTheme",
            bg = ToCssHex(theme["Surface"]),
            ink = ToCssHex(theme["Ink"]),
            muted = ToCssHex(theme["Muted"]),
            accent = ToCssHex(theme["Accent"]),
            border = ToCssHex(theme["Border"]),
            result = ToCssHex(theme["Result"]),
            selected = ToCssHex(theme["Selected"]),
            codeBg = ToCssHex(theme["Canvas"]),
            hlYellow = ToCssHex(RichNoteSerializer.GetHighlightColor("yellow", isDark)),
            hlGreen = ToCssHex(RichNoteSerializer.GetHighlightColor("green", isDark)),
            hlBlue = ToCssHex(RichNoteSerializer.GetHighlightColor("blue", isDark)),
            hlPink = ToCssHex(RichNoteSerializer.GetHighlightColor("pink", isDark)),
            hlPurple = ToCssHex(RichNoteSerializer.GetHighlightColor("purple", isDark)),
            fontSize = _fontSize,
            inline = _inline,
            maxHeight = _inline ? 0 : _maxEditorHeight,
            minHeight = _minEditorHeight - 6
        });
    }

    private void PostJson(object payload)
    {
        if (_disposed || _webView?.CoreWebView2 == null) return;
        try
        {
            _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload));
        }
        catch
        {
            // 控件销毁瞬间忽略投递异常。
        }
    }

    internal void ActivateFallbackTextBox(
        NoteWebEditorFailureReason reason = NoteWebEditorFailureReason.EnvironmentCreateFailed,
        string? detail = null)
    {
        if (_fallbackBox != null) return;
        System.Threading.Interlocked.Increment(ref _initEpoch);
        // 降级后立即释放初始化锁，确保用户点击「重试富文本」能启动新的初始化轮次。
        _initializing = false;
        CancelInitTimeout();
        _webReady = false;
        DetachAndDisposeWebView();
        var tb = new TextBox
        {
            Text = _currentMarkdown,
            AcceptsReturn = true,
            AcceptsTab = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            FontSize = _fontSize,
            Padding = new Thickness(2),
            MinHeight = _minEditorHeight,
            MaxHeight = _maxEditorHeight
        };
        tb.SetResourceReference(Control.ForegroundProperty, "WarmInk");
        tb.SetResourceReference(TextBox.CaretBrushProperty, "WarmAccent");
        tb.TextChanged += (_, _) =>
        {
            _currentMarkdown = tb.Text;
            MarkdownChanged?.Invoke(_currentMarkdown, NoteMarkdownParser.CountWords(_currentMarkdown));
        };
        tb.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                e.Handled = true;
                SubmitRequested?.Invoke();
            }
            else if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                e.Handled = true;
                SearchRequested?.Invoke();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                EscapeRequested?.Invoke();
            }
        };
        tb.GotKeyboardFocus += (_, _) => EditorFocusChanged?.Invoke(true);
        tb.LostKeyboardFocus += (_, _) => EditorFocusChanged?.Invoke(false);

        _fallbackBox = tb;
        FallbackStateChanged?.Invoke(true, reason, detail);
        ReadyChanged?.Invoke(true);
        Children.Clear();
        Children.Add(tb);
        Height = double.NaN;
        if (_pendingFocus)
        {
            _pendingFocus = false;
            FocusEditor(_pendingFocusToEnd);
        }
    }

    private void ExecuteFallbackCommand(string command, string? arg)
    {
        if (_fallbackBox == null) return;
        var sel = _fallbackBox.SelectedText;
        static string PlainTable(string? size)
        {
            var dims = size?.Split('x');
            if (dims?.Length != 2 || !int.TryParse(dims[0], out var rows) || !int.TryParse(dims[1], out var cols) ||
                rows is < 1 or > 6 || cols is < 1 or > 8) return "";
            var row = "|" + string.Concat(System.Linq.Enumerable.Repeat("   |", cols)) + "\n";
            return "\n" + row + "|" + string.Concat(System.Linq.Enumerable.Repeat(" --- |", cols)) + "\n"
                + string.Concat(System.Linq.Enumerable.Repeat(row, rows - 1));
        }
        var replacement = command switch
        {
            "divider" => sel + "\n---\n",
            "table" => sel + PlainTable(arg),
            "bold" => $"**{sel}**",
            "italic" => $"*{sel}*",
            "underline" => $"<u>{sel}</u>",
            "strike" => $"~~{sel}~~",
            "highlight" => string.IsNullOrEmpty(arg) ? sel : (arg == "yellow" ? $"=={sel}==" : $"==[{arg}]{sel}=="),
            "heading" => $"# {sel}",
            "bullet" => $"- {sel}",
            "ordered" => $"1. {sel}",
            "todo" => $"- [ ] {sel}",
            "quote" => $"> {sel}",
            "codeblock" => $"\n```\n{sel}\n```\n",
            "date" => string.IsNullOrEmpty(arg) ? DateTime.Now.ToString("yyyy-MM-dd") : arg,
            "tag" => "#",
            _ => null
        };
        if (replacement == null) return;
        var start = _fallbackBox.SelectionStart;
        _fallbackBox.SelectedText = replacement;
        _fallbackBox.CaretIndex = start + replacement.Length;
        _fallbackBox.Focus();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _webReady = false;
        System.Threading.Interlocked.Increment(ref _initEpoch);
        CancelInitTimeout();
        DetachScrollClip();
        QBoxTheme.Current.PropertyChanged -= OnThemeChanged;
        Loaded -= OnHostLoaded;
        DetachAndDisposeWebView();
    }

    private static bool GetBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.True;

    private static string GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? (prop.GetString() ?? "") : "";

    private static double GetDouble(JsonElement root, string name, double fallback = 0) =>
        root.TryGetProperty(name, out var prop) && prop.TryGetDouble(out var v) ? v : fallback;

    private static string ToCssHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private static System.Drawing.Color ToDrawingColor(Color c) =>
        System.Drawing.Color.FromArgb(c.A, c.R, c.G, c.B);

    [DllImport("user32.dll")]
    private static extern nint GetFocus();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(nint hWndParent, nint hWnd);

    [DllImport("gdi32.dll")]
    private static extern nint CreateRectRgn(int x1, int y1, int x2, int y2);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(nint hWnd, nint hRgn, [MarshalAs(UnmanagedType.Bool)] bool bRedraw);
}
