using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WindowsDynamicIsland.Services;

public sealed record LyricLine(TimeSpan Time, string Text);

public sealed class LyricsResult
{
    public bool HasSynced { get; init; }
    public List<LyricLine> SyncedLines { get; init; } = new();
    public string PlainFirstLine { get; init; } = "";

    public string GetLineAt(TimeSpan position)
    {
        if (SyncedLines.Count == 0) return PlainFirstLine;
        string current = "";
        for (int i = 0; i < SyncedLines.Count; i++)
        {
            if (SyncedLines[i].Time <= position + TimeSpan.FromMilliseconds(220))
                current = SyncedLines[i].Text;
            else
                break;
        }
        return current;
    }
}

/// <summary>
/// Fetches real-time synced LRC lyrics from free keyless LRCLIB API with smart YouTube/Spotify title cleanup.
/// </summary>
public sealed class LyricsService : IDisposable
{
    private static readonly Regex LrcTagRegex = new(@"\[(\d{1,2}):(\d{2})(?:\.(\d{1,3}))?\]", RegexOptions.Compiled);
    private static readonly Regex NoiseBracketRegex = new(@"[\(\[\{【「].*?(official|mv|video|audio|lyric|remix|tiktok|hd|4k|prod\.|ft\.|feat\.|live|ver\.|version).*?[\)\]\}】」]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TrailingJunkRegex = new(@"\s*[-|•/]\s*(nhạc\s+remix|tiktok|official|lyrics?|mv|hd|4k|audio).*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly HttpClient _http;
    private readonly Dictionary<string, LyricsResult?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _inflightCts;

    public LyricsService()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsDynamicIsland/3.0 (https://github.com/ThanhTu149/windows-dynamic-island)");
    }

    public async Task<LyricsResult?> FetchLyricsAsync(string rawTitle, string rawArtist)
    {
        string cleanTitle = CleanTitle(rawTitle);
        string cleanArtist = CleanArtist(rawArtist);
        if (string.IsNullOrWhiteSpace(cleanTitle) || cleanTitle.Length < 2)
            return null;

        string key = $"{cleanTitle}|{cleanArtist}";
        if (_cache.TryGetValue(key, out var cached))
            return cached;

        _inflightCts?.Cancel();
        _inflightCts?.Dispose();
        _inflightCts = new CancellationTokenSource();
        var ct = _inflightCts.Token;

        try
        {
            // Try title + artist first (unless artist looks like a generic YouTube channel)
            LyricsResult? result = null;
            if (!string.IsNullOrWhiteSpace(cleanArtist) && !LooksLikeGenericChannel(cleanArtist))
            {
                result = await QueryLrclibAsync($"{cleanTitle} {cleanArtist}", ct);
            }

            // Fallback: search by clean song title alone (works great for YouTube remixes/covers)
            result ??= await QueryLrclibAsync(cleanTitle, ct);

            if (!ct.IsCancellationRequested)
            {
                if (_cache.Count > 40) _cache.Clear();
                _cache[key] = result;
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Lyrics] Fetch error: {ex.Message}");
            return null;
        }
    }

    private async Task<LyricsResult?> QueryLrclibAsync(string query, CancellationToken ct)
    {
        string url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(query)}";
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        string? fallbackPlain = null;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("syncedLyrics", out var syncedProp) && syncedProp.ValueKind == JsonValueKind.String)
            {
                string? lrc = syncedProp.GetString();
                if (!string.IsNullOrWhiteSpace(lrc))
                {
                    var parsed = ParseLrc(lrc);
                    if (parsed.Count >= 3)
                    {
                        return new LyricsResult { HasSynced = true, SyncedLines = parsed };
                    }
                }
            }

            if (fallbackPlain == null && item.TryGetProperty("plainLyrics", out var plainProp) && plainProp.ValueKind == JsonValueKind.String)
            {
                var plain = plainProp.GetString();
                if (!string.IsNullOrWhiteSpace(plain))
                {
                    fallbackPlain = plain.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => s.Trim())
                        .FirstOrDefault(s => s.Length > 4);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(fallbackPlain))
        {
            return new LyricsResult { HasSynced = false, PlainFirstLine = fallbackPlain };
        }
        return null;
    }

    private static List<LyricLine> ParseLrc(string lrc)
    {
        var lines = new List<LyricLine>();
        foreach (var rawLine in lrc.Split('\n'))
        {
            var matches = LrcTagRegex.Matches(rawLine);
            if (matches.Count == 0) continue;

            string text = LrcTagRegex.Replace(rawLine, "").Trim();
            if (string.IsNullOrWhiteSpace(text)) continue;

            foreach (Match m in matches)
            {
                int min = int.Parse(m.Groups[1].Value);
                int sec = int.Parse(m.Groups[2].Value);
                int ms = 0;
                if (m.Groups[3].Success)
                {
                    string frac = m.Groups[3].Value.PadRight(3, '0')[..3];
                    ms = int.Parse(frac);
                }
                lines.Add(new LyricLine(new TimeSpan(0, 0, min, sec, ms), text));
            }
        }
        lines.Sort((a, b) => a.Time.CompareTo(b.Time));
        return lines;
    }

    private static string CleanTitle(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        s = NoiseBracketRegex.Replace(s, " ");
        s = TrailingJunkRegex.Replace(s, "");
        // Remove decorative ellipses & extra pipes
        if (s.Contains("…"))
        {
            var parts = s.Split('…', StringSplitOptions.RemoveEmptyEntries);
            s = parts.OrderByDescending(p => p.Trim().Length).FirstOrDefault()?.Trim() ?? s;
        }
        s = Regex.Replace(s, @"\s+", " ").Trim(' ', '-', '|', '•', '–');
        if (s.Length > 72) s = s[..72].Trim();
        return s;
    }

    private static string CleanArtist(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Replace("- Topic", "", StringComparison.OrdinalIgnoreCase)
                      .Replace("Official", "", StringComparison.OrdinalIgnoreCase)
                      .Replace("VEVO", "", StringComparison.OrdinalIgnoreCase)
                      .Trim(' ', '-', '|');
        return s;
    }

    private static bool LooksLikeGenericChannel(string artist)
    {
        string low = artist.ToLowerInvariant();
        return low.Contains("music") || low.Contains("remix") || low.Contains("tiktok")
               || low.Contains("channel") || low.Contains("media") || low.Contains("chrome")
               || low.Contains("youtube") || low.Contains("lofi");
    }

    public void Dispose()
    {
        _inflightCts?.Cancel();
        _inflightCts?.Dispose();
        _http.Dispose();
    }
}
