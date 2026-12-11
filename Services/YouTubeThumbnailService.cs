using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;

namespace WindowsDynamicIsland.Services;

/// <summary>
/// Ultra-lightweight static HD YouTube video thumbnail fetcher.
/// Zero WebView2, zero Chromium processes, zero video decoding!
/// Resolves the exact matching YouTube videoId by title + artist + duration and downloads
/// a single crisp 16:9 HD still frame (maxresdefault / cropped sddefault / hqdefault),
/// decoded directly at 560px width (~700 KB frozen BitmapSource, capped 12-track LRU cache).
/// </summary>
public sealed class YouTubeThumbnailService : IDisposable
{
    private sealed record VideoCandidate(string VideoId, string Title, string Channel, int DurationSeconds, int Score);

    private static readonly Regex InitialDataRegex = new(@"var\s+ytInitialData\s*=\s*(\{.*?\});\s*</script>", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex HashtagRegex = new(@"#\S+", RegexOptions.Compiled);
    private static readonly Regex NonWordRegex = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);
    private const int MaxThumbCache = 12;

    private readonly HttpClient _http;
    private readonly Dictionary<string, BitmapSource?> _thumbCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _lruOrder = new();
    private readonly object _cacheLock = new();

    private CancellationTokenSource? _cts;
    private string _activeTrackKey = "";
    private bool _disposed;

    public event Action<string, BitmapSource>? ThumbnailReady;

    public YouTubeThumbnailService()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("vi-VN,vi;q=0.9,en-US;q=0.8,en;q=0.7");
    }

    public void RequestTrack(string title, string artist, string sourceApp, TimeSpan duration)
    {
        if (_disposed) return;

        string cleanTitle = (title ?? "").Trim();
        string cleanArtist = (artist ?? "").Trim();
        if (cleanTitle.Length < 2)
        {
            ClearActive();
            return;
        }

        int durBucket = (int)Math.Round(duration.TotalSeconds / 3.0) * 3;
        string trackKey = $"{cleanTitle}|{cleanArtist}|{durBucket}";
        if (trackKey == _activeTrackKey) return;

        _activeTrackKey = trackKey;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        // Instant hit from tiny LRU cache
        lock (_cacheLock)
        {
            if (_thumbCache.TryGetValue(trackKey, out var cached))
            {
                if (cached != null)
                    ThumbnailReady?.Invoke(trackKey, cached);
                return;
            }
        }

        _ = ResolveAndDownloadAsync(trackKey, cleanTitle, cleanArtist, sourceApp, duration, ct);
    }

    public void ClearActive()
    {
        _activeTrackKey = "";
        _cts?.Cancel();
    }

    private async Task ResolveAndDownloadAsync(
        string trackKey,
        string rawTitle,
        string rawArtist,
        string sourceApp,
        TimeSpan duration,
        CancellationToken ct)
    {
        try
        {
            string cleanTitle = HashtagRegex.Replace(rawTitle, "").Trim();
            string cleanArtist = CleanArtistForSearch(rawArtist);
            int durSec = (int)Math.Round(duration.TotalSeconds);

            string query = string.IsNullOrWhiteSpace(cleanArtist) || cleanTitle.Contains(cleanArtist, StringComparison.OrdinalIgnoreCase)
                ? cleanTitle
                : $"{cleanTitle} {cleanArtist}";

            var parsed = await FetchYouTubeSearchResultsAsync(query, ct);
            var top = RankCandidates(parsed, cleanTitle, cleanArtist, sourceApp, durSec);

            if (top.Count == 0 && !string.Equals(query, cleanTitle, StringComparison.OrdinalIgnoreCase))
            {
                var fallback = await FetchYouTubeSearchResultsAsync(cleanTitle, ct);
                top = RankCandidates(fallback, cleanTitle, cleanArtist, sourceApp, durSec);
            }

            if (ct.IsCancellationRequested || trackKey != _activeTrackKey) return;

            BitmapSource? bitmap = null;
            foreach (var cand in top)
            {
                bitmap = await DownloadBestWidescreenThumbnailAsync(cand.VideoId, ct);
                if (bitmap != null) break;
            }

            if (ct.IsCancellationRequested || trackKey != _activeTrackKey) return;

            StoreInCache(trackKey, bitmap);
            if (bitmap != null)
                ThumbnailReady?.Invoke(trackKey, bitmap);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Debug.WriteLine($"[YouTubeThumb] Lookup error: {ex.Message}");
        }
    }

    private async Task<BitmapSource?> DownloadBestWidescreenThumbnailAsync(string videoId, CancellationToken ct)
    {
        // Try true 16:9 HD first (maxresdefault = 1280x720, zero black bars),
        // then sddefault (640x480) & hqdefault (480x360) with automatic 16:9 center crop to strip black bars!
        (string Url, bool Crop4By3)[] urls =
        {
            ($"https://i.ytimg.com/vi/{videoId}/maxresdefault.jpg", false),
            ($"https://i.ytimg.com/vi/{videoId}/sddefault.jpg", true),
            ($"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg", true)
        };

        foreach (var (url, crop4By3) in urls)
        {
            try
            {
                using var resp = await _http.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) continue;

                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                // YouTube's missing-thumbnail placeholder is a tiny ~1 KB gray 120x90 image
                if (bytes.Length < 4096) continue;

                using var ms = new MemoryStream(bytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 560;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();

                if (bmp.PixelWidth < 200 || bmp.PixelHeight < 110) continue;

                // Strip top & bottom 12.5% black letterbox bars from 4:3 sddefault/hqdefault thumbnails -> crisp 16:9!
                if (crop4By3 && bmp.PixelHeight > 0 && (double)bmp.PixelWidth / bmp.PixelHeight < 1.55)
                {
                    int targetH = (int)Math.Round(bmp.PixelWidth * 9.0 / 16.0);
                    int cropY = Math.Max(0, (bmp.PixelHeight - targetH) / 2);
                    int cropH = Math.Min(targetH, bmp.PixelHeight - cropY);
                    if (cropH > 60)
                    {
                        var cropped = new CroppedBitmap(bmp, new Int32Rect(0, cropY, bmp.PixelWidth, cropH));
                        cropped.Freeze();
                        return cropped;
                    }
                }

                return bmp;
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        return null;
    }

    private void StoreInCache(string key, BitmapSource? bmp)
    {
        lock (_cacheLock)
        {
            if (_thumbCache.ContainsKey(key))
            {
                _thumbCache[key] = bmp;
                return;
            }
            if (_thumbCache.Count >= MaxThumbCache && _lruOrder.First != null)
            {
                string oldest = _lruOrder.First.Value;
                _lruOrder.RemoveFirst();
                _thumbCache.Remove(oldest);
            }
            _thumbCache[key] = bmp;
            _lruOrder.AddLast(key);
        }
    }

    private async Task<List<(string Id, string Title, string Channel, int Duration)>> FetchYouTubeSearchResultsAsync(string query, CancellationToken ct)
    {
        var parsed = new List<(string Id, string Title, string Channel, int Duration)>();
        string url = $"https://www.youtube.com/results?search_query={Uri.EscapeDataString(query)}";
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return parsed;

        string html = await resp.Content.ReadAsStringAsync(ct);
        var match = InitialDataRegex.Match(html);
        if (!match.Success) return parsed;

        using var doc = JsonDocument.Parse(match.Groups[1].Value);
        ExtractVideoRenderers(doc.RootElement, parsed);
        return parsed;
    }

    private static List<VideoCandidate> RankCandidates(
        List<(string Id, string Title, string Channel, int Duration)> parsed,
        string cleanTitle,
        string cleanArtist,
        string sourceApp,
        int durSec)
    {
        if (parsed.Count == 0) return new();

        bool isBrowserSource = IsBrowserApp(sourceApp);
        int maxDurationDiff = isBrowserSource ? 12 : 20;
        var titleTokens = Tokenize(cleanTitle);
        var artistTokens = Tokenize(cleanArtist);

        var ranked = new List<VideoCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in parsed)
        {
            if (!seen.Add(item.Id)) continue;
            if (item.Duration < 15 || item.Duration > 7200) continue;

            int score = 0;

            if (durSec >= 15)
            {
                int diff = Math.Abs(item.Duration - durSec);
                if (diff <= 3) score += 120;
                else if (diff <= 6) score += 85;
                else if (diff <= maxDurationDiff) score += 35;
                else continue;
            }

            string itemTitleLow = item.Title.ToLowerInvariant();
            string itemChanLow = item.Channel.ToLowerInvariant();

            int titleHits = titleTokens.Count(t => itemTitleLow.Contains(t, StringComparison.OrdinalIgnoreCase));
            int artistHits = artistTokens.Count(t => itemTitleLow.Contains(t, StringComparison.OrdinalIgnoreCase)
                                                     || itemChanLow.Contains(t, StringComparison.OrdinalIgnoreCase));

            if (titleTokens.Length > 0 && titleHits == 0) continue;

            double titleRatio = titleTokens.Length > 0 ? (double)titleHits / titleTokens.Length : 0;
            score += (int)(titleRatio * 60) + Math.Min(3, artistHits) * 12;

            if (itemTitleLow.Contains("official") || itemTitleLow.Contains("mv") || itemTitleLow.Contains("music video"))
                score += 10;
            if (itemChanLow.EndsWith("- topic"))
                score -= 6;

            ranked.Add(new VideoCandidate(item.Id, item.Title, item.Channel, item.Duration, score));
        }

        return ranked.OrderByDescending(c => c.Score).Take(2).ToList();
    }

    private static void ExtractVideoRenderers(JsonElement el, List<(string Id, string Title, string Channel, int Duration)> output)
    {
        if (output.Count >= 16) return;

        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("videoRenderer", out var vr) && vr.ValueKind == JsonValueKind.Object)
            {
                string? vid = vr.TryGetProperty("videoId", out var vidP) ? vidP.GetString() : null;
                string lengthText = vr.TryGetProperty("lengthText", out var lt) && lt.TryGetProperty("simpleText", out var st)
                    ? st.GetString() ?? ""
                    : "";

                if (!string.IsNullOrEmpty(vid) && TryParseDurationText(lengthText, out int durSec))
                {
                    string title = ExtractRunsText(vr, "title");
                    string channel = ExtractRunsText(vr, "ownerText");
                    if (!string.IsNullOrWhiteSpace(title))
                        output.Add((vid, title, channel, durSec));
                }
                return;
            }

            foreach (var prop in el.EnumerateObject())
                ExtractVideoRenderers(prop.Value, output);
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
                ExtractVideoRenderers(item, output);
        }
    }

    private static string ExtractRunsText(JsonElement parent, string propName)
    {
        if (!parent.TryGetProperty(propName, out var node)) return "";
        if (node.TryGetProperty("simpleText", out var simple) && simple.ValueKind == JsonValueKind.String)
            return simple.GetString() ?? "";
        if (node.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var r in runs.EnumerateArray())
            {
                if (r.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    sb.Append(t.GetString());
            }
            return sb.ToString();
        }
        return "";
    }

    private static bool TryParseDurationText(string text, out int totalSeconds)
    {
        totalSeconds = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split(':');
        if (parts.Length == 2 && int.TryParse(parts[0], out int m) && int.TryParse(parts[1], out int s))
        {
            totalSeconds = m * 60 + s;
            return totalSeconds > 0;
        }
        if (parts.Length == 3 && int.TryParse(parts[0], out int h) && int.TryParse(parts[1], out int m3) && int.TryParse(parts[2], out int s3))
        {
            totalSeconds = h * 3600 + m3 * 60 + s3;
            return totalSeconds > 0;
        }
        return false;
    }

    private static string CleanArtistForSearch(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return raw.Replace("- Topic", "", StringComparison.OrdinalIgnoreCase)
                  .Replace("VEVO", "", StringComparison.OrdinalIgnoreCase)
                  .Trim(' ', '-', '|');
    }

    private static string[] Tokenize(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return Array.Empty<string>();
        return NonWordRegex.Split(s.ToLowerInvariant())
            .Where(t => t.Length >= 2)
            .Distinct()
            .Take(8)
            .ToArray();
    }

    private static bool IsBrowserApp(string sourceApp)
    {
        string low = (sourceApp ?? "").ToLowerInvariant();
        return low.Contains("chrome") || low.Contains("edge") || low.Contains("firefox")
               || low.Contains("brave") || low.Contains("opera") || low.Contains("cốc cốc");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts?.Cancel();
        _cts?.Dispose();
        _http.Dispose();
    }
}
