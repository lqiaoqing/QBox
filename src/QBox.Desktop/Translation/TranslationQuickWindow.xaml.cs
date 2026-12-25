using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using QBox.Windows.Clipboard;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Translation;

public partial class TranslationQuickWindow : Window
{
    private const uint NoSizeNoZOrderNoActivate = 0x0001 | 0x0004 | 0x0010;
    private readonly TranslationEditor _editor;
    private readonly Action<string> _expand;
    private readonly Action<double, double> _savePosition;
    private nint _target;
    private bool _closing;
    private bool _modal;
    private bool _dragging;

    internal TranslationQuickWindow(TranslationEditor editor, Action<string> expand, Action<double, double> savePosition)
    {
        InitializeComponent();
        _editor = editor;
        _expand = expand;
        _savePosition = savePosition;
        EditorHost.Content = editor;
    }

    internal static Screen InvocationScreen(nint target, System.Drawing.Point cursor) =>
        target == 0 ? Screen.FromPoint(cursor) : Screen.FromHandle(target);

    internal void Present(nint target, string text, Screen screen, System.Drawing.Point cursor, double? savedLeft, double? savedTop, bool preserveExistingWhenEmpty = false)
    {
        _target = target;
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        Position(hwnd, screen.WorkingArea, cursor, savedLeft, savedTop);
        if (!IsVisible) Show();
        Position(hwnd, screen.WorkingArea, cursor, savedLeft, savedTop);
        if (!Activate()) ClipboardTargetPaster.RestoreFocus(hwnd);
        _editor.RefreshOptions();
        _editor.SetSource(text, translate: !string.IsNullOrWhiteSpace(text), preserveExistingWhenEmpty: preserveExistingWhenEmpty);
    }

    private static void Position(nint hwnd, System.Drawing.Rectangle work, System.Drawing.Point cursor, double? left, double? top)
    {
        if (!GetWindowRect(hwnd, out var rect)) return;
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        var origin = work.Contains(cursor)
            ? new System.Drawing.Point(cursor.X + 12, cursor.Y + 14)
            : new System.Drawing.Point(work.Left + (work.Width - width) / 2, work.Top + (work.Height - height) / 2);
        // 记住的拖动位置只对同一块屏有效，避免下次唤起跨屏。
        if (left is double x && top is double y && double.IsFinite(x) && double.IsFinite(y)
            && x is >= int.MinValue and <= int.MaxValue && y is >= int.MinValue and <= int.MaxValue)
        {
            var saved = new System.Drawing.Point((int)x, (int)y);
            if (work.Contains(saved)) origin = saved;
        }
        var maxX = Math.Max(work.Left, work.Right - width);
        var maxY = Math.Max(work.Top, work.Bottom - height);
        _ = SetWindowPos(hwnd, 0, Math.Clamp(origin.X, work.Left, maxX), Math.Clamp(origin.Y, work.Top, maxY), 0, 0, NoSizeNoZOrderNoActivate);
    }

    internal void HidePanel(bool restoreFocus = false)
    {
        _editor.CancelCurrent();
        Hide();
        if (restoreFocus && _target != 0) ClipboardTargetPaster.RestoreFocus(_target);
    }

    internal void ShutdownClose()
    {
        _closing = true;
        _editor.CancelCurrent();
        Close();
    }

    internal void RunModal(Action action)
    {
        _modal = true;
        try { action(); }
        finally { _modal = false; }
    }

    internal void SetNotice(string message) => _editor.SetNotice(message);
    internal void RefreshOptions() => _editor.RefreshOptions();
    internal void RefreshInstalledComponents(bool retry) => _editor.RefreshInstalledComponents(retry && IsVisible);

    private void OnExpand(object sender, RoutedEventArgs e)
    {
        var text = _editor.SourceText;
        HidePanel();
        _expand(text);
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        HidePanel(restoreFocus: true);
    }

    private void OnClose(object sender, RoutedEventArgs e) => HidePanel(restoreFocus: true);
    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (IsVisible && Pin.IsChecked != true && !_modal && !_dragging) HidePanel();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closing) return;
        e.Cancel = true;
        HidePanel(restoreFocus: true);
    }

    private void OnDragBar(object sender, MouseButtonEventArgs e)
    {
        // 鼠标按在工具按钮上时由按钮自行处理，避免点击触发窗口拖动。
        if (e.Handled || e.LeftButton != MouseButtonState.Pressed) return;
        _dragging = true;
        try
        {
            DragMove();
            var handle = new WindowInteropHelper(this).Handle;
            if (GetWindowRect(handle, out var rect)) _savePosition(rect.Left, rect.Top);
        }
        catch (InvalidOperationException) { }
        finally { _dragging = false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out Rect rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
