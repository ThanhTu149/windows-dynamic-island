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
    public double MatchedDurationSeconds { get; init; }
    public string MatchedTitle { get; init; } = "";
    public string MatchedArtist { get; init; } = "";

    /// <summary>
    /// Returns the exact vocal line at the given playback position + user offset.
    /// Returns empty string during intros/instrumental breaks so stale text never hangs on screen.
    /// </summary>
    public string GetLineAt(TimeSpan position, double offsetSeconds = 0.0)
    {
        if (!HasSynced || SyncedLines.Count == 0) return "";

        var effective = position + TimeSpan.FromSeconds(offsetSeconds) + TimeSpan.FromMilliseconds(120);
        if (effective < SyncedLines[0].Time)
            return "";

        int activeIdx = -1;
        for (int i = 0; i < SyncedLines.Count; i++)
        {
            if (SyncedLines[i].Time <= effective)
                activeIdx = i;
            else
                break;
        }

        if (activeIdx < 0) return "";

        var active = SyncedLines[activeIdx];
        if (string.IsNullOrWhiteSpace(active.Text))
            return "";

        // Clear stale line during long instrumental interludes (>14s after line start while next line is still far)
        var elapsedSinceLine = effective - active.Time;
        if (elapsedSinceLine > TimeSpan.FromSeconds(14))
        {
            bool nextIsFarOrNone = activeIdx + 1 >= SyncedLines.Count
                                   || (SyncedLines[activeIdx + 1].Time - effective) > TimeSpan.FromSeconds(1.5);
            if (nextIsFarOrNone)
                return "";
        }

        return active.Text;
    }
}

/// <summary>
/// Fetches duration-verified, real-time synced LRC lyrics from LRCLIB.
/// Strictly rejects duration mismatches (>5s), un-synced plain lyrics, original-vs-remix mismatches,
/// and copy-pasted original ballad timestamps placed onto long remixes.
/// </summary>
public sealed class LyricsService : IDisposable
{
    private sealed record CandidateEntry(
        string TrackName,
        string ArtistName,
        double DurationSeconds,
        List<LyricLine> Lines,
        List<TimeSpan> NonEmptyTimes);

    private static readonly Regex LrcTagRegex = new(@"\[(\d{1,2}):(\d{2})(?:\.(\d{1,3}))?\]", RegexOptions.Compiled);
    private static readonly Regex CosmeticBracketRegex = new(
        @"[\(\[\{【「]\s*(official\s*(music\s*)?(video|mv|audio|lyric\s*video|visualizer)|m/?v|hd|4k|hq|audio|lyrics?|vietsub|engsub|full\s*hd|prod\.?[^\)\]\}]*)\s*[\)\]\}】」]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TrailingCosmeticRegex = new(
        @"\s*[\|•]\s*(official.*|m/?v.*|lyrics?.*|vietsub.*|nhạc\s+hot.*|hot\s+trend.*|tiktok.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex HashtagRegex = new(@"#\S+", RegexOptions.Compiled);
    private static readonly Regex AltVersionRegex = new(
        @"\b(remix|mix|mashup|speed\s*up|sped\s*up|slowed|reverb|nightcore|lofi|lo-fi|cover|live|acoustic|karaoke|instrumental|beat|8d|vinahouse|nonstop|medley|tiktok)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ParenVersionRegex = new(@"[\(\[\{]([^\)\]\}]*?(?:remix|mix|mashup|speed\s*up|sped\s*up|slowed|nightcore|cover|live|acoustic|lofi|ver\.?|version)[^\)\]\}]*)[\)\]\}]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NonWordRegex = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly Dictionary<string, LyricsResult?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _inflightCts;

    public LyricsService()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(7) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsDynamicIsland/3.2 (https://github.com/ThanhTu149/windows-dynamic-island)");
    }

    public async Task<LyricsResult?> FetchLyricsAsync(string rawTitle, string rawArtist, TimeSpan trackDuration)
    {
        string cleanTitle = CleanCosmeticTitle(rawTitle);
        string cleanArtist = CleanArtist(rawArtist);
        if (string.IsNullOrWhiteSpace(cleanTitle) || cleanTitle.Length < 2)
            return null;

        int durSec = (int)Math.Round(trackDuration.TotalSeconds);
        string key = $"{cleanTitle}|{cleanArtist}|{durSec / 2}";
        if (_cache.TryGetValue(key, out var cached))
            return cached;

        _inflightCts?.Cancel();
        _inflightCts?.Dispose();
        _inflightCts = new CancellationTokenSource();
        var ct = _inflightCts.Token;

        try
        {
            bool isAltVersion = IsAlternateVersion(rawTitle) || IsAlternateVersion(rawArtist);
            string[] remixerTokens = ExtractRemixerTokens(rawTitle);
            bool hasRealArtist = !string.IsNullOrWhiteSpace(cleanArtist) && !LooksLikeGenericChannel(cleanArtist);

            LyricsResult? best = null;

            // 1. For standard studio tracks, try LRCLIB's exact duration-aware /api/get endpoint first
            if (!isAltVersion && hasRealArtist && durSec >= 15)
            {
                var exactCand = await QueryLrclibExactAsync(cleanTitle, cleanArtist, durSec, ct);
                if (exactCand != null)
                {
                    best = SelectBestCandidate(
                        new List<CandidateEntry> { exactCand },
                        cleanTitle, cleanArtist, trackDuration, isAltVersion, remixerTokens);
                }
            }

            // 2. Search LRCLIB preserving version/remix qualifiers (never stripping remix names!)
            if (best == null)
            {
                var allCandidates = new List<CandidateEntry>();

                if (hasRealArtist)
                {
                    allCandidates.AddRange(await QueryLrclibSearchAsync($"{cleanTitle} {cleanArtist}", ct));
                }

                // Also search base query when artist is a YouTube uploader or no match yet
                if (allCandidates.Count == 0 || !hasRealArtist)
                {
                    allCandidates.AddRange(await QueryLrclibSearchAsync(cleanTitle, ct));
                }

                // If track is a remix, ALSO fetch base song search silently just to detect copy-pasted original timestamps!
                List<CandidateEntry>? referenceOriginals = null;
                if (isAltVersion && allCandidates.Count > 0)
                {
                    string strippedBase = ParenVersionRegex.Replace(cleanTitle, " ").Trim();
                    if (!string.Equals(strippedBase, cleanTitle, StringComparison.OrdinalIgnoreCase) && strippedBase.Length >= 3)
                    {
                        string refQuery = hasRealArtist ? $"{strippedBase} {cleanArtist}" : strippedBase;
                        referenceOriginals = await QueryLrclibSearchAsync(refQuery, ct);
                    }
                }

                best = SelectBestCandidate(
                    allCandidates,
                    cleanTitle, cleanArtist, trackDuration, isAltVersion, remixerTokens, referenceOriginals);
            }

            if (!ct.IsCancellationRequested)
            {
                if (_cache.Count > 45) _cache.Clear();
                _cache[key] = best;
            }
            return best;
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

    private async Task<CandidateEntry?> QueryLrclibExactAsync(string title, string artist, int durationSec, CancellationToken ct)
    {
        string url = $"https://lrclib.net/api/get?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}&duration={durationSec}";
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return doc.RootElement.ValueKind == JsonValueKind.Object
            ? ParseCandidate(doc.RootElement)
            : null;
    }

    private async Task<List<CandidateEntry>> QueryLrclibSearchAsync(string query, CancellationToken ct)
    {
        var list = new List<CandidateEntry>();
        string url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(query)}";
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return list;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var cand = ParseCandidate(item);
            if (cand != null) list.Add(cand);
        }
        return list;
    }

    private static CandidateEntry? ParseCandidate(JsonElement item)
    {
        if (!item.TryGetProperty("syncedLyrics", out var syncedProp) || syncedProp.ValueKind != JsonValueKind.String)
            return null;

        string? lrc = syncedProp.GetString();
        if (string.IsNullOrWhiteSpace(lrc)) return null;

        var lines = ParseLrc(lrc);
        var nonEmptyTimes = lines.Where(l => !string.IsNullOrWhiteSpace(l.Text)).Select(l => l.Time).ToList();
        if (nonEmptyTimes.Count < 4) return null;

        string track = item.TryGetProperty("trackName", out var tn) && tn.ValueKind == JsonValueKind.String ? tn.GetString() ?? "" : "";
        string artist = item.TryGetProperty("artistName", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() ?? "" : "";
        double dur = item.TryGetProperty("duration", out var dp) && dp.ValueKind == JsonValueKind.Number ? dp.GetDouble() : 0;

        return new CandidateEntry(track, artist, dur, lines, nonEmptyTimes);
    }

    private static LyricsResult? SelectBestCandidate(
        List<CandidateEntry> candidates,
        string cleanTitle,
        string cleanArtist,
        TimeSpan trackDuration,
        bool isAltVersion,
        string[] remixerTokens,
        List<CandidateEntry>? referenceOriginals = null)
    {
        if (candidates.Count == 0) return null;

        double targetDur = trackDuration.TotalSeconds;
        bool hasTargetDur = targetDur >= 15.0;
        var titleTokens = Tokenize(cleanTitle);
        var artistTokens = Tokenize(cleanArtist);

        // Combine all candidates + external reference originals to catch copy-pasted ballad LRCs on remixes
        var allForComparison = new List<CandidateEntry>(candidates);
        if (referenceOriginals != null) allForComparison.AddRange(referenceOriginals);

        CandidateEntry? winner = null;
        double bestScore = double.NegativeInfinity;

        foreach (var cand in candidates)
        {
            // 1. STRICT DURATION GATE: reject anything differing by more than 5.0 seconds!
            double durDiff = 0;
            if (hasTargetDur)
            {
                if (cand.DurationSeconds <= 10) continue;
                durDiff = Math.Abs(cand.DurationSeconds - targetDur);
                if (durDiff > 5.0) continue;
            }

            // 2. VERSION / REMIX CONSISTENCY GATE
            bool candIsAlt = IsAlternateVersion(cand.TrackName) || IsAlternateVersion(cand.ArtistName);
            if (isAltVersion)
            {
                if (!candIsAlt) continue;
                if (remixerTokens.Length > 0)
                {
                    string combined = $"{cand.TrackName} {cand.ArtistName}".ToLowerInvariant();
                    bool hitsRemixer = remixerTokens.Any(rt => combined.Contains(rt, StringComparison.OrdinalIgnoreCase));
                    if (!hitsRemixer) continue;
                }
            }
            else if (candIsAlt)
            {
                // Normal studio track should never load a remix/nightcore/karaoke LRC
                continue;
            }

            // 3. TITLE SIMILARITY GATE
            string candTitleLow = cand.TrackName.ToLowerInvariant();
            string candArtistLow = cand.ArtistName.ToLowerInvariant();
            int titleHits = titleTokens.Count(t => candTitleLow.Contains(t, StringComparison.OrdinalIgnoreCase));
            double titleRatio = titleTokens.Length > 0 ? (double)titleHits / titleTokens.Length : 0;
            if (titleTokens.Length >= 2 && titleRatio < 0.45) continue;

            // 4. ANTI-COPY-PASTE GUARD FOR REMIXES / LONG TRACKS
            if (isAltVersion && hasTargetDur)
            {
                double lastVocalSec = cand.NonEmptyTimes[^1].TotalSeconds;

                // Reject remixes whose LRC stops >75s early AND covers <74% of track (copied ballad timestamps!)
                if (targetDur >= 180 && lastVocalSec < targetDur * 0.74 && (targetDur - lastVocalSec) > 75.0)
                    continue;

                // Reject if first 3 timestamps are virtually identical (<=0.7s) to a different-length original song!
                if (LooksCopiedFromDifferentDurationOriginal(cand, targetDur, allForComparison))
                    continue;
            }

            // 5. SCORE VALIDATED CANDIDATES (closest duration + best artist & title match)
            int artistHits = artistTokens.Count(t => candArtistLow.Contains(t, StringComparison.OrdinalIgnoreCase)
                                                     || candTitleLow.Contains(t, StringComparison.OrdinalIgnoreCase));
            double score = 100.0 - durDiff * 14.0 + titleRatio * 40.0 + Math.Min(3, artistHits) * 12.0;

            if (score > bestScore)
            {
                bestScore = score;
                winner = cand;
            }
        }

        if (winner == null) return null;

        return new LyricsResult
        {
            HasSynced = true,
            SyncedLines = winner.Lines,
            MatchedDurationSeconds = winner.DurationSeconds,
            MatchedTitle = winner.TrackName,
            MatchedArtist = winner.ArtistName
        };
    }

    private static bool LooksCopiedFromDifferentDurationOriginal(
        CandidateEntry remixCand,
        double targetDur,
        List<CandidateEntry> pool)
    {
        if (remixCand.NonEmptyTimes.Count < 3) return false;

        foreach (var other in pool)
        {
            if (other.NonEmptyTimes.Count < 3) continue;
            if (Math.Abs(other.DurationSeconds - targetDur) < 20.0) continue;

            double d0 = Math.Abs((remixCand.NonEmptyTimes[0] - other.NonEmptyTimes[0]).TotalSeconds);
            double d1 = Math.Abs((remixCand.NonEmptyTimes[1] - other.NonEmptyTimes[1]).TotalSeconds);
            double d2 = Math.Abs((remixCand.NonEmptyTimes[2] - other.NonEmptyTimes[2]).TotalSeconds);
            if (d0 <= 0.75 && d1 <= 0.75 && d2 <= 0.75)
            {
                Debug.WriteLine($"[Lyrics] Rejected copied original timestamps on remix '{remixCand.TrackName}' (matched {other.DurationSeconds:F0}s original)");
                return true;
            }
        }
        return false;
    }

    private static List<LyricLine> ParseLrc(string lrc)
    {
        var lines = new List<LyricLine>();
        foreach (var rawLine in lrc.Split('\n'))
        {
            var matches = LrcTagRegex.Matches(rawLine);
            if (matches.Count == 0) continue;

            // Keep empty timestamp lines too — they mark instrumental breaks so old lyrics clear cleanly!
            string text = LrcTagRegex.Replace(rawLine, "").Trim();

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

    private static bool IsAlternateVersion(string text)
    {
        return !string.IsNullOrWhiteSpace(text) && AltVersionRegex.IsMatch(text);
    }

    private static string[] ExtractRemixerTokens(string rawTitle)
    {
        var m = ParenVersionRegex.Match(rawTitle ?? "");
        if (!m.Success) return Array.Empty<string>();

        var stopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "remix", "mix", "mashup", "speed", "sped", "up", "slowed", "reverb",
            "nightcore", "lofi", "cover", "live", "acoustic", "ver", "version",
            "official", "audio", "video", "mv", "tiktok", "hot", "trend", "nhạc", "full"
        };

        return Tokenize(m.Groups[1].Value)
            .Where(t => t.Length >= 3 && !stopWords.Contains(t))
            .ToArray();
    }

    private static string CleanCosmeticTitle(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        s = HashtagRegex.Replace(s, " ");
        s = CosmeticBracketRegex.Replace(s, " ");
        s = TrailingCosmeticRegex.Replace(s, "");
        if (s.Contains('…'))
        {
            var parts = s.Split('…', StringSplitOptions.RemoveEmptyEntries);
            s = parts.OrderByDescending(p => p.Trim().Length).FirstOrDefault()?.Trim() ?? s;
        }
        s = Regex.Replace(s, @"\s+", " ").Trim(' ', '-', '|', '•', '–');
        if (s.Length > 84) s = s[..84].Trim();
        return s;
    }

    private static string CleanArtist(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return raw.Replace("- Topic", "", StringComparison.OrdinalIgnoreCase)
                  .Replace("Official", "", StringComparison.OrdinalIgnoreCase)
                  .Replace("VEVO", "", StringComparison.OrdinalIgnoreCase)
                  .Trim(' ', '-', '|');
    }

    private static bool LooksLikeGenericChannel(string artist)
    {
        string low = artist.ToLowerInvariant();
        return low.Contains("music") || low.Contains("remix") || low.Contains("tiktok")
               || low.Contains("channel") || low.Contains("media") || low.Contains("chrome")
               || low.Contains("youtube") || low.Contains("lofi") || low.Contains("nhạc");
    }

    private static string[] Tokenize(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return Array.Empty<string>();
        return NonWordRegex.Split(s.ToLowerInvariant())
            .Where(t => t.Length >= 2)
            .Distinct()
            .ToArray();
    }

    public void Dispose()
    {
        _inflightCts?.Cancel();
        _inflightCts?.Dispose();
        _http.Dispose();
    }
}
