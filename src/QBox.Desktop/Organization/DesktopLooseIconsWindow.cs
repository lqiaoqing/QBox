using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using QBox.Core.Organization;

namespace QBox.Desktop.Organization;

internal sealed class DesktopLooseIconsWindow : Window
{
    internal const string IconDragFormat = "QBox.DesktopIcon.Reference";
    private static readonly Brush HitSurface = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
    private readonly WrapPanel _icons = new() { Orientation = Orientation.Vertical };
    private readonly Action<DesktopReference> _open;
    private readonly Action<string> _release;
    private readonly Action _organize;
    private readonly Action _restore;
    private readonly Action<string> _reveal;

    internal DesktopLooseIconsWindow(Action<DesktopReference> open, Action<string> release, Action organize,
        Action restore, Action<string> reveal)
    {
        _open = open;
        _release = release;
        _organize = organize;
        _restore = restore;
        _reveal = reveal;
        Title = "QBox 桌面图标";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        AllowDrop = true;
        Content = new ScrollViewer { Content = _icons, Padding = new Thickness(6, 8, 6, 8),
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(IconDragFormat) ? DragDropEffects.Link : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += (_, e) =>
        {
            if (e.Data.GetData(IconDragFormat) is string target) _release(target);
            e.Handled = true;
        };
    }

    internal nint Handle => new WindowInteropHelper(this).Handle;

    internal void Place()
    {
        var work = SystemParameters.WorkArea;
        Left = work.Left;
        Top = work.Top;
        Width = work.Width;
        Height = work.Height;
        _icons.Height = Math.Max(80, work.Height - 26);
    }

    internal void ForDrop(bool active) => Background = active ? HitSurface : Brushes.Transparent;

    internal void ShowIcons(DesktopIcon[] icons, ShellIconLoader? iconLoader)
    {
        _icons.Children.Clear();
        foreach (var icon in icons)
        {
            var item = new DesktopReference(icon.Name, icon.Target);
            var image = new Image { Width = 30, Height = 30, Margin = new Thickness(0, 0, 0, 3) };
            if (iconLoader != null)
            {
                if (iconLoader.TryGetCached(item.Target, out var cached)) image.Source = cached;
                else iconLoader.Load(item.Target, source => Dispatcher.BeginInvoke(() =>
                {
                    if (image.IsLoaded) image.Source = source;
                }));
            }
            var label = new TextBlock
            {
                Text = icon.Name, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 31, Foreground = Brushes.White,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { ShadowDepth = 1, BlurRadius = 4 }
            };
            var cells = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            cells.Children.Add(image);
            cells.Children.Add(label);
            var card = new ListBoxItem { Content = cells, Width = 81, Height = 70, Background = HitSurface, ToolTip = icon.Name,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
            System.Windows.Automation.AutomationProperties.SetName(card, icon.Name);
            card.MouseDoubleClick += (_, e) => { e.Handled = true; _open(item); };
            card.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; _open(item); } };
            card.PreviewMouseLeftButtonDown += (_, e) => card.Tag = e.GetPosition(card);
            card.PreviewMouseMove += (_, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || card.Tag is not Point point) return;
                var now = e.GetPosition(card);
                if (Math.Abs(now.X - point.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(now.Y - point.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                card.Tag = null;
                DragDrop.DoDragDrop(card, new DataObject(IconDragFormat, item.Target), DragDropEffects.Link);
                e.Handled = true;
            };
            var menu = new ContextMenu();
            AddMenu(menu, "打开", () => _open(item));
            if (!icon.IsShellItem) AddMenu(menu, "在资源管理器中定位", () => _reveal(item.Target));
            AddMenu(menu, "一键整理桌面", _organize);
            AddMenu(menu, "退出图标整理", _restore);
            card.ContextMenu = menu;
            _icons.Children.Add(card);
        }
    }

    private static void AddMenu(ContextMenu menu, string title, Action callback)
    {
        var item = new MenuItem { Header = title };
        item.Click += (_, _) => callback();
        menu.Items.Add(item);
    }
}
