using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace QBox.Desktop.Organization.Widgets;

internal sealed class WeatherService(string directory)
{
    private static readonly HttpClient Http = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _path = Path.Combine(directory, "desktop-weather-local.json");

    internal async Task<(string Place, string Detail, string Hint)> ReadAsync(bool refresh, CancellationToken token)
    {
        if (!refresh && await ReadCacheAsync(token) is { } cached &&
            DateTimeOffset.UtcNow - cached.CheckedUtc < TimeSpan.FromMinutes(30)) return Format(cached);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        (double Latitude, double Longitude)? location;
        try { location = await WindowsWeatherLocation.ReadAsync(limit.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { location = null; }
        if (location is not { } point)
            return ("", "定位不可用", "在 Windows 位置设置中允许定位，再点击重试");

        // 天气和城市名称只需要公里级位置，缓存仅记录显示内容。
        var latitude = Math.Round(point.Latitude, 2);
        var longitude = Math.Round(point.Longitude, 2);
        using var network = CancellationTokenSource.CreateLinkedTokenSource(token);
        network.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var place = ReadPlaceAsync(latitude, longitude, network.Token);
            var url = FormattableString.Invariant($"https://api.open-meteo.com/v1/forecast?latitude={latitude}&longitude={longitude}&current=temperature_2m,weather_code");
            using var forecast = await ReadJsonAsync(url, network.Token).ConfigureAwait(false);
            var current = forecast.RootElement.GetProperty("current");
            var weather = new CachedWeather(await place.ConfigureAwait(false),
                current.GetProperty("temperature_2m").GetDouble(), current.GetProperty("weather_code").GetInt32(), DateTimeOffset.UtcNow);
            token.ThrowIfCancellationRequested();
            try { DesktopStore.WriteJson(_path, weather); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            return Format(weather);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException or InvalidOperationException or KeyNotFoundException or FormatException) { }
        finally { network.Cancel(); }
        return ("", "天气暂不可用", "检查网络后点击重试");
    }

    private static async Task<string> ReadPlaceAsync(double latitude, double longitude, CancellationToken token)
    {
        try
        {
            var url = FormattableString.Invariant($"https://api.bigdatacloud.net/data/reverse-geocode-client?latitude={latitude}&longitude={longitude}&localityLanguage=zh");
            using var response = await ReadJsonAsync(url, token).ConfigureAwait(false);
            foreach (var field in new[] { "city", "locality", "principalSubdivision" })
                if (response.RootElement.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String &&
                    value.GetString() is { Length: > 0 } name) return name;
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or JsonException or IOException or InvalidOperationException) { }
        return "当前位置";
    }

    private async Task<CachedWeather?> ReadCacheAsync(CancellationToken token)
    {
        try
        {
            if (!File.Exists(_path)) return null;
            await using var stream = File.OpenRead(_path);
            return await JsonSerializer.DeserializeAsync<CachedWeather>(stream, Json, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static async Task<JsonDocument> ReadJsonAsync(string url, CancellationToken token)
    {
        await using var stream = await Http.GetStreamAsync(url, token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
    }

    private static (string Place, string Detail, string Hint) Format(CachedWeather weather)
    {
        var condition = weather.Code switch { 0 => "晴", 1 or 2 => "多云", 3 => "阴", 45 or 48 => "雾",
            >= 71 and <= 77 or 85 or 86 => "雪", >= 95 => "雷雨", _ => "雨" };
        return (weather.Place, weather.Temperature.ToString("0", CultureInfo.InvariantCulture) + "°C " + condition,
            $"Open-Meteo · {weather.CheckedUtc.ToLocalTime():HH:mm} 更新，点击刷新");
    }

    private sealed record CachedWeather(string Place, double Temperature, int Code, DateTimeOffset CheckedUtc);
}
