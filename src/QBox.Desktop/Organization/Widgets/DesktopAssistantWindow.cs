using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using QBox.Core.Organization;

namespace QBox.Desktop.Organization.Widgets;

/// <summary>
/// 元气风格桌面助手：集成时钟日期农历、可选联网天气、4×2 规整工具快捷矩阵与全盘搜索胶囊框。
/// </summary>
internal sealed class DesktopAssistantWindow : DesktopWidgetWindow
{
    private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");
    private readonly WeatherService _weather;
    private readonly DispatcherTimer _timer;
    private readonly TextBlock _clockMain = new() { FontSize = 27, FontWeight = FontWeights.Light, LineHeight = 29 };
    private readonly TextBlock _clockSec = new() { FontSize = 12, Margin = new(4, 0, 0, 4), VerticalAlignment = VerticalAlignment.Bottom };
    private readonly TextBlock _date = new() { FontSize = 12, Margin = new(0, 2, 0, 0) };
    private readonly TextBlock _weatherCity = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock _weatherTemp = new() { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly Grid _headerRow = new() { Margin = new(2, 0, 2, 8) };
    private readonly StackPanel _weatherBox = new() { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand };
    private readonly StackPanel _actions = new();
    private readonly Border _searchPill = new() { CornerRadius = new(16), BorderThickness = new(1), Padding = new(10, 4, 8, 4), Margin = new(0, 8, 0, 0) };
    private readonly TextBox _searchInput = new() { BorderThickness = new(0), Background = Brushes.Transparent, VerticalContentAlignment = VerticalAlignment.Center, FontSize = 12.5 };
    private readonly TextBlock _searchHint = new() { Text = "搜索全盘文件、应用…", FontSize = 12.5, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly List<(Button Host, System.Windows.Shapes.Path Icon, TextBlock Label)> _tileButtons = [];
    private DesktopWidgetsConfig _config;
    private CancellationTokenSource? _weatherRequest;
    private DateTimeOffset _lastWeather;
    private bool _closed;

    internal DesktopAssistantWindow(DesktopWidgetsConfig config, DesktopWidgetPlacement placement, WeatherService weather,
        Action<DesktopWidgetPlacement> save, Func<IReadOnlyList<FenceBounds>> neighbors, Action hide,
        Action<string> search, (string Label, Action Invoke)[] commands, SnapGuideWindow? guides = null)
        : base("桌面助手", placement, Color.FromRgb(26, 32, 42), save, neighbors, hide, guides)
    {
        _config = config;
        _weather = weather;

        var root = new StackPanel();

        // 顶部左时钟/农历，右天气信息。
        _headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftClock = new StackPanel();
        var clockLine = new StackPanel { Orientation = Orientation.Horizontal };
        clockLine.Children.Add(_clockMain);
        clockLine.Children.Add(_clockSec);
        leftClock.Children.Add(clockLine);
        leftClock.Children.Add(_date);
        _headerRow.Children.Add(leftClock);

        var sunIcon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 8,4 A 4,4 0 1 0 8,12 A 4,4 0 1 0 8,4 M 8,1 V 2.5 M 8,13.5 V 15 M 1,8 H 2.5 M 13.5,8 H 15 M 3,3 L 4,4 M 12,12 L 13,13 M 13,3 L 12,4 M 4,12 L 3,13"),
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            Stroke = new SolidColorBrush(Color.FromRgb(255, 210, 92)),
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new(0, 0, 0, 2)
        };
        _weatherBox.ToolTip = "点击刷新天气";
        _weatherBox.Children.Add(sunIcon);
        _weatherBox.Children.Add(_weatherTemp);
        _weatherBox.Children.Add(_weatherCity);
        _weatherBox.MouseLeftButtonUp += (_, _) => _ = RefreshWeatherAsync(true);
        Grid.SetColumn(_weatherBox, 1);
        _headerRow.Children.Add(_weatherBox);
        root.Children.Add(_headerRow);

        // 中部 4×2 规整快捷工具矩阵。
        var grid = new UniformGrid { Columns = 4 };
        foreach (var (label, invoke) in commands)
        {
            var iconPath = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(ResolveGlyph(label)),
                Width = 17,
                Height = 17,
                Stretch = Stretch.Uniform,
                StrokeThickness = 1.35,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new(0, 2, 0, 4)
            };
            var textBlock = new TextBlock
            {
                Text = ShortLabel(label),
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var stack = new StackPanel();
            stack.Children.Add(iconPath);
            stack.Children.Add(textBlock);

            var btn = new Button
            {
                Content = stack,
                Padding = new(2, 6, 2, 6),
                Margin = new(2),
                Cursor = Cursors.Hand,
                Focusable = false,
                Background = Brushes.Transparent,
                BorderThickness = new(0),
                ToolTip = label
            };
            System.Windows.Automation.AutomationProperties.SetName(btn, label);
            var border = new FrameworkElementFactory(typeof(Border));
            border.Name = "TileBg";
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            border.AppendChild(presenter);
            var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
            var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("WidgetHover"), "TileBg"));
            template.Triggers.Add(hover);
            btn.Template = template;
            btn.Click += (_, _) => invoke();

            _tileButtons.Add((btn, iconPath, textBlock));
            grid.Children.Add(btn);
        }
        _actions.Children.Add(grid);

        // 底部一体化圆角胶囊搜索栏。
        var searchGrid = new Grid();
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var searchIcon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 6,1.5 A 4.5,4.5 0 1 0 6,10.5 A 4.5,4.5 0 1 0 6,1.5 M 9.5,9.5 L 13,13"),
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new(0, 0, 7, 0),
            Cursor = Cursors.Hand
        };
        searchIcon.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground)) { Source = _searchInput });
        searchIcon.MouseLeftButtonUp += (_, _) => search(_searchInput.Text.Trim());
        searchGrid.Children.Add(searchIcon);

        System.Windows.Automation.AutomationProperties.SetName(_searchInput, "全盘搜索");
        _searchInput.TextChanged += (_, _) =>
            _searchHint.Visibility = string.IsNullOrEmpty(_searchInput.Text) ? Visibility.Visible : Visibility.Collapsed;
        _searchInput.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            search(_searchInput.Text.Trim());
        };
        var inputHost = new Grid();
        inputHost.Children.Add(_searchHint);
        inputHost.Children.Add(_searchInput);
        Grid.SetColumn(inputHost, 1);
        searchGrid.Children.Add(inputHost);
        _searchPill.Child = searchGrid;
        _actions.Children.Add(_searchPill);

        root.Children.Add(_actions);
        Body = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = root };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Tick();
        Closed += (_, _) => { _closed = true; _timer.Stop(); _weatherRequest?.Cancel(); };
        Present(config);
    }

    protected override void OnTintApplied()
    {
        _clockMain.Foreground = InkBrush;
        _clockSec.Foreground = MutedInkBrush;
        _date.Foreground = MutedInkBrush;
        _weatherTemp.Foreground = InkBrush;
        _weatherCity.Foreground = MutedInkBrush;
        _searchPill.Background = SubtleSurfaceBrush;
        _searchPill.BorderBrush = SubtleBorderBrush;
        _searchInput.Foreground = InkBrush;
        _searchInput.CaretBrush = InkBrush;
        _searchHint.Foreground = MutedInkBrush;
        foreach (var (_, icon, label) in _tileButtons)
        {
            icon.Stroke = InkBrush;
            label.Foreground = MutedInkBrush;
        }
    }

    internal void Present(DesktopWidgetsConfig config)
    {
        var changed = config.WeatherEnabled != _config.WeatherEnabled ||
            config.WeatherCity != _config.WeatherCity || config.ShowClockWeather != _config.ShowClockWeather;
        _config = config;
        _headerRow.Visibility = config.ShowClockWeather ? Visibility.Visible : Visibility.Collapsed;
        _actions.Visibility = config.ShowAssistant ? Visibility.Visible : Visibility.Collapsed;
        _weatherBox.Visibility = config.WeatherEnabled ? Visibility.Visible : Visibility.Collapsed;
        if (changed)
        {
            _weatherRequest?.Cancel();
            _lastWeather = default;
            _weatherTemp.Text = "--°C";
            _weatherCity.Text = string.IsNullOrWhiteSpace(config.WeatherCity) ? "未设城市" : config.WeatherCity;
        }
        if (config.ShowClockWeather)
        {
            _timer.Start();
            Tick();
        }
        else _timer.Stop();
    }

    private void Tick()
    {
        var now = DateTime.Now;
        _clockMain.Text = now.ToString("HH:mm", CultureInfo.InvariantCulture);
        _clockSec.Text = now.ToString("ss", CultureInfo.InvariantCulture);
        var lunar = DesktopLunarDate.Format(now.Date);
        _date.Text = now.ToString("M月d日 ddd", Chinese) + (lunar.Length == 0 ? "" : " · 农历" + lunar);
        if (_weatherRequest == null && DateTimeOffset.UtcNow - _lastWeather >= TimeSpan.FromMinutes(30))
            _ = RefreshWeatherAsync(false);
    }

    private async Task RefreshWeatherAsync(bool refresh)
    {
        if (_closed || !_config.ShowClockWeather || !_config.WeatherEnabled || string.IsNullOrWhiteSpace(_config.WeatherCity)) return;
        _weatherRequest?.Cancel();
        using var request = new CancellationTokenSource();
        _weatherRequest = request;
        _lastWeather = DateTimeOffset.UtcNow;
        var city = _config.WeatherCity;
        try
        {
            var forecast = await _weather.ReadAsync(city, refresh, request.Token);
            if (!_closed && _weatherRequest == request && !request.IsCancellationRequested)
            {
                if (forecast == null)
                {
                    _weatherTemp.Text = "--°C";
                    _weatherCity.Text = city;
                }
                else
                {
                    var parts = forecast.Split("  ", StringSplitOptions.RemoveEmptyEntries);
                    _weatherCity.Text = parts.Length >= 1 ? parts[0] : city;
                    _weatherTemp.Text = parts.Length >= 3 ? $"{parts[1]} {parts[2]}" : forecast;
                }
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (_weatherRequest == request) _weatherRequest = null; }
    }

    private static string ShortLabel(string label) => label switch
    {
        "整理 / 还原" => "桌面整理",
        "新建便签" => "便签",
        "新建待办" => "待办",
        "锁屏" => "一键锁屏",
        _ => label
    };

    private static string ResolveGlyph(string label) => label switch
    {
        "截图" => "M 2,5 V 2 H 5 M 11,2 H 14 V 5 M 14,11 V 14 H 11 M 5,14 H 2 V 11",
        "剪贴板" => "M 5,3 H 3.5 Q 2,3 2,4.5 V 13 Q 2,14.5 3.5,14.5 H 12.5 Q 14,14.5 14,13 V 4.5 Q 14,3 12.5,3 H 11 M 5.5,2 H 10.5 V 4.5 H 5.5 Z",
        "翻译" => "M 1.5,3.5 H 9 M 5.2,2 V 3.5 M 3,3.5 C 3,7 5.5,8.5 8.5,10 M 7.5,3.5 C 7.5,7 4.5,9.5 1.5,11 M 9,14 L 12,6.5 L 15,14 M 10,11.5 H 14",
        "整理 / 还原" => "M 2,2 H 6.5 V 6.5 H 2 Z M 9.5,2 H 14 V 6.5 H 9.5 Z M 2,9.5 H 6.5 V 14 H 2 Z M 9.5,9.5 H 14 V 14 H 9.5 Z",
        "新建便签" => "M 2.5,2 H 13.5 V 10.5 L 10.5,13.5 H 2.5 Z M 10.5,10.5 H 13.5 M 5,5.5 H 11 M 5,8.5 H 8.5",
        "新建待办" => "M 3,4 L 4.5,5.5 L 7,3 M 8.5,4.5 H 13.5 M 3,8.5 L 4.5,10 L 7,7.5 M 8.5,9 H 13.5 M 3,13 H 13.5",
        "锁屏" => "M 5,6.5 V 4.5 A 3,3 0 0 1 11,4.5 V 6.5 M 3.5,6.5 H 12.5 V 13.5 H 3.5 Z",
        _ => "M 3,2 H 13 V 14 H 3 Z M 5.5,4.5 H 10.5 M 5.5,8 H 6.5 M 9.5,8 H 10.5 M 5.5,11 H 6.5 M 9.5,11 H 10.5"
    };
}
