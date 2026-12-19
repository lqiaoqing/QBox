using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using QBox.Core.Updates;
using ShapePath = System.Windows.Shapes.Path;

namespace QBox.Desktop;

internal enum ProductUpdatePhase { Idle, Available, Downloading, Installing, Retry }

internal sealed record UpdateDialogState(ProductUpdatePhase Phase, int Percent, string Status);

/// <summary>
/// 新版本更新说明弹窗：延续朱砂白与深色主题，展示版本摘要、完整说明链接与下载/安装状态，
/// 正文超出最大高度时独立滚动，底部操作按钮始终可见。
/// </summary>
internal sealed class UpdateNotesWindow : Window
{
    private const double CardWidth = 460;
    private const double CardMaxHeight = 580;
    private const double ContentPadding = 24;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    private readonly ProductUpdateInfo _update;
    private readonly Func<UpdateDialogState> _stateProvider;
    private readonly Action _onUpdate;
    private readonly Action _onClosed;
    private readonly TextBlock _statusText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _progress = new() { Height = 4, Width = 150, HorizontalAlignment = HorizontalAlignment.Left,
        Margin = new Thickness(0, 6, 0, 0), Maximum = 100, Visibility = Visibility.Collapsed };
    private readonly Button _laterButton;
    private readonly Button _primaryButton;

    public UpdateNotesWindow(ProductUpdateInfo update, Version installedVersion,
        Func<UpdateDialogState> stateProvider, Action onUpdate, Action<Uri> onOpenRelease, Action onClosed)
    {
        _update = update;
        _stateProvider = stateProvider;
        _onUpdate = onUpdate;
        _onClosed = onClosed;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = CardWidth;
        MaxHeight = CardMaxHeight;
        SizeToContent = SizeToContent.Height;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Opacity = 0;
        AutomationProperties.SetName(this, $"发现新版本 {update.Version}");

        var root = new Border
        {
            Width = CardWidth,
            MaxHeight = CardMaxHeight,
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(1),
            ClipToBounds = true
        };
        root.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        root.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 顶部：品牌图标、标题、当前版本到新版本，以及右上角关闭按钮。
        var header = new Grid { Margin = new Thickness(ContentPadding, 22, 16, 16) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new Image
        {
            Source = WindowIconHelper.TaskbarIcon,
            Width = 36,
            Height = 36,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 12, 0)
        };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        header.Children.Add(icon);
        var titles = new StackPanel();
        titles.Children.Add(Text("发现新版本", 20, "WarmInk", FontWeights.SemiBold));
        var versionLine = Text($"当前版本 {installedVersion} → {update.Version}", 13, "WarmMuted");
        versionLine.Margin = new Thickness(0, 3, 0, 0);
        titles.Children.Add(versionLine);
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);
        var closeButton = CreateCloseButton();
        Grid.SetColumn(closeButton, 2);
        header.Children.Add(closeButton);
        Grid.SetRow(header, 0);
        layout.Children.Add(header);

        var topDivider = new Border { Height = 1 };
        topDivider.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
        Grid.SetRow(topDivider, 1);
        layout.Children.Add(topDivider);

        // 中部：更新标题与摘要列表，超出可用高度时独立滚动。
        var body = new StackPanel { Margin = new Thickness(ContentPadding, 16, ContentPadding, 16) };
        if (!string.IsNullOrWhiteSpace(update.Title))
        {
            var releaseTitle = Text(update.Title, 14, "WarmAccent", FontWeights.SemiBold);
            releaseTitle.Margin = new Thickness(0, 0, 0, 10);
            body.Children.Add(releaseTitle);
        }
        var highlights = update.Notes;
        if (highlights.Length > 0)
        {
            var sectionTitle = Text("本次更新", 13, "WarmInk", FontWeights.SemiBold);
            sectionTitle.Margin = new Thickness(0, 0, 0, 10);
            body.Children.Add(sectionTitle);
            foreach (var highlight in highlights)
                body.Children.Add(BuildHighlight(highlight));
        }
        else
        {
            var generic = Text($"发现新版本 {update.Version}，建议更新以获得最新功能和问题修复。", 13, "WarmMuted");
            generic.LineHeight = 20;
            generic.Margin = new Thickness(0, 0, 0, 8);
            body.Children.Add(generic);
        }
        var link = CreateReleaseLinkButton(() => onOpenRelease(update.ReleaseUri));
        link.HorizontalAlignment = HorizontalAlignment.Left;
        link.Margin = new Thickness(0, 2, 0, 0);
        body.Children.Add(link);
        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Content = body
        };
        Grid.SetRow(scroller, 2);
        layout.Children.Add(scroller);

        var bottomDivider = new Border { Height = 1 };
        bottomDivider.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
        Grid.SetRow(bottomDivider, 3);
        layout.Children.Add(bottomDivider);

        // 底部：安装包大小/下载状态与操作按钮，固定显示不随正文滚动。
        var footer = new Grid { Margin = new Thickness(ContentPadding, 14, ContentPadding, 18) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var statusPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        statusPanel.Children.Add(_statusText);
        _progress.Style = Application.Current?.TryFindResource("UpdateProgressBar") as Style;
        statusPanel.Children.Add(_progress);
        footer.Children.Add(statusPanel);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _laterButton = CreateActionButton("稍后", "WarmButton", () => Close());
        _laterButton.Margin = new Thickness(0, 0, 8, 0);
        _primaryButton = CreateActionButton("立即更新", "WarmPrimaryButton", () => _onUpdate());
        _primaryButton.FontWeight = FontWeights.SemiBold;
        actions.Children.Add(_laterButton);
        actions.Children.Add(_primaryButton);
        Grid.SetColumn(actions, 1);
        footer.Children.Add(actions);
        Grid.SetRow(footer, 4);
        layout.Children.Add(footer);

        root.Child = layout;
        Content = root;
        Loaded += (_, _) =>
        {
            PlaceOnScreen();
            Opacity = 1;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
        Closed += (_, _) => _onClosed?.Invoke();
        Refresh();
    }

    internal Version UpdateVersion => _update.Version;
    internal ProductUpdateInfo Update => _update;

    internal void Refresh() => Refresh(_stateProvider());

    internal void Refresh(UpdateDialogState state)
    {
        switch (state.Phase)
        {
            case ProductUpdatePhase.Downloading:
                _statusText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
                _statusText.Text = state.Status.Length > 0
                    ? state.Status : $"正在下载 {_update.Version}… {state.Percent}%";
                _progress.Value = state.Percent;
                _progress.Visibility = Visibility.Visible;
                _primaryButton.Content = "正在下载…";
                _primaryButton.IsEnabled = false;
                _laterButton.Content = "稍后";
                _laterButton.IsEnabled = true;
                _laterButton.ToolTip = "关闭弹窗后将在后台继续下载";
                break;
            case ProductUpdatePhase.Installing:
                _statusText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
                _statusText.Text = state.Status.Length > 0 ? state.Status : "正在退出 QBox 以安装更新…";
                _progress.Visibility = Visibility.Collapsed;
                _primaryButton.Content = "正在安装…";
                _primaryButton.IsEnabled = false;
                _laterButton.Content = "稍后";
                _laterButton.IsEnabled = false;
                _laterButton.ToolTip = null;
                break;
            case ProductUpdatePhase.Retry:
                _statusText.SetResourceReference(TextBlock.ForegroundProperty, "WarmDanger");
                _statusText.Text = state.Status.Length > 0 ? state.Status : "下载或校验失败，请重试。";
                _progress.Visibility = Visibility.Collapsed;
                _primaryButton.Content = "重试";
                _primaryButton.IsEnabled = true;
                _laterButton.Content = "稍后";
                _laterButton.IsEnabled = true;
                _laterButton.ToolTip = null;
                break;
            default:
                _statusText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
                _statusText.Text = $"安装包 {FormatInstallerSize(_update.Size)}";
                _progress.Visibility = Visibility.Collapsed;
                _primaryButton.Content = "立即更新";
                _primaryButton.IsEnabled = true;
                _laterButton.Content = "稍后";
                _laterButton.IsEnabled = true;
                _laterButton.ToolTip = null;
                break;
        }
    }

    /// <summary>手动检查时允许把已有弹窗激活到前台。</summary>
    internal void ActivateFromUser()
    {
        ShowActivated = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Topmost = true;
        Topmost = false;
        Activate();
    }

    /// <summary>后台提醒显示后置于普通窗口顶部但不抢占当前输入焦点。</summary>
    internal void BringToFrontWithoutActivation()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
            SetWindowPos(hwnd, 0, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
    }

    internal static string FormatInstallerSize(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{bytes / 1024.0 / 1024.0:0.0} MB"
            : $"{Math.Max(1, bytes / 1024.0):0} KB";

    private void PlaceOnScreen()
    {
        var cursor = System.Windows.Forms.Cursor.Position;
        var screen = System.Windows.Forms.Screen.FromPoint(cursor);
        var dpi = MonitorDpiScale(cursor);
        var widthDip = ActualWidth > 0 ? ActualWidth : CardWidth;
        var heightDip = ActualHeight > 0 ? ActualHeight : 400;
        var widthPx = widthDip * dpi;
        var heightPx = heightDip * dpi;
        var leftPx = screen.WorkingArea.Left + Math.Max(0, (screen.WorkingArea.Width - widthPx) / 2);
        var topPx = screen.WorkingArea.Top + Math.Max(0, (screen.WorkingArea.Height - heightPx) / 2);
        Left = leftPx / dpi;
        Top = topPx / dpi;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
            SetWindowPos(hwnd, 0, (int)Math.Round(leftPx), (int)Math.Round(topPx), 0, 0,
                SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    private static double MonitorDpiScale(System.Drawing.Point point)
    {
        try
        {
            var monitor = MonitorFromPoint(new NativePoint { X = point.X, Y = point.Y }, 2);
            if (monitor != 0 && GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX > 0)
                return dpiX / 96.0;
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return 1.0;
    }

    private static TextBlock Text(string text, double size, string brushKey, FontWeight? weight = null)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = weight ?? FontWeights.Normal,
            Margin = new Thickness(0)
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        return block;
    }

    private static UIElement BuildHighlight(ProductUpdateHighlight highlight)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var dot = new Ellipse { Width = 5, Height = 5, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 9, 0) };
        dot.SetResourceReference(Shape.FillProperty, "WarmAccent");
        row.Children.Add(dot);
        var texts = new StackPanel();
        texts.Children.Add(Text(highlight.Title, 13.5, "WarmInk", FontWeights.SemiBold));
        if (!string.IsNullOrEmpty(highlight.Description))
        {
            var description = Text(highlight.Description, 13, "WarmMuted");
            description.LineHeight = 19;
            description.Margin = new Thickness(0, 2, 0, 0);
            texts.Children.Add(description);
        }
        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);
        return row;
    }

    private Button CreateCloseButton()
    {
        var path = new ShapePath
        {
            Data = Geometry.Parse("M 2,2 L 10,10 M 10,2 L 2,10"),
            Width = 12,
            Height = 12,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        path.SetResourceReference(Shape.StrokeProperty, "WarmMuted");
        var button = new Button
        {
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Content = path,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = true,
            ToolTip = "关闭",
            VerticalAlignment = VerticalAlignment.Top
        };
        AutomationProperties.SetName(button, "关闭更新说明");
        button.Template = CreateHoverTemplate(5, "WarmSelected");
        button.Click += (_, _) => Close();
        return button;
    }

    private Button CreateReleaseLinkButton(Action click)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(Text("查看完整更新说明", 13, "WarmAccent", FontWeights.SemiBold));
        var arrow = new ShapePath
        {
            Data = Geometry.Parse("M 1,7 L 7,1 M 2,1 H 7 V 6"),
            Width = 8,
            Height = 8,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.25,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        arrow.SetResourceReference(Shape.StrokeProperty, "WarmAccent");
        content.Children.Add(arrow);
        var button = new Button
        {
            Content = content,
            Padding = new Thickness(0, 2, 0, 2),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = true
        };
        button.Template = CreateHoverTemplate(4, "WarmSelected");
        AutomationProperties.SetName(button, "查看完整更新说明");
        button.Click += (_, _) => click();
        return button;
    }

    private Button CreateActionButton(string label, string styleKey, Action click)
    {
        var button = new Button
        {
            Content = label,
            MinWidth = 76,
            Padding = new Thickness(16, 7, 16, 7),
            Focusable = true,
            Style = Application.Current?.TryFindResource(styleKey) as Style
        };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => click();
        return button;
    }

    private static ControlTemplate CreateHoverTemplate(double radius, string hoverBrushKey)
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "Bg";
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension(hoverBrushKey), "Bg"));
        template.Triggers.Add(hover);
        return template;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
}
