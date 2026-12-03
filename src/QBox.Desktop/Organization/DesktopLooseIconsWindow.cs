using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

internal sealed class DesktopLooseIconsWindow : Window
{
    internal const string IconDragFormat = "QBox.DesktopIcon.Reference";
    internal nint Handle => new WindowInteropHelper(this).Handle;

    internal DesktopLooseIconsWindow(Screen screen, Action<string> release)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        // 只有从格子拖出时才创建落点窗口。平时的散放图标完全由 Explorer 处理。
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        AllowDrop = true;
        SourceInitialized += (_, _) =>
        {
            var area = screen.WorkingArea;
            SetWindowPos(Handle, 0, area.Left, area.Top, area.Width, area.Height, 0x0014);
        };
        DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(IconDragFormat) ? DragDropEffects.Link : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += (_, e) =>
        {
            if (e.Data.GetData(IconDragFormat) is string target) release(target);
            e.Handled = true;
        };
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
