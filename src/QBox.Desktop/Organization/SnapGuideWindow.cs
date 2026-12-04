using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using QBox.Core.Organization;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

/// <summary>
/// 拖动或缩放桌面格子/小组件时显示瞬时磁吸对齐辅助线（纯透传不拦截鼠标与焦点）。
/// </summary>
internal sealed class SnapGuideWindow : Window
{
    private readonly Canvas _canvas = new() { IsHitTestVisible = false };

    internal SnapGuideWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowActivated = false;
        ShowInTaskbar = false;
        Focusable = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Content = _canvas;
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            var exStyle = GetWindowLong(handle, -20);
            // WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
            SetWindowLong(handle, -20, exStyle | 0x00000020 | 0x00000080 | 0x08000000);
            DesktopDisplay.Attach(handle);
        };
        Closed += (_, _) => DesktopDisplay.Detach(new WindowInteropHelper(this).Handle);
    }

    internal void ShowGuides(Screen screen, IReadOnlyList<FenceSnapGuide> guides)
    {
        if (guides.Count == 0)
        {
            Clear();
            return;
        }
        var area = screen.WorkingArea;
        if (!IsVisible) Show();
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != 0) DesktopDisplay.Move(handle, area.Left, area.Top, area.Width, area.Height);
        var dpi = DesktopDisplay.Dpi(screen);
        _canvas.Children.Clear();
        var stroke = new SolidColorBrush(Color.FromArgb(200, 114, 184, 255));
        foreach (var guide in guides)
        {
            var line = new Line
            {
                Stroke = stroke,
                StrokeThickness = 1.2,
                StrokeDashArray = [4, 3]
            };
            if (guide.Vertical)
            {
                var x = (guide.Position - area.Left) / dpi;
                line.X1 = x;
                line.X2 = x;
                line.Y1 = Math.Max(0, (guide.Start - area.Top) / dpi);
                line.Y2 = Math.Min(area.Height / dpi, (guide.End - area.Top) / dpi);
            }
            else
            {
                var y = (guide.Position - area.Top) / dpi;
                line.Y1 = y;
                line.Y2 = y;
                line.X1 = Math.Max(0, (guide.Start - area.Left) / dpi);
                line.X2 = Math.Min(area.Width / dpi, (guide.End - area.Left) / dpi);
            }
            _canvas.Children.Add(line);
        }
    }

    internal void Clear()
    {
        _canvas.Children.Clear();
        if (IsVisible) Hide();
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint hwnd, int index, int value);
}
