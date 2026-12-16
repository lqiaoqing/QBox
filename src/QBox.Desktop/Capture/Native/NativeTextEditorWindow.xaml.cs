using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace QBox.Desktop.Capture;

/// <summary>
/// 原生截图画布的文字标注内嵌编辑器（WPF 浮层，完整支持中文 IME 候选框定位与自动扩展）。
/// </summary>
public partial class NativeTextEditorWindow : Window
{
    private bool _finished;

    internal event Action<string>? Committed;
    internal event Action? Cancelled;

    internal NativeTextEditorWindow(nint ownerHwnd)
    {
        InitializeComponent();
        CaptureFloatingWindow.Configure(this, ownerHwnd, allowActivate: true);
    }

    internal string CurrentText => EditorBox.Text;

    internal void BeginEdit(string initialText, System.Drawing.Color ink, int thickness,
        double leftDip, double topDip, double maxWidthDip, double maxHeightDip)
    {
        _finished = false;
        var brush = new SolidColorBrush(Color.FromRgb(ink.R, ink.G, ink.B));
        brush.Freeze();
        EditorBox.Foreground = brush;
        EditorBox.BorderBrush = brush;
        EditorBox.FontSize = 14.0 + thickness * 1.5;
        EditorBox.MaxWidth = Math.Max(84.0, maxWidthDip);
        EditorBox.MaxHeight = Math.Max(32.0, maxHeightDip);
        EditorBox.Text = initialText;

        CaptureFloatingWindow.MoveDip(this, leftDip, topDip);
        Show();
        Activate();
        EditorBox.Focus();
        Keyboard.Focus(EditorBox);
        if (!string.IsNullOrEmpty(initialText))
            EditorBox.CaretIndex = initialText.Length;
    }

    internal void CommitNow()
    {
        if (_finished) return;
        _finished = true;
        var text = EditorBox.Text;
        Hide();
        Committed?.Invoke(text);
    }

    internal void CancelNow()
    {
        if (_finished) return;
        _finished = true;
        Hide();
        Cancelled?.Invoke();
    }

    private void OnEditorPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelNow();
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitNow();
        }
    }

    private void OnEditorLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_finished && IsVisible) CommitNow();
    }
}
