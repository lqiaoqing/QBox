using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using QBox.Core.Organization;
using QBox.Windows;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization.Widgets;

/// <summary>
/// 桌面小组件统一磨砂玻璃壳体：支持矢量顶栏、无激活拖拽、四边八角缩放与磁吸对齐辅助线。
/// </summary>
internal abstract class DesktopWidgetWindow : Window
{
    internal const double CollapsedTitleHeight = 34;

    private readonly Action<DesktopWidgetPlacement> _save;
    private readonly Func<IReadOnlyList<FenceBounds>> _neighbors;
    private readonly SnapGuideWindow? _guides;
    private readonly Border _frame = new() { BorderThickness = new(1), CornerRadius = new(12) };
    private readonly Border _separator = new() { Height = 1, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Border _body = new() { Padding = new(10, 8, 10, 10) };
    private readonly Grid _header = new() { Height = CollapsedTitleHeight, Background = Brushes.Transparent };
    private readonly TextBlock _titleText = new()
    {
        FontWeight = FontWeights.SemiBold,
        FontSize = 13,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new(12, 0, 86, 0),
        TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly Button _lock;
    private readonly Button _collapse;
    private readonly Button _actionsButton;
    private bool _moving;
    private bool _sizeOrMove;
    private bool _suppressNextPlace;
    private (Point ScreenCursor, FenceBounds StartRect)? _drag;
    private Color _tint;
    private double? _tintOpacity;
    protected Brush InkBrush { get; private set; } = Brushes.White;
    protected Brush MutedInkBrush { get; private set; } = new SolidColorBrush(Color.FromArgb(200, 214, 222, 234));
    protected Brush SubtleSurfaceBrush { get; private set; } = new SolidColorBrush(Color.FromArgb(32, 255, 255, 255));
    protected Brush SubtleBorderBrush { get; private set; } = new SolidColorBrush(Color.FromArgb(52, 255, 255, 255));

    protected DesktopWidgetWindow(string title, DesktopWidgetPlacement placement, Color tint,
        Action<DesktopWidgetPlacement> save, Func<IReadOnlyList<FenceBounds>> neighbors, Action closeRequested,
        SnapGuideWindow? guides = null, string closeLabel = "隐藏小组件", Action? openSettings = null)
    {
        Placement = placement;
        _save = save;
        _neighbors = neighbors;
        _guides = guides;
        _tint = tint;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        ShowActivated = false;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        MinWidth = 176;
        MinHeight = CollapsedTitleHeight;

        SetWidgetTitle(title);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 0, 6, 0) };
        _collapse = CreateVectorButton("M 3,5 L 7,9 L 11,5", "折叠或展开", () => Apply(Placement with { Collapsed = !Placement.Collapsed }));
        _lock = CreateVectorButton("M 4.5,6.5 V 4.5 A 2.5,2.5 0 0 1 9.3,3.6 M 3.5,6.5 H 10.5 V 12 H 3.5 Z", "锁定或解锁位置",
            () => Apply(Placement with { Locked = !Placement.Locked }));
        _actionsButton = openSettings == null
            ? CreateVectorButton("M 3.5,3.5 L 10.5,10.5 M 10.5,3.5 L 3.5,10.5", closeLabel, closeRequested)
            : CreateVectorButton("M 2.5,7 H 3.2 M 6.6,7 H 7.4 M 10.8,7 H 11.5", "桌面助手设置",
                () => OpenActions(openSettings, closeRequested, closeLabel));
        tools.Children.Add(_collapse);
        tools.Children.Add(_lock);
        _actionsButton.Focusable = openSettings != null;
        tools.Children.Add(_actionsButton);

        _header.Children.Add(_titleText);
        _header.Children.Add(tools);
        _header.Children.Add(_separator);

        var root = new DockPanel();
        DockPanel.SetDock(_header, Dock.Top);
        root.Children.Add(_header);
        root.Children.Add(_body);
        _frame.Child = root;
        Content = _frame;

        SourceInitialized += (_, _) =>
        {
            ((HwndSource)PresentationSource.FromVisual(this)).AddHook(WindowMessage);
            DesktopDisplay.Attach(Handle);
            DesktopDisplay.UpdateFrame(Handle);
            PresentPlacement();
            PresentTint();
        };
        Closed += (_, _) => DesktopDisplay.Detach(Handle);

        _header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left) return;
            if (e.ClickCount == 2)
            {
                Apply(Placement with { Collapsed = !Placement.Collapsed });
                e.Handled = true;
                return;
            }
            if (Placement.Locked || !GetCursorPos(out var cursor)) return;
            _drag = (new Point(cursor.X, cursor.Y), DesktopDisplay.Bounds(Handle));
            _header.CaptureMouse();
            e.Handled = true;
        };
        _header.MouseMove += (_, e) =>
        {
            if (_drag is not { } drag || e.LeftButton != MouseButtonState.Pressed || !GetCursorPos(out var cursor)) return;
            var dx = cursor.X - (int)drag.ScreenCursor.X;
            var dy = cursor.Y - (int)drag.ScreenCursor.Y;
            if (dx == 0 && dy == 0) return;
            var proposed = new FenceBounds(drag.StartRect.Left + dx, drag.StartRect.Top + dy,
                drag.StartRect.Right + dx, drag.StartRect.Bottom + dy);
            var screen = Screen.FromPoint(new(proposed.Left + proposed.Width / 2, proposed.Top + proposed.Height / 2));
            var area = screen.WorkingArea;
            var dpi = DesktopDisplay.Dpi(screen);
            var (snapped, guides) = FenceSnapEngine.SnapWithGuides(proposed, new(area.Left, area.Top, area.Right, area.Bottom),
                _neighbors(), FenceEdges.None, (int)Math.Round(8 * dpi), (int)Math.Round(176 * dpi), (int)Math.Round(108 * dpi));
            DesktopDisplay.Move(Handle, snapped.Left, snapped.Top, snapped.Width, snapped.Height);
            _guides?.ShowGuides(screen, guides);
        };
        _header.MouseLeftButtonUp += (_, _) => EndDrag();
        _header.LostMouseCapture += (_, _) => EndDrag();
    }

    internal DesktopWidgetPlacement Placement { get; private set; }
    internal nint Handle => new WindowInteropHelper(this).Handle;
    protected UIElement? Body { set => _body.Child = value; }

    protected void SetWidgetTitle(string title)
    {
        _titleText.Text = title;
        _titleText.ToolTip = title;
    }

    private void EndDrag()
    {
        if (_drag is not { } drag) return;
        _drag = null;
        _guides?.Clear();
        if (_header.IsMouseCaptured) _header.ReleaseMouseCapture();
        var current = DesktopDisplay.Bounds(Handle);
        // 仅在实际发生位移时更新屏幕绑定，单纯点击标题栏不补绑旧组件。
        if (current.Left != drag.StartRect.Left || current.Top != drag.StartRect.Top)
            SaveRect(updateScreenBinding: true);
    }

    protected void SetTint(Color tint, double? opacity = null)
    {
        _tint = tint;
        _tintOpacity = opacity;
        PresentTint();
    }

    private void PresentTint()
    {
        var highContrast = SystemParameters.HighContrast;
        var dark = (0.299 * _tint.R + 0.587 * _tint.G + 0.114 * _tint.B) < 140;
        if (highContrast)
        {
            _frame.Background = SystemColors.WindowBrush;
            _frame.BorderBrush = SystemColors.WindowTextBrush;
            InkBrush = SystemColors.WindowTextBrush;
            MutedInkBrush = SystemColors.WindowTextBrush;
            SubtleSurfaceBrush = SystemColors.ControlBrush;
            SubtleBorderBrush = SystemColors.WindowTextBrush;
        }
        else
        {
            byte? alpha = _tintOpacity is { } opacity ? (byte)Math.Round(opacity * 255) : null;
            var top = Color.FromArgb(alpha ?? (dark ? (byte)188 : (byte)222), _tint.R, _tint.G, _tint.B);
            var bottom = Color.FromArgb(alpha ?? (dark ? (byte)172 : (byte)204),
                (byte)Math.Max(0, _tint.R - 8), (byte)Math.Max(0, _tint.G - 8), (byte)Math.Max(0, _tint.B - 6));
            _frame.Background = new LinearGradientBrush(top, bottom, 90);
            _frame.BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(72, 255, 255, 255) : Color.FromArgb(90, 40, 50, 68));
            _separator.Background = new SolidColorBrush(dark ? Color.FromArgb(36, 255, 255, 255) : Color.FromArgb(32, 30, 40, 56));
            InkBrush = dark ? new SolidColorBrush(Color.FromRgb(245, 247, 250)) : new SolidColorBrush(Color.FromRgb(28, 34, 43));
            MutedInkBrush = dark ? new SolidColorBrush(Color.FromArgb(205, 212, 220, 232)) : new SolidColorBrush(Color.FromArgb(195, 68, 78, 94));
            SubtleSurfaceBrush = new SolidColorBrush(dark ? Color.FromArgb(34, 255, 255, 255) : Color.FromArgb(34, 30, 45, 70));
            SubtleBorderBrush = new SolidColorBrush(dark ? Color.FromArgb(55, 255, 255, 255) : Color.FromArgb(55, 30, 45, 70));
        }
        Resources["WidgetHover"] = SubtleSurfaceBrush;
        _frame.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, InkBrush);
        _titleText.Foreground = InkBrush;
        _collapse.Foreground = InkBrush;
        _lock.Foreground = Placement.Locked ? new SolidColorBrush(Color.FromRgb(114, 184, 255)) : InkBrush;
        _actionsButton.Foreground = InkBrush;
        OnTintApplied();
    }

    protected virtual void OnTintApplied() { }

    protected virtual void AddAppearanceMenu(ContextMenu menu) { }

    private void OpenActions(Action openSettings, Action hide, string hideLabel)
    {
        var menu = new ContextMenu { PlacementTarget = _actionsButton, Placement = PlacementMode.Bottom };
        AddItem(Placement.Collapsed ? "展开助手" : "收起助手", () => Apply(Placement with { Collapsed = !Placement.Collapsed }));
        AddItem(Placement.Locked ? "解锁位置" : "锁定位置", () => Apply(Placement with { Locked = !Placement.Locked }), Placement.Locked);
        AddAppearanceMenu(menu);
        AddItem("打开桌面整理", openSettings);
        menu.Items.Add(new Separator());
        AddItem(hideLabel, hide);
        _actionsButton.ContextMenu = menu;
        menu.IsOpen = true;

        void AddItem(string label, Action action, bool? isChecked = null)
        {
            var item = new MenuItem { Header = label, IsCheckable = isChecked.HasValue, IsChecked = isChecked == true };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
    }

    private void Apply(DesktopWidgetPlacement placement)
    {
        Placement = placement;
        _save(placement);
        PresentPlacement();
    }

    internal void ApplyLayoutPlacement(DesktopWidgetPlacement placement)
    {
        if (Placement == placement) return;
        // 切换布局时直接应用已保存的位置，避免回写到刚切换的布局。
        Placement = placement;
        PresentPlacement();
    }

    internal void PresentPlacement()
    {
        SetGlyph(_collapse, Placement.Collapsed ? "M 3,5 L 7,9 L 11,5" : "M 3,9 L 7,5 L 11,9");
        SetGlyph(_lock, Placement.Locked
            ? "M 4.5,6.5 V 4.5 A 2.5,2.5 0 0 1 9.5,4.5 V 6.5 M 3.5,6.5 H 10.5 V 12 H 3.5 Z"
            : "M 4.5,6.5 V 4.5 A 2.5,2.5 0 0 1 9.3,3.6 M 3.5,6.5 H 10.5 V 12 H 3.5 Z");
        _lock.Foreground = Placement.Locked ? new SolidColorBrush(Color.FromRgb(114, 184, 255)) : InkBrush;
        _body.Visibility = Placement.Collapsed ? Visibility.Collapsed : Visibility.Visible;
        _separator.Visibility = Placement.Collapsed ? Visibility.Collapsed : Visibility.Visible;
        if (Handle == 0) return;
        if (_suppressNextPlace) { _suppressNextPlace = false; return; }
        PresentPlacement(null);
    }

    internal void PresentPlacement(DesktopDisplaySnapshot? displays)
    {
        if (Handle == 0) return;
        var snapshot = displays ?? DesktopDisplay.CaptureSnapshot();
        var entry = snapshot.Match(Placement.Monitor, Placement.MonitorDeviceId, out _);
        if (entry == null) return;
        var screen = entry.Screen;
        var dpi = entry.Scale;
        var area = screen.WorkingArea;
        var width = Math.Clamp((int)Math.Round(Placement.Width * dpi), 1, area.Width);
        var height = Math.Clamp((int)Math.Round((Placement.Collapsed ? CollapsedTitleHeight : Placement.Height) * dpi), 1, area.Height);
        DesktopDisplay.Move(Handle, area.Left + Math.Clamp((int)Math.Round(Placement.Left * dpi), 0, Math.Max(0, area.Width - width)),
            area.Top + Math.Clamp((int)Math.Round(Placement.Top * dpi), 0, Math.Max(0, area.Height - height)), width, height);
    }

    private void SaveRect(bool updateScreenBinding)
    {
        var screen = Screen.FromHandle(Handle);
        var raw = DesktopDisplay.Bounds(Handle);
        var dpi = DesktopDisplay.Dpi(screen);
        _suppressNextPlace = true;
        // 单纯缩放组件不借机改写原屏绑定或补绑物理身份。
        Apply(Placement with
        {
            Monitor = updateScreenBinding ? screen.DeviceName : Placement.Monitor,
            MonitorDeviceId = updateScreenBinding ? DesktopDisplay.DeviceIdFor(screen) : Placement.MonitorDeviceId,
            Left = (raw.Left - screen.WorkingArea.Left) / dpi,
            Top = (raw.Top - screen.WorkingArea.Top) / dpi,
            Width = raw.Width / dpi,
            Height = Placement.Collapsed ? Placement.Height : raw.Height / dpi
        });
    }

    private nint WindowMessage(nint hwnd, int message, nint wp, nint lp, ref bool handled)
    {
        if (message == 0x0021 && _drag != null) { handled = true; return 3; }
        if (message == 0x0112 && ((int)wp & 0xFFF0) == 0xF020) { handled = true; return 0; }
        if (message == 0x0083) { handled = true; return 0; }
        var canResize = !Placement.Locked && !Placement.Collapsed;
        if (message == 0x0020 && wp == hwnd && canResize && DesktopDisplay.TrySetResizeCursor(lp))
        {
            handled = true;
            return 1;
        }
        if (message == 0x0084)
        {
            handled = true;
            return DesktopDisplay.ResizeHitTest(hwnd, lp, canResize);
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
            var (placed, guides) = FenceSnapEngine.SnapWithGuides(request, new(area.Left, area.Top, area.Right, area.Bottom),
                _neighbors(), edges, (int)Math.Round(8 * dpi), (int)Math.Round(176 * dpi), (int)Math.Round(108 * dpi));
            Marshal.StructureToPtr(placed, lp, false);
            _guides?.ShowGuides(screen, guides);
            _sizeOrMove = true;
            if (message == 0x0216) _moving = true;
            handled = true;
            return 1;
        }
        if (message == 0x0232)
        {
            _guides?.Clear();
            if (_sizeOrMove)
            {
                var moved = _moving;
                _sizeOrMove = false;
                _moving = false;
                SaveRect(updateScreenBinding: moved);
            }
        }
        return 0;
    }

    protected Button CreateVectorButton(string glyphData, string tooltip, Action invoke)
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(glyphData),
            Stretch = Stretch.None,
            StrokeThickness = 1.35,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        var canvas = new Canvas { Width = 14, Height = 14, IsHitTestVisible = false };
        canvas.Children.Add(path);
        var button = new Button
        {
            Width = 24,
            Height = 22,
            Margin = new(1, 0, 1, 0),
            Content = canvas,
            ToolTip = tooltip,
            Cursor = Cursors.Hand,
            Focusable = false,
            Background = Brushes.Transparent,
            BorderThickness = new(0)
        };
        path.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground)) { Source = button });
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);

        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "Bg";
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("WidgetHover"), "Bg"));
        template.Triggers.Add(hover);
        button.Template = template;
        button.Click += (_, _) => invoke();
        return button;
    }

    private static void SetGlyph(Button button, string data)
    {
        if (button.Content is Canvas canvas && canvas.Children.OfType<System.Windows.Shapes.Path>().FirstOrDefault() is { } path)
            path.Data = Geometry.Parse(data);
    }

    protected Button MakePillButton(string label, Action invoke)
    {
        var button = new Button
        {
            Content = label,
            Padding = new(9, 3.5, 9, 3.5),
            Margin = new(2),
            FontSize = 12,
            Foreground = InkBrush,
            Background = SubtleSurfaceBrush,
            BorderThickness = new(0),
            Cursor = Cursors.Hand,
            Focusable = false
        };
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        button.Template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        button.Click += (_, _) => invoke();
        return button;
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
}
