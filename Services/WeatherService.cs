using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;

namespace WindowsDynamicIsland.Services;

public sealed class WeatherSnapshot
{
    public bool HasData { get; init; }
    public string TempText { get; init; } = "";
    public string Condition { get; init; } = "";
    public string City { get; init; } = "";
    public string IconGlyph { get; init; } = "☀";
}

/// <summary>
/// Lightweight keyless Weather fetcher (wttr.in JSON API, polled at most every 30 minutes).
/// </summary>
public sealed class WeatherService : IDisposable
{
    private readonly HttpClient _http;
    private DateTime _lastFetchUtc = DateTime.MinValue;
    private string _lastCityQuery = "\0";
    public WeatherSnapshot Current { get; private set; } = new();

    public WeatherService()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(7) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsDynamicIsland/3.0");
    }

    public async Task<WeatherSnapshot> RefreshIfNeededAsync(string cityQuery, bool force = false)
    {
        string normalized = (cityQuery ?? "").Trim();
        if (!force && Current.HasData && normalized == _lastCityQuery && (DateTime.UtcNow - _lastFetchUtc).TotalMinutes < 30)
            return Current;

        _lastCityQuery = normalized;
        _lastFetchUtc = DateTime.UtcNow;

        try
        {
            string locSegment = string.IsNullOrEmpty(normalized) ? "" : Uri.EscapeDataString(normalized);
            string url = $"https://wttr.in/{locSegment}?format=j1";
            using var resp = await _http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return Current;

            await using var stream = await resp.Content.ReadAsStreamAsync();
            using var doc = await JsonDocument.ParseAsync(stream);

            var currentArr = doc.RootElement.GetProperty("current_condition");
            if (currentArr.GetArrayLength() == 0) return Current;
            var cur = currentArr[0];

            string tempC = cur.TryGetProperty("temp_C", out var tp) ? tp.GetString() ?? "" : "";
            string desc = "";
            if (cur.TryGetProperty("weatherDesc", out var wd) && wd.GetArrayLength() > 0)
                desc = wd[0].GetProperty("value").GetString() ?? "";

            string city = normalized;
            if (string.IsNullOrEmpty(city) && doc.RootElement.TryGetProperty("nearest_area", out var area) && area.GetArrayLength() > 0)
            {
                if (area[0].TryGetProperty("areaName", out var an) && an.GetArrayLength() > 0)
                    city = an[0].GetProperty("value").GetString() ?? "";
            }

            if (!string.IsNullOrEmpty(tempC))
            {
                var (viDesc, glyph) = MapCondition(desc);
                Current = new WeatherSnapshot
                {
                    HasData = true,
                    TempText = $"{tempC}°C",
                    Condition = viDesc,
                    City = city,
                    IconGlyph = glyph
                };
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Weather] Fetch failed: {ex.Message}");
        }

        return Current;
    }

    private static (string ViText, string Glyph) MapCondition(string raw)
    {
        string low = raw.ToLowerInvariant();
        bool isNight = DateTime.Now.Hour >= 18 || DateTime.Now.Hour < 6;
        if (low.Contains("thunder") || low.Contains("storm")) return ("Có giông", "⛈");
        if (low.Contains("rain") || low.Contains("drizzle") || low.Contains("shower")) return ("Có mưa", "🌧");
        if (low.Contains("mist") || low.Contains("fog") || low.Contains("haze")) return ("Sương mù", "🌫");
        if (low.Contains("overcast") || low.Contains("cloudy")) return ("Nhiều mây", "☁");
        if (low.Contains("partly")) return ("Ít mây", isNight ? "🌙" : "⛅");
        if (low.Contains("clear") || low.Contains("sunny")) return (isNight ? "Quang đãng" : "Trời nắng", isNight ? "🌙" : "☀");
        return (string.IsNullOrWhiteSpace(raw) ? "Ổn định" : raw, isNight ? "🌙" : "☀");
    }

    public void Dispose() => _http.Dispose();
}
