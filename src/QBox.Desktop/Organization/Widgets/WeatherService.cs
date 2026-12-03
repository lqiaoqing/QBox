using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace QBox.Desktop.Organization.Widgets;

internal sealed class WeatherService(string directory)
{
    private static readonly HttpClient Http = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _path = Path.Combine(directory, "desktop-weather.json");

    internal async Task<string?> ReadAsync(string city, bool refresh, CancellationToken token)
    {
        var cached = await ReadCacheAsync(token).ConfigureAwait(false);
        if (!refresh && cached != null && cached.City.Equals(city, StringComparison.OrdinalIgnoreCase) &&
            DateTimeOffset.UtcNow - cached.CheckedUtc < TimeSpan.FromMinutes(30)) return Format(cached);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            // 只查询用户填写的城市，时钟与农历不依赖这条联网请求。
            using var locations = await ReadJsonAsync("https://geocoding-api.open-meteo.com/v1/search?count=1&language=zh&name=" +
                Uri.EscapeDataString(city), limit.Token).ConfigureAwait(false);
            if (!locations.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0) return null;
            var result = results[0];
            var latitude = result.GetProperty("latitude").GetDouble();
            var longitude = result.GetProperty("longitude").GetDouble();
            var url = FormattableString.Invariant($"https://api.open-meteo.com/v1/forecast?latitude={latitude}&longitude={longitude}&current=temperature_2m,weather_code");
            using var forecast = await ReadJsonAsync(url, limit.Token).ConfigureAwait(false);
            var current = forecast.RootElement.GetProperty("current");
            var weather = new CachedWeather(city, result.GetProperty("name").GetString() ?? city,
                current.GetProperty("temperature_2m").GetDouble(), current.GetProperty("weather_code").GetInt32(), DateTimeOffset.UtcNow);
            try { DesktopStore.WriteJson(_path, weather); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            return Format(weather);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException) { return null; }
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

    private static string Format(CachedWeather weather)
    {
        var condition = weather.Code switch { 0 => "晴", 1 or 2 => "多云", 3 => "阴", 45 or 48 => "雾",
            >= 71 and <= 77 or 85 or 86 => "雪", >= 95 => "雷雨", _ => "雨" };
        return weather.Name + "  " + weather.Temperature.ToString("0", CultureInfo.InvariantCulture) + "°C  " + condition;
    }

    private sealed record CachedWeather(string City, string Name, double Temperature, int Code, DateTimeOffset CheckedUtc);
}
