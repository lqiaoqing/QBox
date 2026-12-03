using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using QBox.Core.Organization;
using QBox.Windows;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

internal sealed class DesktopCanvasWindow : Window
{
    internal const string IconDragFormat = "QBox.Desktop.IconTargets";
    private readonly Canvas _canvas = new() { Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)) };
    private readonly Screen _screen;
    private readonly Action<DesktopIcon> _open;
    private readonly Dictionary<DesktopIcon, StackPanel> _tiles = [];
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly Border _marquee = new() { Background = new SolidColorBrush(Color.FromArgb(65, 36, 113, 238)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(190, 43, 115, 240)), BorderThickness = new(1), IsHitTestVisible = false };
    private DesktopIcon? _anchor;
    private Point? _boxStart;
    private string[] _beforeBox = [];
    internal nint Handle => new WindowInteropHelper(this).Handle;

    internal DesktopCanvasWindow(Screen screen, Action<string[], Point> drop, Action<DesktopAction> command,
        Action<DesktopIcon> open, DesktopItemCommands files, Action refresh, Action doubleClick,
        Func<DesktopWidgetKind, bool> widgetEnabled)
    {
        _screen = screen;
        _open = open;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Content = _canvas;
        AllowDrop = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        SourceInitialized += (_, _) =>
        {
            var bounds = screen.Bounds;
            DesktopDisplay.Place(Handle, bounds.Left, bounds.Top, bounds.Width, bounds.Height);
        };
        DragOver += (_, e) =>
        {
            e.Effects = DragTargets(e.Data) is { Length: > 0 } ? DragDropEffects.Link : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += (_, e) =>
        {
            if (DragTargets(e.Data) is { Length: > 0 } targets) drop(targets, PointToScreen(e.GetPosition(this)));
            e.Handled = true;
        };
        var menu = new ContextMenu();
        foreach (var (action, _, label) in DesktopActions.ArrangementCommands)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => command(action);
            menu.Items.Add(item);
        }
        var widgets = new MenuItem { Header = "桌面小组件" };
        foreach (var (kind, action, _, label) in DesktopActions.WidgetCommands)
        {
            var item = new MenuItem { Header = label };
            widgets.SubmenuOpened += (_, _) => item.IsChecked = widgetEnabled(kind);
            item.Click += (_, _) => command(action);
            widgets.Items.Add(item);
        }
        menu.Items.Add(widgets);
        _canvas.ContextMenu = menu;
        var nativeActions = new (string Label, Action Action)[]
        {
            ("刷新", refresh), ("新建文件夹", () => files.Create(true)),
            ("新建文本文档", () => files.Create(false)), ("显示设置", files.DisplaySettings)
        };
        menu.Items.Insert(0, new Separator());
        foreach (var (label, action) in nativeActions.Reverse())
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => action();
            menu.Items.Insert(0, item);
        }
        _canvas.Focusable = true;
        PreviewKeyDown += (_, e) =>
        {
            var selection = Selected();
            FrameworkElement anchor = selection.Length == 1 ? _tiles[selection[0]] : _canvas;
            files.Key(this, e, selection, () => Select(_tiles.Keys), anchor);
        };
        _canvas.MouseLeftButtonDown += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, _canvas)) return;
            if (e.ClickCount == 2) { doubleClick(); e.Handled = true; return; }
            _canvas.Focus();
            _beforeBox = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? [.. _selected] : [];
            if (_beforeBox.Length == 0) Select([]);
            _boxStart = e.GetPosition(_canvas);
            _canvas.CaptureMouse();
        };
        _canvas.MouseMove += (_, e) =>
        {
            if (_boxStart is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
            var bounds = new Rect(start, e.GetPosition(_canvas));
            if (!_canvas.Children.Contains(_marquee)) _canvas.Children.Add(_marquee);
            Canvas.SetLeft(_marquee, bounds.Left);
            Canvas.SetTop(_marquee, bounds.Top);
            _marquee.Width = bounds.Width;
            _marquee.Height = bounds.Height;
            var hit = _tiles.Where(pair => bounds.IntersectsWith(new Rect(pair.Value.TranslatePoint(default, _canvas), pair.Value.RenderSize)));
            Select(_tiles.Keys.Where(item => _beforeBox.Contains(item.Target, StringComparer.OrdinalIgnoreCase)).Concat(hit.Select(pair => pair.Key)));
        };
        _canvas.MouseLeftButtonUp += (_, _) => EndMarquee();
        _canvas.LostMouseCapture += (_, _) => EndMarquee();
        Files = files;
    }

    private DesktopItemCommands Files { get; }

    private void EndMarquee()
    {
        _boxStart = null;
        _canvas.Children.Remove(_marquee);
        if (_canvas.IsMouseCaptured) _canvas.ReleaseMouseCapture();
    }

    private DesktopIcon[] Selected() => _tiles.Keys.Where(item => _selected.Contains(item.Target)).ToArray();

    private void Select(IEnumerable<DesktopIcon> items)
    {
        var selected = items.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _selected.Clear();
        _selected.UnionWith(selected);
        foreach (var (icon, tile) in _tiles)
            tile.Background = _selected.Contains(icon.Target) ? new SolidColorBrush(Color.FromArgb(105, 47, 127, 239)) : Brushes.Transparent;
    }

    internal void Present(IEnumerable<(DesktopIcon Icon, DesktopLoosePosition Position)> items, DesktopIconMetrics metrics,
        IReadOnlyDictionary<string, ImageSource?> images, bool hidden)
    {
        _canvas.Children.Clear();
        _tiles.Clear();
        if (hidden) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        foreach (var (item, position) in items.OrderBy(entry => entry.Position.X).ThenBy(entry => entry.Position.Y))
        {
            var iconWidth = item.Position.IconSize / dpi.DpiScaleX;
            var titlePadding = (int)Math.Round(3 * dpi.DpiScaleX);
            var extraWidth = Math.Max(0, item.Position.CellWidth - titlePadding - item.Position.IconSize);
            // 双侧留白取偶数像素，避免 WPF 对半像素四舍五入后把图标向右移一像素。
            var labelWidth = (item.Position.IconSize + (extraWidth & ~1)) / dpi.DpiScaleX;
            var icon = new Image { Source = images.GetValueOrDefault(item.Target), Width = iconWidth,
                Height = item.Position.IconSize / dpi.DpiScaleY, Stretch = Stretch.Fill, HorizontalAlignment = HorizontalAlignment.Center };
            var name = new IconTitle(item.Name, metrics) { Width = labelWidth, Margin = new Thickness(0, 4 / dpi.DpiScaleY, 0, 0) };
            var tile = new StackPanel { Width = labelWidth, Background = Brushes.Transparent, Focusable = true };
            tile.Children.Add(icon);
            tile.Children.Add(name);
            System.Windows.Automation.AutomationProperties.SetName(tile, item.Name);
            Point? down = null;
            var collapseOnClick = false;
            tile.MouseLeftButtonDown += (_, e) =>
            {
                tile.Focus();
                if (e.ClickCount == 2) { _open(item); e.Handled = true; return; }
                down = e.GetPosition(tile);
                var modifiers = Keyboard.Modifiers;
                collapseOnClick = modifiers == ModifierKeys.None && _selected.Contains(item.Target);
                if (modifiers.HasFlag(ModifierKeys.Shift) && _anchor != null &&
                    _tiles.Keys.FirstOrDefault(icon => icon.Target == _anchor.Target) is { } first)
                {
                    var order = _tiles.Keys.ToList();
                    var a = order.IndexOf(first);
                    var b = order.IndexOf(item);
                    Select(order.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1));
                }
                else if (modifiers.HasFlag(ModifierKeys.Control))
                    Select(_selected.Contains(item.Target) ? Selected().Where(icon => icon != item) : [.. Selected(), item]);
                else if (!collapseOnClick) Select([item]);
                if (!modifiers.HasFlag(ModifierKeys.Shift)) _anchor = item;
                tile.CaptureMouse();
                e.Handled = true;
            };
            tile.MouseLeftButtonUp += (_, _) =>
            {
                if (down != null && collapseOnClick) Select([item]);
                down = null;
                if (tile.IsMouseCaptured) tile.ReleaseMouseCapture();
            };
            tile.MouseMove += (_, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || down is not { } start ||
                    (e.GetPosition(tile) - start).Length < SystemParameters.MinimumHorizontalDragDistance ||
                    !_selected.Contains(item.Target)) return;
                down = null;
                tile.ReleaseMouseCapture();
                DragDrop.DoDragDrop(tile, new DataObject(IconDragFormat, Selected().Select(icon => icon.Target).ToArray()), DragDropEffects.Link);
            };
            tile.PreviewMouseRightButtonUp += (_, e) =>
            {
                if (!_selected.Contains(item.Target)) Select([item]);
                tile.Focus();
                var at = PointToScreen(e.GetPosition(this));
                e.Handled = Files.ShowMenu(this, Selected(), at);
            };
            // Explorer 的图标原点到图形、图形到标题均使用固定像素间距。
            Canvas.SetLeft(tile, (position.X - _screen.Bounds.Left) / dpi.DpiScaleX + (iconWidth - labelWidth) / 2);
            Canvas.SetTop(tile, (position.Y + 5 - _screen.Bounds.Top) / dpi.DpiScaleY);
            _canvas.Children.Add(tile);
            _tiles.Add(item, tile);
        }
        Select(Selected());
    }

    internal static string[]? DragTargets(IDataObject data) =>
        data.GetData(IconDragFormat) as string[] ?? data.GetData(DataFormats.FileDrop) as string[];

    private sealed class IconTitle(string title, DesktopIconMetrics metrics) : FrameworkElement
    {
        private FormattedText? _first, _second;
        private double _lineGap;

        protected override Size MeasureOverride(Size available)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            _lineGap = 2 / dpi.DpiScaleY;
            var typeface = new Typeface(new FontFamily(metrics.FontFamily), metrics.Italic ? FontStyles.Italic : FontStyles.Normal,
                FontWeight.FromOpenTypeWeight(Math.Clamp(metrics.FontWeight, 1, 999)), FontStretches.Normal);
            var width = Math.Max(1, double.IsInfinity(available.Width) ? Width : available.Width);
            FormattedText Format(string text) => new(text, CultureInfo.CurrentUICulture, FlowDirection, typeface, metrics.FontSize,
                SystemParameters.HighContrast ? SystemColors.WindowTextBrush : Brushes.White, dpi.PixelsPerDip);
            FormattedText Line(string text)
            {
                var line = Format(text);
                line.MaxTextWidth = width;
                line.MaxLineCount = 1;
                line.Trimming = TextTrimming.CharacterEllipsis;
                line.TextAlignment = TextAlignment.Center;
                return line;
            }

            var boundary = 0;
            if (metrics.Wrap && Format(title).Width > width)
            {
                // 超长首词单独截断，下一行从下一个词起；保持与 Explorer 的标题分段一致。
                for (var index = title.IndexOf(' '); index > 0; index = title.IndexOf(' ', index + 1))
                {
                    if (Format(title[..index]).Width > width && boundary != 0) break;
                    boundary = index;
                    if (Format(title[..index]).Width > width) break;
                }
                if (boundary == 0)
                {
                    var elements = StringInfo.ParseCombiningCharacters(title);
                    boundary = elements.LastOrDefault(index => Format(title[..index]).Width <= width);
                }
            }
            _first = Line(boundary > 0 ? title[..boundary] : title);
            _second = boundary > 0 ? Line(title[boundary..].TrimStart()) : null;
            return new(Width, _first.Height + (_second == null ? 0 : _second.Height + _lineGap));
        }

        protected override void OnInitialized(EventArgs e)
        {
            base.OnInitialized(e);
            if (!SystemParameters.HighContrast)
                Effect = new DropShadowEffect { Color = Colors.Black, ShadowDepth = 1, BlurRadius = 2, Opacity = 1 };
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (_first == null) return;
            drawingContext.DrawText(_first, default);
            if (_second != null) drawingContext.DrawText(_second, new Point(0, _first.Height + _lineGap));
        }
    }
}
