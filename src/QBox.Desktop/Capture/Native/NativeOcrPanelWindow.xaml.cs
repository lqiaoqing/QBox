using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using QBox.Core.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 原生截图画布的内嵌风格 OCR 识字结果面板（复用 WarmTheme 与原版布局）。
/// </summary>
public partial class NativeOcrPanelWindow : Window
{
    internal const string EmptyOcrPlaceholder = "（当前选区内未检测到可识别的文字）";
    internal const double ShadowLeftMargin = 14;
    internal const double ShadowTopMargin = 12;

    private CaptureOcrResult? _result;
    private CaptureOcrParagraphMode _paragraphMode = CaptureOcrParagraphMode.SmartParagraphs;

    internal event Action? OpenWorkbenchRequested;
    internal event Action<string>? CopyAllRequested;
    internal event Action<string>? TranslateRequested;
    internal event Action<string>? SaveNotesRequested;
    internal event Action? CloseRequested;

    internal NativeOcrPanelWindow(nint ownerHwnd)
    {
        CaptureFloatingWindow.EnsureWarmTheme(this);
        InitializeComponent();
        CaptureFloatingWindow.Configure(this, ownerHwnd, allowActivate: false);
    }

    internal bool IsTextBoxFocused => OcrResultTextBox.IsKeyboardFocused;
    internal string ResultText => OcrResultTextBox.Text;
    internal string StatusText
    {
        get => OcrStatusText.Text;
        set => OcrStatusText.Text = value;
    }

    internal Size ContentSizeDip
    {
        get
        {
            OcrBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return OcrBorder.DesiredSize;
        }
    }

    internal void MoveContentDip(double contentLeftDip, double contentTopDip) =>
        CaptureFloatingWindow.MoveDip(this, contentLeftDip - ShadowLeftMargin, contentTopDip - ShadowTopMargin);

    internal void SetResult(CaptureOcrResult result)
    {
        _result = result;
        if (result.IsEmpty)
        {
            OcrStatusText.Text = "OCR · 未识别到文字";
            OcrResultTextBox.Text = EmptyOcrPlaceholder;
            return;
        }
        RefreshFormattedText();
    }

    internal void SetLayoutMode(CaptureOcrParagraphMode mode, bool? removeSpaces = null)
    {
        _paragraphMode = mode;
        if (removeSpaces is { } rs) ChkOcrQuickRemoveSpace.IsChecked = rs;
        var selected = TryFindResource("WarmSelected") as Brush ?? Brushes.Transparent;
        var selectedText = TryFindResource("WarmSelectedText") as Brush ?? Brushes.Black;
        var ink = TryFindResource("WarmInk") as Brush ?? Brushes.Black;
        foreach (var (btn, m) in new[]
        {
            (BtnOcrSmart, CaptureOcrParagraphMode.SmartParagraphs),
            (BtnOcrMerge, CaptureOcrParagraphMode.MergeLineBreaks),
            (BtnOcrPreserve, CaptureOcrParagraphMode.PreserveLineBreaks)
        })
        {
            bool active = m == _paragraphMode;
            btn.Background = active ? selected : Brushes.Transparent;
            btn.Foreground = active ? selectedText : ink;
        }
        RefreshFormattedText();
    }

    private void RefreshFormattedText()
    {
        if (_result == null || _result.IsEmpty) return;
        var opt = new CaptureOcrLayoutOptions(
            _paragraphMode,
            ChkOcrQuickRemoveSpace.IsChecked == true,
            CaptureOcrPunctuationMode.KeepOriginal);
        OcrResultTextBox.Text = CaptureFormatting.FormatOcrResult(_result, opt);
        OcrStatusText.Text = $"OCR · 共 {_result.Lines.Count} 行";
    }

    private void OnTextBoxMouseDown(object sender, MouseButtonEventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0) CaptureOverlayWindow.FocusCaptureHandle(hwnd);
        Activate();
        OcrResultTextBox.Focus();
    }

    private void OnTextBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseRequested?.Invoke();
        }
    }

    private void OnOpenWorkbenchClick(object sender, RoutedEventArgs e) => OpenWorkbenchRequested?.Invoke();

    private void OnCopyAllClick(object sender, RoutedEventArgs e)
    {
        var text = OcrResultTextBox.Text.Trim();
        if (text.Length > 0 && text != EmptyOcrPlaceholder)
            CopyAllRequested?.Invoke(text);
    }

    private void OnTranslateClick(object sender, RoutedEventArgs e)
    {
        var text = OcrResultTextBox.Text.Trim();
        if (text.Length > 0 && text != EmptyOcrPlaceholder)
            TranslateRequested?.Invoke(text);
    }

    private void OnSaveNotesClick(object sender, RoutedEventArgs e)
    {
        var text = OcrResultTextBox.Text.Trim();
        if (text.Length > 0 && text != EmptyOcrPlaceholder)
            SaveNotesRequested?.Invoke(text);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void OnQuickLayoutClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<CaptureOcrParagraphMode>(tag, out var mode))
            SetLayoutMode(mode);
    }

    private void OnQuickRemoveSpaceClick(object sender, RoutedEventArgs e) => RefreshFormattedText();
}
