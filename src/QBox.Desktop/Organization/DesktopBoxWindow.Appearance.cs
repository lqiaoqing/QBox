using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using GlyphPath = System.Windows.Shapes.Path;
using QBox.Core.Organization;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopBoxWindow
{
    private Border? _iconFrame;
    private Border? _iconHeader;
    private Button? _collapseTool;
    private Button? _lockTool;
    private double CollapsedHeight => _organizedIcons != null ? 37 : 36;

    private void ToggleCollapsed() => Change(_box with { Collapsed = !_box.Collapsed });

    private DockPanel BuildStandardHeader(ContextMenu menu)
    {
        var collapse = new Button { Content = "−", ToolTip = "折叠或展开", Padding = new Thickness(7, 1, 7, 1) };
        collapse.Click += (_, _) => ToggleCollapsed();
        var more = new Button { Content = "⋯", ToolTip = "格子操作", Padding = new Thickness(7, 1, 7, 1), ContextMenu = menu };
        more.Click += (_, _) => OpenBoxMenu(more, menu);
        var header = new DockPanel { Margin = new Thickness(8, 5, 6, 5) };
        DockPanel.SetDock(more, Dock.Right);
        DockPanel.SetDock(collapse, Dock.Right);
        DockPanel.SetDock(_back, Dock.Left);
        header.Children.Add(more);
        header.Children.Add(collapse);
        header.Children.Add(_back);
        header.Children.Add(_caption);
        return header;
    }

    private Border BuildIconHeader(ContextMenu menu, MenuItem view, MenuItem locked, Action<DesktopAction> desktopAction)
    {
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"/{typeof(DesktopBoxWindow).Assembly.GetName().Name};component/Organization/DesktopIconBoxStyles.xaml", UriKind.Relative)
        });
        menu.Items.Remove(view);
        var views = new MenuItem { Header = "查看" };
        var order = new MenuItem { Header = "排序方式" };
        var surface = new MenuItem { Header = "格子外观" };
        menu.Items.Insert(3, views);
        menu.Items.Insert(4, order);
        menu.Items.Insert(5, surface);
        Choices(views, [(true, "紧凑列表"), (false, "图标")], () => _box.ListView,
            value => Change(_box with { ListView = value }));
        Choices(order, [(DesktopBoxSort.DesktopOrder, "桌面顺序"), (DesktopBoxSort.NameAscending, "名称升序"),
            (DesktopBoxSort.NameDescending, "名称降序"), (DesktopBoxSort.Type, "类型")], () => _box.Sort,
            value => Change(_box with { Sort = value }));
        Choices(surface, [(DesktopBoxSurface.Translucent, "轻透"), (DesktopBoxSurface.Darker, "深透")], () => _box.Surface,
            value => Change(_box with { Surface = value }));
        menu.Items.Add(new Separator());
        foreach (var (action, _, label) in DesktopActions.Commands)
        {
            var command = new MenuItem { Header = action == DesktopAction.Restore ? "恢复普通桌面" : label };
            command.Click += (_, _) => desktopAction(action);
            menu.Items.Add(command);
        }

        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _collapseTool = Tool("", "", _ => ToggleCollapsed());
        _lockTool = Tool("", "", _ => Change(_box with { Locked = !_box.Locked }));
        Tool("M 3,8 L 13,8 M 8,3 L 8,13", "新建格子", _ => desktopAction(DesktopAction.NewBox));
        var more = Tool("M 3,8 L 4,8 M 7.5,8 L 8.5,8 M 12,8 L 13,8", "格子操作", tool => OpenBoxMenu(tool, menu));
        more.ContextMenu = menu;
        _caption.VerticalAlignment = VerticalAlignment.Stretch;
        _caption.Padding = new Thickness(11, 8, 4, 0);
        _caption.FontSize = 13;
        _caption.Background = Brushes.Transparent;
        var title = new DockPanel { Height = CollapsedHeight - 2 };
        DockPanel.SetDock(tools, Dock.Right);
        title.Children.Add(tools);
        title.Children.Add(_caption);
        _iconHeader = new Border { Child = title, BorderThickness = new Thickness(0, 0, 0, 1), ContextMenu = menu };
        _iconHeader.SetResourceReference(Border.BorderBrushProperty, "IconBoxHeaderRule");

        // 工具条隐去时保留原来的宽度，标题不会随鼠标进出跳动。
        var keyboardNavigation = true;
        void ShowTools()
        {
            var shown = IsMouseOver || (keyboardNavigation && IsKeyboardFocusWithin) || menu.IsOpen;
            tools.Opacity = shown ? 1 : 0;
            tools.IsHitTestVisible = shown;
        }
        MouseEnter += (_, _) => ShowTools();
        MouseLeave += (_, _) => ShowTools();
        IsKeyboardFocusWithinChanged += (_, _) => ShowTools();
        PreviewMouseDown += (_, _) => { keyboardNavigation = false; ShowTools(); };
        PreviewKeyDown += (_, _) => { keyboardNavigation = true; ShowTools(); };
        menu.Opened += (_, _) => ShowTools();
        menu.Closed += (_, _) => ShowTools();
        ShowTools();
        return _iconHeader;

        Button Tool(string glyph, string label, Action<Button> click)
        {
            var tool = new Button { Style = (Style)FindResource("IconBoxToolButton") };
            if (glyph.Length != 0) SetTool(tool, glyph, label);
            tool.Click += (_, _) => click(tool);
            tools.Children.Add(tool);
            return tool;
        }

        void Choices<T>(MenuItem parent, (T Value, string Label)[] options, Func<T> read, Action<T> write)
        {
            foreach (var (value, label) in options)
            {
                var option = new MenuItem { Header = label, IsCheckable = true };
                option.Click += (_, _) => write(value);
                menu.Opened += (_, _) => option.IsChecked = EqualityComparer<T>.Default.Equals(value, read());
                parent.Items.Add(option);
            }
        }
    }

    private static void OpenBoxMenu(UIElement anchor, ContextMenu menu)
    {
        menu.PlacementTarget = anchor;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private static void SetTool(Button button, string geometry, string label)
    {
        var glyph = new GlyphPath
        {
            Data = Geometry.Parse(geometry), Stretch = Stretch.None, StrokeThickness = 1.35,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        glyph.SetBinding(GlyphPath.StrokeProperty, new Binding(nameof(Foreground)) { Source = button });
        var area = new Canvas { Width = 16, Height = 16, IsHitTestVisible = false };
        area.Children.Add(glyph);
        button.Content = area;
        button.ToolTip = label;
        AutomationProperties.SetName(button, label);
    }

    private void InitializeIconSurface(Border frame)
    {
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        _iconFrame = frame;
        _iconFrame.CornerRadius = new CornerRadius(9);
        _iconFrame.SetResourceReference(Border.BorderBrushProperty, "IconBoxFrameRule");
        SetResourceReference(ForegroundProperty, "IconBoxInk");
        _items.Background = Brushes.Transparent;
        _items.SetResourceReference(ForegroundProperty, "IconBoxInk");
        _items.ItemContainerStyle = (Style)FindResource("IconBoxItem");
        _items.Padding = new Thickness(5, 3, 5, 4);
        _items.FontSize = 13;
        _status.SetResourceReference(TextBlock.ForegroundProperty, "IconBoxMuted");
        _status.Margin = new Thickness(11, 4, 9, 9);
        _status.FontSize = 12;
        if (SystemParameters.HighContrast)
        {
            Resources["IconBoxInk"] = SystemColors.WindowTextBrush;
            Resources["IconBoxMuted"] = SystemColors.WindowTextBrush;
            Resources["IconBoxFrameRule"] = SystemColors.WindowTextBrush;
            Resources["IconBoxHeaderRule"] = SystemColors.WindowTextBrush;
            Resources["IconBoxHover"] = SystemColors.ControlBrush;
            Resources["IconBoxSelection"] = SystemColors.HighlightBrush;
            Resources["IconBoxSelectedInk"] = SystemColors.HighlightTextBrush;
            Resources["IconBoxAccent"] = SystemColors.HighlightTextBrush;
        }
    }

    private void ApplyIconSurface()
    {
        if (_iconFrame == null) return;
        _iconFrame.Background = SystemParameters.HighContrast ? SystemColors.WindowBrush : (Brush)FindResource(
            _box.Surface == DesktopBoxSurface.Darker ? "IconBoxDarker" : "IconBoxTranslucent");
        _caption.ToolTip = _box.Name;
        _iconHeader!.BorderThickness = new Thickness(0, 0, 0, _box.Collapsed ? 0 : 1);
        SetTool(_collapseTool!, _box.Collapsed ? "M 4,6 L 8,10 L 12,6" : "M 4,10 L 8,6 L 12,10",
            _box.Collapsed ? "展开格子" : "收起格子");
        SetTool(_lockTool!, _box.Locked ? "M 5,7 V 5 A 3,3 0 0 1 11,5 V 7 M 4,7 H 12 V 13 H 4 Z"
            : "M 5,7 V 5 A 3,3 0 0 1 10.5,3.5 M 4,7 H 12 V 13 H 4 Z", _box.Locked ? "解锁位置" : "锁定位置");
    }

    private static FrameworkElementFactory CreateItemCaption()
    {
        var caption = new FrameworkElementFactory(typeof(TextBlock));
        caption.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        caption.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        caption.SetBinding(TextBlock.TextProperty, new Binding("Reference.Name"));
        caption.SetBinding(ToolTipProperty, new Binding("Reference.Target"));
        return caption;
    }

    private FrameworkElementFactory CreateItemIcon(double size)
    {
        var image = new FrameworkElementFactory(typeof(Image));
        image.SetValue(WidthProperty, size);
        image.SetValue(HeightProperty, size);
        image.AddHandler(LoadedEvent, new RoutedEventHandler(LoadIcon));
        return image;
    }
}
