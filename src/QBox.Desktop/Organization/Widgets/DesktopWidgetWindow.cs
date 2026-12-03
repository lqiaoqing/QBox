using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using QBox.Core.Organization;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization.Widgets;

internal abstract class DesktopWidgetWindow : Window
{
    private readonly Action<DesktopWidgetPlacement> _save;
    private readonly Func<IReadOnlyList<FenceBounds>> _neighbors;
    private readonly Border _frame = new() { BorderThickness = new(1), CornerRadius = new(14) };
    private readonly Border _body = new() { Padding = new(10, 2, 10, 10) };
    private readonly Button _lock;
    private readonly Button _collapse;
    private bool _moving;
    private Color _tint;

    protected DesktopWidgetWindow(string title, DesktopWidgetPlacement placement, Color tint, Action<DesktopWidgetPlacement> save,
        Func<IReadOnlyList<FenceBounds>> neighbors, Action hide)
    {
        Placement = placement;
        _save = save;
        _neighbors = neighbors;
        _tint = tint;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        ShowActivated = false;
        MinWidth = 168;
        MinHeight = 34;
        var root = new DockPanel();
        var header = new Grid { Height = 34, Background = Brushes.Transparent, Margin = new Thickness(10, 0, 7, 0) };
        var name = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 75, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        var tools = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _collapse = MakeButton("−", () => Apply(Placement with { Collapsed = !Placement.Collapsed }));
        _collapse.ToolTip = "折叠或展开";
        _lock = MakeButton("◇", () => Apply(Placement with { Locked = !Placement.Locked }));
        _lock.ToolTip = "锁定或解锁位置";
        var close = MakeButton("×", hide);
        close.ToolTip = "隐藏小组件";
        tools.Children.Add(_collapse);
        tools.Children.Add(_lock);
        tools.Children.Add(close);
        header.Children.Add(name);
        header.Children.Add(tools);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(_body);
        _frame.Child = root;
        Content = _frame;
        SourceInitialized += (_, _) =>
        {
            ((HwndSource)PresentationSource.FromVisual(this)).AddHook(WindowMessage);
            DesktopDisplay.UpdateFrame(Handle);
            PresentPlacement();
            PresentTint();
        };
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) { Apply(Placement with { Collapsed = !Placement.Collapsed }); return; }
            if (!Placement.Locked && e.LeftButton == MouseButtonState.Pressed) DragMove();
        };
    }

    internal DesktopWidgetPlacement Placement { get; private set; }
    internal nint Handle => new WindowInteropHelper(this).Handle;
    protected UIElement? Body { set => _body.Child = value; }

    protected void SetTint(Color tint)
    {
        _tint = tint;
        PresentTint();
    }

    private void PresentTint()
    {
        var highContrast = SystemParameters.HighContrast;
        var dark = _tint.R < 100;
        var backdrop = Handle != 0 && DesktopDisplay.SupportsBackdrop && DesktopDisplay.EnableBackdrop(this, dark);
        _frame.Background = highContrast ? SystemColors.WindowBrush : new SolidColorBrush(Color.FromArgb(
            backdrop ? (byte)118 : (byte)225, _tint.R, _tint.G, _tint.B));
        _frame.BorderBrush = highContrast ? SystemColors.WindowTextBrush : new SolidColorBrush(Color.FromArgb(160, 255, 255, 255));
        TextElementForeground(dark && !highContrast ? Brushes.White : highContrast ? SystemColors.WindowTextBrush : Brushes.Black);
    }

    private void TextElementForeground(Brush brush) =>
        _frame.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, brush);

    private void Apply(DesktopWidgetPlacement placement)
    {
        Placement = placement;
        _save(placement);
        PresentPlacement();
    }

    internal void PresentPlacement()
    {
        _lock.Content = Placement.Locked ? "■" : "◇";
        _collapse.Content = Placement.Collapsed ? "+" : "−";
        _body.Visibility = Placement.Collapsed ? Visibility.Collapsed : Visibility.Visible;
        if (Handle == 0) return;
        var screen = Screen.AllScreens.FirstOrDefault(item => item.DeviceName == Placement.Monitor) ?? Screen.PrimaryScreen!;
        var dpi = DesktopDisplay.Dpi(screen);
        var area = screen.WorkingArea;
        var width = Math.Clamp((int)Math.Round(Placement.Width * dpi), 1, area.Width);
        var height = Math.Clamp((int)Math.Round((Placement.Collapsed ? 34 : Placement.Height) * dpi), 1, area.Height);
        DesktopDisplay.Place(Handle, area.Left + Math.Clamp((int)Math.Round(Placement.Left * dpi), 0, area.Width - width),
            area.Top + Math.Clamp((int)Math.Round(Placement.Top * dpi), 0, area.Height - height), width, height);
    }

    private nint WindowMessage(nint hwnd, int message, nint wp, nint lp, ref bool handled)
    {
        if (message == 0x0083) { handled = true; return 0; }
        if (message == 0x0084)
        {
            handled = true;
            if (Placement.Locked || Placement.Collapsed) return 1;
            var bounds = DesktopDisplay.Bounds(hwnd);
            var dpi = DesktopDisplay.Dpi(Screen.FromHandle(hwnd));
            var margin = (int)Math.Round(6 * dpi);
            var x = (short)((long)lp & 0xffff);
            var y = (short)(((long)lp >> 16) & 0xffff);
            return (x - bounds.Left < margin ? -1 : bounds.Right - x <= margin ? 1 : 0,
                y - bounds.Top < margin ? -1 : bounds.Bottom - y <= margin ? 1 : 0) switch
            {
                (-1, -1) => 13, (0, -1) => 12, (1, -1) => 14, (-1, 0) => 10, (1, 0) => 11,
                (-1, 1) => 16, (0, 1) => 15, (1, 1) => 17, _ => 1
            };
        }
        if ((message is 0x0214 or 0x0216) && lp != 0 && !Placement.Locked)
        {
            var request = Marshal.PtrToStructure<FenceBounds>(lp);
            var screen = Screen.FromPoint(new(request.Left + request.Width / 2, request.Top + request.Height / 2));
            var area = screen.WorkingArea;
            var dpi = DesktopDisplay.Dpi(screen);
            var edges = message == 0x0216 ? FenceEdges.None : (int)wp switch
            {
                1 => FenceEdges.Left, 2 => FenceEdges.Right, 3 => FenceEdges.Top, 4 => FenceEdges.Top | FenceEdges.Left,
                5 => FenceEdges.Top | FenceEdges.Right, 6 => FenceEdges.Bottom, 7 => FenceEdges.Bottom | FenceEdges.Left,
                8 => FenceEdges.Bottom | FenceEdges.Right, _ => FenceEdges.None
            };
            var placed = FenceSnapEngine.Snap(request, new(area.Left, area.Top, area.Right, area.Bottom), _neighbors(), edges,
                (int)Math.Round(8 * dpi), (int)Math.Round(168 * dpi), (int)Math.Round(108 * dpi));
            Marshal.StructureToPtr(placed, lp, false);
            _moving = true;
            handled = true;
            return 1;
        }
        if (message == 0x0232 && _moving)
        {
            _moving = false;
            var screen = Screen.FromHandle(hwnd);
            var raw = DesktopDisplay.Bounds(hwnd);
            var dpi = DesktopDisplay.Dpi(screen);
            Apply(Placement with { Monitor = screen.DeviceName, Left = (raw.Left - screen.WorkingArea.Left) / dpi,
                Top = (raw.Top - screen.WorkingArea.Top) / dpi, Width = raw.Width / dpi,
                Height = Placement.Collapsed ? Placement.Height : raw.Height / dpi });
        }
        return 0;
    }

    protected static Button MakeButton(string label, Action invoke)
    {
        var button = new Button { Content = label, Padding = new(6, 3, 6, 3), Margin = new(2),
            Background = new SolidColorBrush(Color.FromArgb(37, 62, 98, 151)), BorderThickness = new(0), Cursor = Cursors.Hand };
        button.Click += (_, _) => invoke();
        return button;
    }
}
