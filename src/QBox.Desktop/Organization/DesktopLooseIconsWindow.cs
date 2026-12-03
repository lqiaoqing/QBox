using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using QBox.Core.Organization;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

internal sealed class DesktopLooseIconsWindow : Window
{
    internal const string IconDragFormat = "QBox.DesktopIcon.Reference";
    private static readonly Brush HitSurface = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
    private readonly Canvas _icons = new() { ClipToBounds = true };
    private Screen _screen;
    private double _scale = 1;
    private readonly Action<DesktopReference> _open;
    private readonly Action<string, Point> _release;
    private readonly Action _organize;
    private readonly Action _restore;
    private readonly Action<string> _reveal;

    internal DesktopLooseIconsWindow(Screen screen, Action<DesktopReference> open, Action<string, Point> release, Action organize,
        Action restore, Action<string> reveal)
    {
        _screen = screen;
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
        Content = _icons;
        DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(IconDragFormat) ? DragDropEffects.Link : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += (_, e) =>
        {
            if (e.Data.GetData(IconDragFormat) is string target)
                _release(target, _icons.PointToScreen(e.GetPosition(_icons)));
            e.Handled = true;
        };
    }

    internal nint Handle => new WindowInteropHelper(this).Handle;

    internal void Place(Screen screen)
    {
        _screen = screen;
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        var work = screen.WorkingArea;
        if (!SetWindowPos(hwnd, 0, work.Left, work.Top, work.Width, work.Height, 0x0014))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        _scale = GetDpiForWindow(hwnd) is > 0 and var dpi ? dpi / 96.0 : 1;
    }

    internal bool Contains(DesktopIconPosition position) =>
        _screen.WorkingArea.Contains(position.X + position.IconSize / 2, position.Y + position.IconSize / 2);

    internal void ForDrop(bool active) => Background = active ? HitSurface : Brushes.Transparent;

    internal void ShowIcons(DesktopIcon[] icons, ShellIconLoader? iconLoader)
    {
        _icons.Children.Clear();
        foreach (var icon in icons)
        {
            if (icon.Position is not { } position || !Contains(position)) continue;
            var item = new DesktopReference(icon.Name, icon.Target);
            var size = position.IconSize / _scale;
            var image = new Image { Width = size, Height = size, Margin = new Thickness(0, 0, 0, 3) };
            if (iconLoader != null)
            {
                var extension = Path.GetExtension(item.Target);
                var shortcut = extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) || extension.Equals(".url", StringComparison.OrdinalIgnoreCase);
                if (iconLoader.TryGetCached(item.Target, out var cached, position.IconSize, shortcut)) image.Source = cached;
                else iconLoader.Load(item.Target, source => Dispatcher.BeginInvoke(() =>
                {
                    if (image.IsLoaded) image.Source = source;
                }), position.IconSize, shortcut);
            }
            var label = new TextBlock
            {
                Text = icon.Name, TextAlignment = TextAlignment.Center,
                // 长的英文文件名在普通桌面上单行省略。多词和中日韩名称仍可按桌面单元换行。
                TextWrapping = icon.Name.Any(character => char.IsWhiteSpace(character) || character >= '\u2E80')
                    ? TextWrapping.Wrap : TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 32, Foreground = Brushes.White,
                FontSize = SystemFonts.IconFontSize,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { ShadowDepth = 1, BlurRadius = 4 }
            };
            var cells = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top };
            cells.Children.Add(image);
            cells.Children.Add(label);
            var card = new ListBoxItem { Content = cells, Width = position.CellWidth / _scale, Height = position.CellHeight / _scale,
                Background = HitSurface, ToolTip = icon.Name, Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
            var work = _screen.WorkingArea;
            // Explorer 的横坐标是图标锚点，卡片自身会居中绘制图像。
            var centeredInset = (position.CellWidth - position.IconSize) / 2.0;
            Canvas.SetLeft(card, (position.X - centeredInset - work.Left) / _scale);
            Canvas.SetTop(card, (position.Y - work.Top) / _scale + 4);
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

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
