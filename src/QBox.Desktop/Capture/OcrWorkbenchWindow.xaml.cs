using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using QBox.Core.Capture;
using QBox.Core.Search;
using QBox.Windows.Clipboard;

namespace QBox.Desktop.Capture;

/// <summary>
/// PixPin 风格独立文本识别与排版面板：支持左图右文对照、智能分段/合并换行/保留换行、移除空格、标点转换与图像行框点选。
/// </summary>
public partial class OcrWorkbenchWindow : Window
{
    private readonly BitmapSource _source;
    private CaptureOcrResult? _ocrResult;
    private readonly Func<string, uint?, ClipboardWriteStatus> _copyText;
    private readonly Action<BitmapSource> _copyImage;
    private readonly Action<string>? _openTranslate;
    private readonly Action<bool>? _onPreferPanelChanged;
    private readonly Action<bool>? _onEnhancedEngineChanged;
    private readonly bool _autoCopyWhenReady;
    private readonly string? _initialStatusNotice;
    private readonly Func<string, byte[]?, bool>? _saveToNotes;
    private string? _lastSavedFingerprint;
    private bool _savingToNotes;

    private double _zoom = 1.0;
    private double _dpiToDipX = 1.0;
    private double _dpiToDipY = 1.0;
    private bool _initialized;
    private readonly LatestQueryGate _recognition = new();
    private RapidOcrLanguage _selectedLanguage = RapidOcrLanguage.SimplifiedChinese;
    private bool _choosingLanguage;
    private CaptureOcrParagraphMode _paragraphMode = CaptureOcrParagraphMode.SmartParagraphs;
    private CaptureOcrPunctuationMode _punctuationMode = CaptureOcrPunctuationMode.KeepOriginal;

    internal OcrWorkbenchWindow(
        BitmapSource source,
        CaptureOcrResult? ocrResult,
        Func<string, uint?, ClipboardWriteStatus> copyText,
        Action<BitmapSource> copyImage,
        Action<string>? openTranslate,
        bool preferOpenPanelOnShiftC,
        Action<bool>? onPreferPanelChanged = null,
        bool autoCopyWhenReady = false,
        Action<bool>? onEnhancedEngineChanged = null,
        string? initialStatusNotice = null,
        Func<string, byte[]?, bool>? saveToNotes = null)
    {
        _source = source;
        _ocrResult = ocrResult;
        _copyText = copyText;
        _copyImage = copyImage;
        _openTranslate = openTranslate;
        _onPreferPanelChanged = onPreferPanelChanged;
        _autoCopyWhenReady = autoCopyWhenReady;
        _onEnhancedEngineChanged = onEnhancedEngineChanged;
        _initialStatusNotice = initialStatusNotice;
        _saveToNotes = saveToNotes;

        InitializeComponent();
        Icon = WindowIconHelper.TaskbarIcon;
        WindowMaximizeHelper.Attach(this);
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            ResizeBorderThickness = new Thickness(6),
            UseAeroCaptionButtons = false
        });
        StateChanged += (_, _) =>
        {
            var max = WindowState == WindowState.Maximized;
            RootFrameBorder.BorderThickness = max ? new Thickness(0) : new Thickness(1);
            MaxIconPath.Data = Geometry.Parse(max
                ? "M 3,3.5 H 9.5 V 10 H 3 Z M 4.5,3.5 V 1.5 H 11 V 8 H 9.5"
                : "M 1.5,1.5 H 10.5 V 10.5 H 1.5 Z");
        };

        PreviewImage.Source = source;
        ImageSizeText.Text = $"{source.PixelWidth} × {source.PixelHeight} px";
        ChkAutoCopyNext.IsChecked = preferOpenPanelOnShiftC;
        OcrLanguageBox.ItemsSource = RapidOcrLanguage.All;
        OcrLanguageBox.SelectedItem = _selectedLanguage;
        UpdateEngineControls();
        Activated += (_, _) => UpdateEngineControls();
        Closed += (_, _) => _recognition.Dispose();
        _initialized = true;

        Loaded += async (_, _) =>
        {
            FitInitialZoom();
            Activate();
            if (_ocrResult == null)
            {
                ResultTextBox.Text = "正在识别图中文字…";
                StatusSummaryText.Text = "正在识别文字…";
                await RecognizeCurrentImageAsync(autoCopy: _autoCopyWhenReady);
                if (!IsLoaded) return;
            }
            else
            {
                RegenerateFormattedText();
                if (!string.IsNullOrWhiteSpace(_initialStatusNotice))
                    StatusSummaryText.Text = _initialStatusNotice;
                RebuildImageHighlightBoxes();
            }
            ResultTextBox.Focus();
        };
    }

    private void FitInitialZoom()
    {
        // 按当前显示器 DPI 将物理像素换算为 WPF DIP，确保 1:1 / 100% 严格等于屏幕实际视觉大小
        var ps = PresentationSource.FromVisual(this);
        _dpiToDipX = ps?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
        _dpiToDipY = ps?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;

        var baseDipW = _source.PixelWidth * _dpiToDipX;
        var baseDipH = _source.PixelHeight * _dpiToDipY;
        var maxW = Math.Max(220, ImageScrollViewer.ActualWidth - 40);
        var maxH = Math.Max(160, ImageScrollViewer.ActualHeight - 40);
        if (baseDipW > 0 && baseDipH > 0)
        {
            var ratio = Math.Min(1.0, Math.Min(maxW / baseDipW, maxH / baseDipH));
            _zoom = Math.Clamp(ratio, 0.2, 1.0);
        }
        ApplyImageZoom();
    }

    private void ApplyImageZoom()
    {
        var w = Math.Max(16, _source.PixelWidth * _dpiToDipX * _zoom);
        var h = Math.Max(16, _source.PixelHeight * _dpiToDipY * _zoom);
        PreviewImage.Width = w;
        PreviewImage.Height = h;
        OcrBoxesCanvas.Width = w;
        OcrBoxesCanvas.Height = h;
        ZoomPercentText.Text = $"{(int)Math.Round(_zoom * 100)}%";
        RebuildImageHighlightBoxes();
    }

    private CaptureOcrLayoutOptions GetCurrentLayoutOptions() =>
        new(_paragraphMode, ChkRemoveSpaces.IsChecked == true, _punctuationMode);

    private void RegenerateFormattedText(string? actionLabel = null)
    {
        if (!_initialized || _ocrResult == null) return;
        if (_ocrResult.IsEmpty)
        {
            ResultTextBox.Text = "（当前选区内未检测到可识别文字）";
            StatusSummaryText.Text = "未识别到文字";
            return;
        }
        var options = GetCurrentLayoutOptions();
        var formatted = CaptureFormatting.FormatOcrResult(_ocrResult, options);
        ResultTextBox.Text = formatted;
        var prefix = string.IsNullOrEmpty(actionLabel)
            ? "识别完成"
            : (actionLabel.StartsWith("识别", StringComparison.Ordinal) ? actionLabel : $"已切换：{actionLabel}");
        var lineCount = formatted.Split('\n').Length;
        var engineInfo = _ocrResult.ElapsedMs > 0
            ? $"{_ocrResult.EngineName} ({_ocrResult.ElapsedMs}ms)"
            : _ocrResult.EngineName;
        StatusSummaryText.Text = $"{prefix} · {lineCount} 段/行 · {formatted.Length} 字 · {engineInfo}";
        UpdateEngineControls();
    }

    private void RebuildImageHighlightBoxes()
    {
        if (!_initialized) return;
        OcrBoxesCanvas.Children.Clear();
        if (ChkHighlightBoxes.IsChecked != true || _ocrResult == null || _ocrResult.IsEmpty) return;

        foreach (var line in _ocrResult.Lines)
        {
            var lineText = line.Text;
            var sx = _dpiToDipX * _zoom;
            var sy = _dpiToDipY * _zoom;
            var box = new Border
            {
                Width = Math.Max(6, line.Bounds.Width * sx),
                Height = Math.Max(6, line.Bounds.Height * sy),
                Background = new SolidColorBrush(Color.FromArgb(36, 36, 102, 209)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(190, 36, 102, 209)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                Cursor = Cursors.Hand,
                ToolTip = "点击定位并复制该行：" + lineText
            };
            Canvas.SetLeft(box, line.Bounds.X * sx);
            Canvas.SetTop(box, line.Bounds.Y * sy);
            box.MouseEnter += (_, _) => box.Background = new SolidColorBrush(Color.FromArgb(85, 36, 102, 209));
            box.MouseLeave += (_, _) => box.Background = new SolidColorBrush(Color.FromArgb(36, 36, 102, 209));
            box.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                var status = _copyText(lineText, null);
                SelectSubstringInEditor(lineText);
                StatusSummaryText.Text = status == ClipboardWriteStatus.Written
                    ? $"已复制单行文本（{lineText.Length} 字）"
                    : "剪贴板正忙，未能复制单行文本";
            };
            OcrBoxesCanvas.Children.Add(box);
        }
    }

    private void SelectSubstringInEditor(string lineText)
    {
        if (string.IsNullOrWhiteSpace(lineText)) return;
        var full = ResultTextBox.Text;
        var idx = full.IndexOf(lineText.Trim(), StringComparison.OrdinalIgnoreCase);
        if (idx < 0 && lineText.Length > 4)
            idx = full.IndexOf(lineText.Trim()[..4], StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var len = Math.Min(lineText.Trim().Length, full.Length - idx);
            ResultTextBox.Focus();
            ResultTextBox.Select(idx, len);
        }
    }

    private void OnTitleBarDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2)
        {
            OnMaximizeRestoreClick(sender, e);
            return;
        }
        try { DragMove(); }
        catch (InvalidOperationException) { }
    }

    private void OnToggleLayoutMenuClick(object sender, RoutedEventArgs e)
    {
        LayoutPopupCard.Visibility = LayoutPopupCard.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (LayoutPopupCard.Visibility != Visibility.Visible) return;
        if (e.OriginalSource is DependencyObject src)
        {
            for (var cur = src; cur != null; cur = cur is Visual ? VisualTreeHelper.GetParent(cur) : LogicalTreeHelper.GetParent(cur))
            {
                if (ReferenceEquals(cur, LayoutPopupCard) || ReferenceEquals(cur, BtnLayoutMenu))
                    return;
            }
        }
        LayoutPopupCard.Visibility = Visibility.Collapsed;
    }

    private void OnParagraphModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } clicked || !Enum.TryParse<CaptureOcrParagraphMode>(tag, out var mode))
            return;
        _paragraphMode = mode;
        UpdateSegmentedGroup(clicked, BtnParaSmart, BtnParaMerge, BtnParaPreserve);
        RegenerateFormattedText(clicked.Content?.ToString());
    }

    private void OnPunctuationModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } clicked || !Enum.TryParse<CaptureOcrPunctuationMode>(tag, out var mode))
            return;
        _punctuationMode = mode;
        UpdateSegmentedGroup(clicked, BtnPunctKeep, BtnPunctZh, BtnPunctEn);
        RegenerateFormattedText(clicked.Content?.ToString());
    }

    private void OnLayoutCheckChanged(object sender, RoutedEventArgs e) =>
        RegenerateFormattedText(ChkRemoveSpaces.IsChecked == true ? "已移除全部空格" : "已保留词间空格");

    private void OnHighlightBoxesChanged(object sender, RoutedEventArgs e) => RebuildImageHighlightBoxes();

    private void OnFontSizeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string s } clicked || !double.TryParse(s, out var sz)) return;
        ResultTextBox.FontSize = sz;
        TextBlock.SetLineHeight(ResultTextBox, sz + 9);
        UpdateSegmentedGroup(clicked, BtnFontSmall, BtnFontMedium, BtnFontLarge);
    }

    private static void UpdateSegmentedGroup(Button activeButton, params Button[] group)
    {
        foreach (var b in group)
        {
            var active = ReferenceEquals(b, activeButton);
            b.Background = active ? (Brush)b.FindResource("WarmSelected") : Brushes.Transparent;
            b.Foreground = (Brush)b.FindResource(active ? "WarmSelectedText" : "WarmMuted");
            b.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void OnShowImageChanged(object sender, RoutedEventArgs e)
    {
        var show = ChkShowImage.IsChecked == true;
        ImagePaneRoot.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PaneDivider.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ImagePaneColumn.Width = show ? new GridLength(1.05, GridUnitType.Star) : new GridLength(0);
        SplitterColumn.Width = show ? new GridLength(1) : new GridLength(0);
    }

    private void OnToggleTopmostClick(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        BtnTopmost.Background = Topmost ? (Brush)FindResource("WarmSelected") : Brushes.Transparent;
        PinIconPath.Stroke = (Brush)FindResource(Topmost ? "WarmSelectedText" : "WarmMuted");
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e)
    {
        _zoom = Math.Clamp(_zoom * 1.15, 0.2, 4.0);
        ApplyImageZoom();
    }

    private void OnZoomOutClick(object sender, RoutedEventArgs e)
    {
        _zoom = Math.Clamp(_zoom / 1.15, 0.2, 4.0);
        ApplyImageZoom();
    }

    private void OnZoomResetClick(object sender, RoutedEventArgs e)
    {
        _zoom = 1.0;
        ApplyImageZoom();
    }

    private void OnImagePreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        _zoom = Math.Clamp(_zoom * (e.Delta > 0 ? 1.12 : 1.0 / 1.12), 0.2, 4.0);
        ApplyImageZoom();
        e.Handled = true;
    }

    private void OnCopyImageClick(object sender, RoutedEventArgs e)
    {
        _copyImage(_source);
        StatusSummaryText.Text = "已复制原始图像到剪贴板";
    }

    private void OnCopyTextClick(object sender, RoutedEventArgs e)
    {
        var text = ResultTextBox.SelectedText.Length > 0 ? ResultTextBox.SelectedText : ResultTextBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        var status = _copyText(text, null);
        StatusSummaryText.Text = status == ClipboardWriteStatus.Written
            ? $"已复制文本到剪贴板（{text.Length} 字）"
            : "剪贴板正忙，复制失败，请重试";
    }

    private void OnTranslateClick(object sender, RoutedEventArgs e)
    {
        var text = ResultTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;
        _ = _copyText(text, null);
        _openTranslate?.Invoke(text);
    }

    private void OnSaveToNotesClick(object sender, RoutedEventArgs e)
    {
        if (_saveToNotes == null || _savingToNotes)
        {
            if (_saveToNotes == null) StatusSummaryText.Text = "速记服务未就绪";
            return;
        }
        var rawText = ResultTextBox.Text.Trim();
        var refold = ChkRefoldEnglish?.IsChecked == true;
        var composed = OcrNoteComposer.Compose(rawText, translatedText: null, refoldEnglishLines: refold, preserveCodeLines: true);
        byte[]? pngBytes;
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(_source));
            using var ms = new System.IO.MemoryStream();
            encoder.Save(ms);
            pngBytes = ms.ToArray();
        }
        catch (Exception ex)
        {
            StatusSummaryText.Text = $"原图编码失败（未保存）：{ex.Message}";
            return;
        }
        var fingerprint = OcrNoteComposer.ComputeFingerprint(composed, pngBytes);
        if (fingerprint == _lastSavedFingerprint)
        {
            StatusSummaryText.Text = "当前内容已存入速记，未重复建卡";
            return;
        }
        _savingToNotes = true;
        try
        {
            if (_saveToNotes(composed, pngBytes))
            {
                _lastSavedFingerprint = fingerprint;
                StatusSummaryText.Text = "已将原图与识别文字存入速记";
            }
            else
            {
                StatusSummaryText.Text = "存入速记失败，当前内容已保留，请重试";
            }
        }
        finally { _savingToNotes = false; }
    }

    private void OnAutoOpenPanelChanged(object sender, RoutedEventArgs e)
    {
        _onPreferPanelChanged?.Invoke(ChkAutoCopyNext.IsChecked == true);
    }

    private void UpdateEngineControls()
    {
        var installed = RapidOcrBridge.IsAvailable;
        ChkEnhancedOcr.IsChecked = installed && RapidOcrBridge.IsEnabled;
        OcrLanguageBox.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        OcrLanguageBox.IsEnabled = ChkEnhancedOcr.IsChecked == true;
        InstallOcrButton.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnEnhancedEngineToggled(object sender, RoutedEventArgs e)
    {
        var enable = ChkEnhancedOcr.IsChecked == true;
        if (enable && !RapidOcrBridge.IsAvailable)
        {
            ChkEnhancedOcr.IsChecked = false;
            await ConfigureEngineAsync();
            return;
        }
        await SwitchEngineAsync(enable);
    }

    private async Task SwitchEngineAsync(bool enable)
    {
        RapidOcrBridge.IsEnabled = enable;
        if (!enable) RapidOcrBridge.ShutdownWorker();
        _onEnhancedEngineChanged?.Invoke(enable);
        UpdateEngineControls();

        StatusSummaryText.Text = "正在重新识别文字…";
        await RecognizeCurrentImageAsync();
    }

    private async Task RecognizeCurrentImageAsync(bool autoCopy = false)
    {
        // 连续切换语言时取消旧进程，只有最新选择可以刷新界面和剪贴板。
        using var request = _recognition.Begin();
        var startSeq = NativeClipboard.GetSequenceNumber();
        CaptureOcrResult res;
        try { res = await NativeWinRtOcr.RecognizeForLanguageAsync(_source, null, _selectedLanguage, request.Token); }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { return; }
        if (!IsLoaded || !_recognition.IsCurrent(request)) return;
        _ocrResult = res;
        var shouldCopy = autoCopy && !res.IsEmpty;
        RegenerateFormattedText(null);
        RebuildImageHighlightBoxes();
        if (shouldCopy && !string.IsNullOrWhiteSpace(ResultTextBox.Text))
        {
            var status = _copyText(ResultTextBox.Text, startSeq);
            StatusSummaryText.Text = status switch
            {
                ClipboardWriteStatus.Written => "识别完成并已自动复制 · " + StatusSummaryText.Text,
                ClipboardWriteStatus.SkippedConflict => "识别完成（剪贴板已变化，未自动覆盖） · " + StatusSummaryText.Text,
                _ => "识别完成（剪贴板正忙，请手动复制） · " + StatusSummaryText.Text
            };
        }
    }

    private async void OnConfigureEngineClick(object sender, RoutedEventArgs e) => await ConfigureEngineAsync();

    private async Task ConfigureEngineAsync()
    {
        if (await RapidOcrInstallWindow.ShowSharedAsync(this) && IsLoaded) await SwitchEngineAsync(true);
    }

    private async void OnOcrLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _choosingLanguage || OcrLanguageBox.SelectedItem is not RapidOcrLanguage language ||
            language == _selectedLanguage) return;

        _choosingLanguage = true;
        try
        {
            if (!RapidOcrBridge.HasLanguage(language))
            {
                var installed = await RapidOcrInstallWindow.ShowSharedAsync(this, requireAllLanguages: true);
                if (!IsLoaded) return;
                if (!installed || !RapidOcrBridge.HasLanguage(language))
                {
                    OcrLanguageBox.SelectedItem = _selectedLanguage;
                    if (installed) StatusSummaryText.Text = "当前安装包缺少所选语言，请补齐 OCR 语言。";
                    return;
                }
            }
            _selectedLanguage = language;
        }
        finally { _choosingLanguage = false; }

        StatusSummaryText.Text = $"正在使用 {_selectedLanguage.Label} 重新识别…";
        await RecognizeCurrentImageAsync();
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (OcrLanguageBox.IsDropDownOpen)
            {
                OcrLanguageBox.IsDropDownOpen = false;
                e.Handled = true;
                return;
            }
            if (LayoutPopupCard.Visibility == Visibility.Visible)
            {
                LayoutPopupCard.Visibility = Visibility.Collapsed;
                e.Handled = true;
                return;
            }
            Close();
            e.Handled = true;
        }
    }
}
