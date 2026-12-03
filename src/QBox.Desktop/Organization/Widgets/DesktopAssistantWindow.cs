using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using QBox.Core.Organization;

namespace QBox.Desktop.Organization.Widgets;

internal sealed class DesktopAssistantWindow : DesktopWidgetWindow
{
    private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");
    private readonly WeatherService _weather;
    private readonly DispatcherTimer _timer;
    private readonly TextBlock _clock = new() { FontSize = 29, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _date = new() { FontSize = 13, Margin = new(0, 2, 0, 4) };
    private readonly TextBlock _forecast = new() { Text = "--°C", VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _time = new();
    private readonly WrapPanel _weatherLine = new();
    private readonly StackPanel _actions = new();
    private DesktopWidgetsConfig _config;
    private CancellationTokenSource? _weatherRequest;
    private DateTimeOffset _lastWeather;
    private bool _closed;

    internal DesktopAssistantWindow(DesktopWidgetsConfig config, DesktopWidgetPlacement placement, WeatherService weather,
        Action<DesktopWidgetPlacement> save, Func<IReadOnlyList<FenceBounds>> neighbors, Action hide,
        Action<string> search, (string Label, Action Invoke)[] commands)
        : base("桌面助手", placement, Color.FromRgb(228, 239, 251), save, neighbors, hide)
    {
        _config = config;
        _weather = weather;
        var root = new DockPanel();
        _time.Children.Add(_clock);
        _time.Children.Add(_date);
        _weatherLine.Children.Add(_forecast);
        _weatherLine.Children.Add(MakeButton("刷新天气", () => _ = RefreshWeatherAsync(true)));
        _time.Children.Add(_weatherLine);
        DockPanel.SetDock(_time, Dock.Top);
        root.Children.Add(_time);
        var quick = new WrapPanel { Margin = new(0, 5, 0, 6) };
        foreach (var (label, invoke) in commands) quick.Children.Add(MakeButton(label, invoke));
        _actions.Children.Add(quick);
        var input = new TextBox { ToolTip = "输入名称，按 Enter 在 QBox 全盘搜索", MinWidth = 100,
            VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(input, "全盘搜索");
        input.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            search(input.Text.Trim());
        };
        var searchRow = new DockPanel();
        var find = MakeButton("全盘搜索", () => search(input.Text.Trim()));
        DockPanel.SetDock(find, Dock.Right);
        searchRow.Children.Add(find);
        searchRow.Children.Add(input);
        _actions.Children.Add(searchRow);
        root.Children.Add(_actions);
        Body = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = root };
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Tick();
        Closed += (_, _) => { _closed = true; _timer.Stop(); _weatherRequest?.Cancel(); };
        _timer.Start();
        Present(config);
    }

    internal void Present(DesktopWidgetsConfig config)
    {
        var changed = config.WeatherEnabled != _config.WeatherEnabled ||
            config.WeatherCity != _config.WeatherCity || config.ShowClockWeather != _config.ShowClockWeather;
        _config = config;
        _time.Visibility = config.ShowClockWeather ? Visibility.Visible : Visibility.Collapsed;
        _actions.Visibility = config.ShowAssistant ? Visibility.Visible : Visibility.Collapsed;
        _weatherLine.Visibility = config.WeatherEnabled ? Visibility.Visible : Visibility.Collapsed;
        if (changed)
        {
            _weatherRequest?.Cancel();
            _lastWeather = default;
            _forecast.Text = "--°C";
        }
        Tick();
    }

    private void Tick()
    {
        var now = DateTime.Now;
        _clock.Text = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var lunar = DesktopLunarDate.Format(now.Date);
        _date.Text = now.ToString("yyyy年M月d日 dddd", Chinese) + (lunar.Length == 0 ? "" : "  农历" + lunar);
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
                _forecast.Text = forecast ?? "--°C";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (_weatherRequest == request) _weatherRequest = null; }
    }
}
