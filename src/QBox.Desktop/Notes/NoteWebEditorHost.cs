using System;
using System.ComponentModel;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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

    private readonly string _storageDirectory;
    private readonly double _fontSize;
    private readonly double _minEditorHeight;
    private readonly double _maxEditorHeight;
    private WebView2? _webView;
    private TextBox? _fallbackBox;
    private bool _webReady;
    private bool _suspended;
    private bool _disposed;
    private bool _initializing;
    private bool _pendingFocus;
    private bool _pendingFocusToEnd;
    private bool _isSourceMode;
    private string _currentMarkdown = "";

    public NoteWebEditorHost(string storageDirectory, bool compact)
    {
        _storageDirectory = storageDirectory;
        _fontSize = compact ? 13.0 : 13.5;
        _minEditorHeight = compact ? 56.0 : 72.0;
        _maxEditorHeight = compact ? 156.0 : 240.0;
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
    public event Action? SearchRequested;

    public bool IsSourceMode => _isSourceMode;
    public string CurrentMarkdown => _fallbackBox != null ? _fallbackBox.Text : _currentMarkdown;

    public void SetMarkdown(string markdown)
    {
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
            PostJson(new { type = "setMarkdown", markdown = _currentMarkdown });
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
    /// 强制将 Win32 焦点归还至 WebView2 子窗口：
    /// 工具栏与浮层按钮均设为 Focusable=false，点击后 Win32 焦点离开 Chrome_RenderWidgetHostHWND，
    /// 但 WPF 逻辑焦点仍认为 _webView 已聚焦导致 _webView.Focus() 被短路跳过，进而让中文输入法取到 (0,0) 坐标跳到桌面左上角。
    /// 在 Popup 关闭后的 Input 优先级帧中先 ClearFocus 再 Focus，可稳定触发 CoreWebView2Controller.MoveFocus。
    /// </summary>
    private void RestoreWebViewFocus()
    {
        if (_disposed || _webView == null) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (_disposed || _webView == null || !_webView.IsLoaded || !_webView.IsVisible) return;
            if (ReferenceEquals(Keyboard.FocusedElement, _webView))
                Keyboard.ClearFocus();
            _webView.Focus();
            Keyboard.Focus(_webView);
        });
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

    private async void OnHostLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed || _initializing || _webView != null || _fallbackBox != null) return;
        _initializing = true;
        try
        {
            await InitializeWebViewAsync();
        }
        catch
        {
            if (!_disposed) ActivateFallbackTextBox();
        }
        finally
        {
            _initializing = false;
        }
    }

    private async Task InitializeWebViewAsync()
    {
        var env = await NoteWebEditorEnvironment.GetOrCreateAsync(_storageDirectory);
        if (_disposed) return;
        if (env == null)
        {
            ActivateFallbackTextBox();
            return;
        }

        var wv = new WebView2
        {
            DefaultBackgroundColor = ToDrawingColor(QBoxTheme.Current["Surface"])
        };
        KeyboardNavigation.SetDirectionalNavigation(wv, KeyboardNavigationMode.None);
        KeyboardNavigation.SetTabNavigation(wv, KeyboardNavigationMode.None);
        _webView = wv;
        Children.Clear();
        Children.Add(wv);

        await wv.EnsureCoreWebView2Async(env);
        if (_disposed || wv.CoreWebView2 == null) return;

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

        wv.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
        wv.CoreWebView2.NewWindowRequested += (_, args) => args.Handled = true;
        wv.NavigateToString(NoteEditorHtml.Document);
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_disposed) return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp)) return;
            var type = typeProp.GetString();

            switch (type)
            {
                case "ready":
                    _webReady = true;
                    PushThemeToWeb();
                    if (_isSourceMode)
                        PostJson(new { type = "setMode", isSourceMode = true });
                    PostJson(new { type = "setMarkdown", markdown = _currentMarkdown });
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

                case "height":
                    if (root.TryGetProperty("height", out var heightProp) && heightProp.TryGetDouble(out var h))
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

    private void ActivateFallbackTextBox()
    {
        if (_fallbackBox != null) return;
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
        Children.Clear();
        Children.Add(tb);
        Height = double.NaN;
    }

    private void ExecuteFallbackCommand(string command, string? arg)
    {
        if (_fallbackBox == null) return;
        var sel = _fallbackBox.SelectedText;
        var replacement = command switch
        {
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
        QBoxTheme.Current.PropertyChanged -= OnThemeChanged;
        Loaded -= OnHostLoaded;
        if (_webView != null)
        {
            try
            {
                if (_webView.CoreWebView2 != null)
                    _webView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
                _webView.Dispose();
            }
            catch { }
            _webView = null;
        }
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
}
