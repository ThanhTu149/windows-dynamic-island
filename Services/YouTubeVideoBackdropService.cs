using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace WindowsDynamicIsland.Services;

/// <summary>
/// Plays the actual YouTube video (pure video stream, zero browser UI / search bar / watermark)
/// inside a lazily initialized, offscreen muted WebView2 IFrame Player host and streams
/// lightweight JPEG frames via CDP directly into a frozen WPF BitmapImage on a background thread.
/// Works even when Chrome/Edge is minimized, on another tab, or when playing from Spotify.
/// </summary>
public sealed class YouTubeVideoBackdropService : IDisposable
{
    private sealed record VideoCandidate(string VideoId, string Title, string Channel, int DurationSeconds, int Score);

    private static readonly Regex InitialDataRegex = new(@"var\s+ytInitialData\s*=\s*(\{.*?\});\s*</script>", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex HashtagRegex = new(@"#\S+", RegexOptions.Compiled);
    private static readonly Regex NonWordRegex = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly Dictionary<string, List<VideoCandidate>> _searchCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _initLock = new(1, 1);

    private Window? _hostWindow;
    private WebView2? _webView;
    private bool _webViewReady;
    private bool _playerApiReady;
    private bool _webViewUnavailable;
    private bool _screencastActive;

    private CancellationTokenSource? _loadCts;
    private string _activeTrackKey = "";
    private List<VideoCandidate> _currentCandidates = new();
    private int _currentCandidateIdx;
    private string _loadedVideoId = "";
    private double _expectedDurationSec;
    private double _lastKnownPlayerTime;
    private double _lastKnownPlayerDuration;
    private DateTime _lastPlayerTelemetryUtc = DateTime.MinValue;
    private DateTime _playStateStartedUtc = DateTime.MinValue;
    private DateTime _lastSeekCommandUtc = DateTime.MinValue;
    private DateTime _lastPausedOrIdleUtc = DateTime.MinValue;
    private int _playerState = -1; // YT: -1 unstarted, 0 ended, 1 playing, 2 paused, 3 buffering, 5 cued
    private bool _wantPlaying;
    private bool _wantScreencast;
    private bool _acceptFrames;
    private int _decodingFrame; // Interlocked 0/1 to drop frames cleanly under load
    private double _lastDesiredRate = 1.0;
    private bool _videoReadyToShow;
    private bool _disposed;

    public event Action<BitmapImage>? FrameReady;
    public event Action<bool>? VideoReadyStateChanged;

    public bool IsVideoReadyToShow => _videoReadyToShow;

    public YouTubeVideoBackdropService()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(7) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("vi-VN,vi;q=0.9,en-US;q=0.8,en;q=0.7");
    }

    /// <summary>
    /// Called whenever track metadata changes (or LiveVideoBackdrop is enabled).
    /// Resolves the exact matching YouTube videoId by title + artist + duration and starts loading it.
    /// </summary>
    public void RequestTrack(string title, string artist, string sourceApp, TimeSpan duration, TimeSpan currentPosition, bool isPlaying)
    {
        if (_disposed || _webViewUnavailable) return;

        string cleanTitle = (title ?? "").Trim();
        string cleanArtist = (artist ?? "").Trim();
        if (cleanTitle.Length < 2)
        {
            StopAndHide(unloadVideo: true);
            return;
        }

        int durBucket = (int)Math.Round(duration.TotalSeconds / 3.0) * 3;
        string trackKey = $"{cleanTitle}|{cleanArtist}|{durBucket}";
        if (trackKey == _activeTrackKey)
            return;

        _activeTrackKey = trackKey;
        _expectedDurationSec = duration.TotalSeconds;
        _wantPlaying = isPlaying;
        _loadedVideoId = "";
        _currentCandidates = new();
        _currentCandidateIdx = 0;
        SetReadyToShow(false);
        _acceptFrames = false;

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        _ = LoadTrackPipelineAsync(trackKey, cleanTitle, cleanArtist, sourceApp, duration, currentPosition, ct);
    }

    /// <summary>
    /// Keeps the muted YouTube video synchronized with SMTC play/pause, playback position, and playback rate.
    /// Also pauses/hibernates screencast cleanly whenever paused or hidden so YouTube's pause UI never leaks.
    /// </summary>
    public void UpdateSync(bool isPlaying, TimeSpan livePosition, double playbackRate, bool streamFrames)
    {
        if (_disposed || _webViewUnavailable) return;
        _wantPlaying = isPlaying;
        _wantScreencast = isPlaying && streamFrames;

        if (!_webViewReady || !_playerApiReady || string.IsNullOrEmpty(_loadedVideoId))
            return;

        if (!_wantPlaying)
        {
            if (_acceptFrames || _videoReadyToShow || _screencastActive)
            {
                _acceptFrames = false;
                SetReadyToShow(false);
                _lastPausedOrIdleUtc = DateTime.UtcNow;
                _ = PauseAndStopScreencastAsync();
            }
            else if (_lastPausedOrIdleUtc != DateTime.MinValue
                     && (DateTime.UtcNow - _lastPausedOrIdleUtc).TotalSeconds > 45
                     && _playerState != -1)
            {
                // Release Chromium video decoder memory after 45s idle
                _lastPausedOrIdleUtc = DateTime.MinValue;
                _ = ExecuteJsQuietAsync("if(window.islandCtrl) window.islandCtrl.stop();");
            }
            return;
        }

        _lastPausedOrIdleUtc = DateTime.MinValue;
        double targetSec = Math.Max(0, livePosition.TotalSeconds);
        double clampedRate = Math.Clamp(playbackRate <= 0 ? 1.0 : playbackRate, 0.5, 2.0);

        // Resume if paused/stopped/cued
        if (_playerState is 2 or 5 or -1 or 0)
        {
            if ((DateTime.UtcNow - _lastSeekCommandUtc).TotalSeconds > 1.5)
            {
                _lastSeekCommandUtc = DateTime.UtcNow;
                _playStateStartedUtc = DateTime.MinValue;
                SetReadyToShow(false);
                _ = ResumeAtPositionAsync(targetSec, clampedRate);
            }
            return;
        }

        // Only stream CDP JPEG frames while card is actually Expanded (0% frame decode CPU when collapsed!)
        if (_screencastActive != _wantScreencast)
            _ = EnsureScreencastStateAsync(_wantScreencast);

        if (!_wantScreencast)
        {
            _acceptFrames = false;
            SetReadyToShow(false);
        }

        // Sync playback rate if user changed YouTube speed (e.g. 1.25x, 1.5x)
        if (Math.Abs(clampedRate - _lastDesiredRate) > 0.08)
        {
            _lastDesiredRate = clampedRate;
            _ = ExecuteJsQuietAsync($"if(window.islandCtrl) window.islandCtrl.setRate({clampedRate.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)});");
        }

        // Drift correction if user scrubbed the seek bar (> 2.2s drift, debounced every 3.5s)
        if (_playerState == 1 && _lastPlayerTelemetryUtc != DateTime.MinValue)
        {
            double estimatedPlayerSec = _lastKnownPlayerTime + (DateTime.UtcNow - _lastPlayerTelemetryUtc).TotalSeconds * clampedRate;
            double drift = Math.Abs(estimatedPlayerSec - targetSec);
            if (drift > 2.2 && (DateTime.UtcNow - _lastSeekCommandUtc).TotalSeconds > 3.5)
            {
                _lastSeekCommandUtc = DateTime.UtcNow;
                _lastKnownPlayerTime = targetSec;
                _lastPlayerTelemetryUtc = DateTime.UtcNow;
                _ = ExecuteJsQuietAsync($"if(window.islandCtrl) window.islandCtrl.seek({targetSec.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)});");
            }
        }

        // Wait ~2.7s after STATE:1 starts so YouTube's startup title/pause overlay fades out completely,
        // and verify player duration matches expected song duration (so pre-roll ads never show!)
        if (_wantScreencast && _playerState == 1 && _playStateStartedUtc != DateTime.MinValue)
        {
            bool durationLooksValid = _expectedDurationSec <= 10
                                      || _lastKnownPlayerDuration <= 5
                                      || Math.Abs(_lastKnownPlayerDuration - _expectedDurationSec) <= 30;
            bool overlayFaded = (DateTime.UtcNow - _playStateStartedUtc).TotalSeconds >= 2.7;
            _acceptFrames = durationLooksValid && overlayFaded;
            if (!durationLooksValid && _videoReadyToShow)
                SetReadyToShow(false);
        }
    }

    public void StopAndHide(bool unloadVideo = false)
    {
        _wantPlaying = false;
        _acceptFrames = false;
        SetReadyToShow(false);

        if (unloadVideo)
        {
            _activeTrackKey = "";
            _loadedVideoId = "";
            _loadCts?.Cancel();
        }

        if (_webViewReady)
        {
            _ = PauseAndStopScreencastAsync(unloadVideo);
        }
    }

    private async Task LoadTrackPipelineAsync(
        string trackKey,
        string title,
        string artist,
        string sourceApp,
        TimeSpan duration,
        TimeSpan currentPosition,
        CancellationToken ct)
    {
        try
        {
            // 1. Search YouTube & find best duration-matched video candidates (pure HTTP, ~0.6-1.1s)
            var candidates = await SearchYouTubeVideosAsync(title, artist, sourceApp, duration, ct);
            if (ct.IsCancellationRequested || trackKey != _activeTrackKey || candidates.Count == 0)
                return;

            _currentCandidates = candidates;
            _currentCandidateIdx = 0;

            // 2. Lazily initialize offscreen WebView2 host on UI thread
            bool ready = await EnsureWebViewInitializedAsync(ct);
            if (!ready || ct.IsCancellationRequested || trackKey != _activeTrackKey)
                return;

            // 3. Load candidate #0 at current SMTC position
            await LoadCandidateAtIndexAsync(0, currentPosition.TotalSeconds, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Debug.WriteLine($"[YouTubeBackdrop] Pipeline error: {ex.Message}");
        }
    }

    private async Task LoadCandidateAtIndexAsync(int index, double startSeconds, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || index < 0 || index >= _currentCandidates.Count)
            return;

        _currentCandidateIdx = index;
        var cand = _currentCandidates[index];
        _loadedVideoId = cand.VideoId;
        _playerState = -1;
        _playStateStartedUtc = DateTime.MinValue;
        _lastKnownPlayerDuration = cand.DurationSeconds;
        _lastKnownPlayerTime = Math.Max(0, startSeconds);
        _lastPlayerTelemetryUtc = DateTime.UtcNow;
        _lastSeekCommandUtc = DateTime.UtcNow;
        _acceptFrames = false;
        SetReadyToShow(false);

        // Wait up to 6s for YT IFrame API to fire READY on first cold boot
        for (int i = 0; i < 60 && !_playerApiReady && !ct.IsCancellationRequested; i++)
            await Task.Delay(100, ct);

        if (!_playerApiReady || ct.IsCancellationRequested) return;

        string secStr = Math.Max(0, startSeconds).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        string safeId = Regex.Replace(cand.VideoId, @"[^a-zA-Z0-9_\-]", "");
        await ExecuteJsQuietAsync($"if(window.islandCtrl) window.islandCtrl.load('{safeId}', {secStr}, {(_wantPlaying ? "true" : "false")});");

        if (_wantScreencast)
            await EnsureScreencastStateAsync(true);
    }

    private async Task<bool> EnsureWebViewInitializedAsync(CancellationToken ct)
    {
        if (_webViewReady) return true;
        if (_webViewUnavailable || _disposed) return false;

        await _initLock.WaitAsync(ct);
        try
        {
            if (_webViewReady) return true;
            if (_webViewUnavailable || _disposed) return false;

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    string hostDir = Path.Combine(SettingsService.AppDataDir, "YouTubeHost");
                    string userDataDir = Path.Combine(SettingsService.AppDataDir, "WebView2Cache");
                    Directory.CreateDirectory(hostDir);
                    Directory.CreateDirectory(userDataDir);

                    string htmlPath = Path.Combine(hostDir, "player.html");
                    File.WriteAllText(htmlPath, BuildPlayerHtml());

                    var hostWin = new Window
                    {
                        Width = 1024,
                        Height = 576,
                        Left = SystemParameters.VirtualScreenLeft - 3200,
                        Top = SystemParameters.VirtualScreenTop,
                        ShowInTaskbar = false,
                        WindowStyle = WindowStyle.None,
                        ResizeMode = ResizeMode.NoResize,
                        ShowActivated = false,
                        Background = System.Windows.Media.Brushes.Black
                    };

                    var wv = new WebView2 { Width = 1024, Height = 576 };
                    hostWin.Content = wv;
                    hostWin.SourceInitialized += (_, _) => NativeWindowHelper.ConfigureHiddenHostStyle(hostWin);
                    hostWin.Show();

                    var opts = new CoreWebView2EnvironmentOptions(
                        "--autoplay-policy=no-user-gesture-required --mute-audio --disable-renderer-backgrounding --disable-backgrounding-occluded-windows --disable-features=CalculateNativeWinOcclusion,IntensiveWakeUpThrottling");
                    var env = await CoreWebView2Environment.CreateAsync(null, userDataDir, opts);
                    await wv.EnsureCoreWebView2Async(env);

                    wv.CoreWebView2.IsMuted = true;
                    wv.CoreWebView2.Settings.AreDevToolsEnabled = false;
                    wv.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                    wv.CoreWebView2.Settings.IsStatusBarEnabled = false;
                    wv.CoreWebView2.SetVirtualHostNameToFolderMapping(
                        "island.local", hostDir, CoreWebView2HostResourceAccessKind.Allow);

                    wv.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

                    var cdp = wv.CoreWebView2.GetDevToolsProtocolEventReceiver("Page.screencastFrame");
                    cdp.DevToolsProtocolEventReceived += OnScreencastFrameReceived;

                    _hostWindow = hostWin;
                    _webView = wv;
                    _webViewReady = true;

                    wv.CoreWebView2.Navigate("https://island.local/player.html");
                    tcs.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[YouTubeBackdrop] WebView2 init failed: {ex.Message}");
                    _webViewUnavailable = true;
                    tcs.TrySetResult(false);
                }
            });

            return await tcs.Task;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_disposed) return;
        try
        {
            string msg = e.TryGetWebMessageAsString();
            if (string.IsNullOrEmpty(msg)) return;

            if (msg == "API_READY")
            {
                _playerApiReady = true;
                return;
            }

            if (msg.StartsWith("TICK:", StringComparison.Ordinal))
            {
                // Format: TICK:<state>:<curTime>:<duration>
                var parts = msg.Split(':');
                if (parts.Length >= 4
                    && int.TryParse(parts[1], out int st)
                    && double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double cur)
                    && double.TryParse(parts[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double dur))
                {
                    HandlePlayerState(st, cur, dur);
                }
                return;
            }

            if (msg.StartsWith("ERR:", StringComparison.Ordinal))
            {
                // Embed blocked (101 / 150) or unplayable — seamlessly fall back to candidate #2/#3
                int nextIdx = _currentCandidateIdx + 1;
                if (nextIdx < _currentCandidates.Count && _loadCts != null && !_loadCts.IsCancellationRequested)
                {
                    double startPos = _lastKnownPlayerTime;
                    var ct = _loadCts.Token;
                    _ = LoadCandidateAtIndexAsync(nextIdx, startPos, ct);
                }
                else
                {
                    _acceptFrames = false;
                    SetReadyToShow(false);
                    _ = EnsureScreencastStateAsync(false);
                }
            }
        }
        catch { }
    }

    private void HandlePlayerState(int state, double curTime, double duration)
    {
        int prev = _playerState;
        _playerState = state;
        _lastKnownPlayerTime = curTime;
        if (duration > 5) _lastKnownPlayerDuration = duration;
        _lastPlayerTelemetryUtc = DateTime.UtcNow;

        if (state == 1)
        {
            if (prev != 1 || _playStateStartedUtc == DateTime.MinValue)
                _playStateStartedUtc = DateTime.UtcNow;
        }
        else if (state is 2 or 0 or -1)
        {
            _playStateStartedUtc = DateTime.MinValue;
            _acceptFrames = false;
            SetReadyToShow(false);
        }
    }

    private async void OnScreencastFrameReceived(object? sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs e)
    {
        if (_disposed || _webView?.CoreWebView2 == null) return;

        int sessionId = 0;
        string? b64 = null;
        try
        {
            using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
            sessionId = doc.RootElement.GetProperty("sessionId").GetInt32();
            if (_acceptFrames && _wantPlaying && _playerState == 1)
            {
                b64 = doc.RootElement.GetProperty("data").GetString();
            }
        }
        catch { return; }

        // Always ACK promptly so Chromium keeps pipeline flowing without backpressure
        try
        {
            await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync(
                "Page.screencastFrameAck", $"{{\"sessionId\":{sessionId}}}");
        }
        catch { return; }

        if (string.IsNullOrEmpty(b64)) return;

        // Drop frame cleanly if previous decode is still running (zero buildup, zero GC lag)
        if (Interlocked.CompareExchange(ref _decodingFrame, 1, 0) != 0) return;

        _ = Task.Run(() =>
        {
            try
            {
                byte[] jpg = Convert.FromBase64String(b64);
                // Guard against blank/black transition frames (~600B-1500B solid black JPEG)
                if (jpg.Length < 2200) return;

                using var ms = new MemoryStream(jpg);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();

                if (_acceptFrames && _wantPlaying && !_disposed)
                {
                    if (!_videoReadyToShow)
                        SetReadyToShow(true);
                    FrameReady?.Invoke(bmp);
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _decodingFrame, 0);
            }
        });
    }

    private void SetReadyToShow(bool ready)
    {
        if (_videoReadyToShow == ready) return;
        _videoReadyToShow = ready;
        VideoReadyStateChanged?.Invoke(ready);
    }

    private async Task PauseAndStopScreencastAsync(bool unload = false)
    {
        await EnsureScreencastStateAsync(false);
        string js = unload
            ? "if(window.islandCtrl) window.islandCtrl.stop();"
            : "if(window.islandCtrl) window.islandCtrl.pause();";
        await ExecuteJsQuietAsync(js);
    }

    private async Task ResumeAtPositionAsync(double sec, double rate)
    {
        string secStr = sec.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
        string rateStr = rate.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
        await ExecuteJsQuietAsync($"if(window.islandCtrl) window.islandCtrl.resumeAt({secStr}, {rateStr});");
        if (_wantScreencast)
            await EnsureScreencastStateAsync(true);
    }

    private async Task EnsureScreencastStateAsync(bool enable)
    {
        if (_disposed || !_webViewReady || _webView?.CoreWebView2 == null) return;
        if (_screencastActive == enable) return;
        _screencastActive = enable;

        try
        {
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                if (_disposed || _webView?.CoreWebView2 == null) return;
                if (enable)
                {
                    await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync(
                        "Page.startScreencast",
                        "{\"format\":\"jpeg\",\"quality\":92,\"maxWidth\":720,\"maxHeight\":405,\"everyNthFrame\":2}");
                }
                else
                {
                    await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Page.stopScreencast", "{}");
                }
            });
        }
        catch { }
    }

    private async Task ExecuteJsQuietAsync(string script)
    {
        if (_disposed || !_webViewReady || _webView?.CoreWebView2 == null) return;
        try
        {
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                if (_disposed || _webView?.CoreWebView2 == null) return;
                try { await _webView.CoreWebView2.ExecuteScriptAsync(script); } catch { }
            });
        }
        catch { }
    }

    // ==================== YOUTUBE SEARCH & EXACT DURATION MATCHER ====================

    private async Task<List<VideoCandidate>> SearchYouTubeVideosAsync(
        string rawTitle,
        string rawArtist,
        string sourceApp,
        TimeSpan targetDuration,
        CancellationToken ct)
    {
        string cleanArtist = CleanArtistForSearch(rawArtist);
        string cleanTitle = HashtagRegex.Replace(rawTitle, "").Trim();
        int durSec = (int)Math.Round(targetDuration.TotalSeconds);
        string cacheKey = $"{cleanTitle}|{cleanArtist}|{durSec / 3}";

        if (_searchCache.TryGetValue(cacheKey, out var cached))
            return cached;

        string query = string.IsNullOrWhiteSpace(cleanArtist) || cleanTitle.Contains(cleanArtist, StringComparison.OrdinalIgnoreCase)
            ? cleanTitle
            : $"{cleanTitle} {cleanArtist}";

        var parsed = await FetchYouTubeSearchResultsAsync(query, ct);
        var top = RankCandidates(parsed, cleanTitle, cleanArtist, sourceApp, durSec);

        // Fallback: if title + artist yielded no duration match (e.g. generic/mismatched channel), search title alone
        if (top.Count == 0 && !string.Equals(query, cleanTitle, StringComparison.OrdinalIgnoreCase))
        {
            var fallbackParsed = await FetchYouTubeSearchResultsAsync(cleanTitle, ct);
            top = RankCandidates(fallbackParsed, cleanTitle, cleanArtist, sourceApp, durSec);
        }

        if (_searchCache.Count > 40) _searchCache.Clear();
        _searchCache[cacheKey] = top;
        return top;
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

        return ranked.OrderByDescending(c => c.Score).Take(3).ToList();
    }

    private static void ExtractVideoRenderers(JsonElement el, List<(string Id, string Title, string Channel, int Duration)> output)
    {
        if (output.Count >= 18) return;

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
        if (parts.Length == 2
            && int.TryParse(parts[0], out int m)
            && int.TryParse(parts[1], out int s))
        {
            totalSeconds = m * 60 + s;
            return totalSeconds > 0;
        }
        if (parts.Length == 3
            && int.TryParse(parts[0], out int h)
            && int.TryParse(parts[1], out int m3)
            && int.TryParse(parts[2], out int s3))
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

    private static string BuildPlayerHtml() => """
<!DOCTYPE html>
<html>
<head>
<meta charset="utf-8">
<style>
  html, body { margin:0; padding:0; width:100%; height:100%; overflow:hidden; background:#000; }
  /* Minimal 3% edge trim preserves crisp HD framing without over-zooming */
  #wrap { position:fixed; inset:-3%; width:106%; height:106%; pointer-events:none; }
  iframe { width:100%; height:100%; border:0; pointer-events:none; }
</style>
</head>
<body>
<div id="wrap"><div id="player"></div></div>
<script src="https://www.youtube.com/iframe_api"></script>
<script>
  var player = null;
  var pendingLoad = null;
  var tickTimer = null;

  function post(msg) {
    try { window.chrome.webview.postMessage(msg); } catch (e) {}
  }

  function sendTick() {
    if (!player || typeof player.getPlayerState !== 'function') return;
    try {
      var st = player.getPlayerState();
      var ct = player.getCurrentTime ? player.getCurrentTime() : 0;
      var dur = player.getDuration ? player.getDuration() : 0;
      post('TICK:' + st + ':' + ct.toFixed(2) + ':' + dur.toFixed(2));
    } catch (e) {}
  }

  function createOrLoad(vid, sec, autoPlay) {
    if (!player) {
      player = new YT.Player('player', {
        videoId: vid,
        playerVars: {
          autoplay: autoPlay ? 1 : 0,
          mute: 1,
          controls: 0,
          disablekb: 1,
          fs: 0,
          iv_load_policy: 3,
          modestbranding: 1,
          rel: 0,
          playsinline: 1,
          vq: 'hd720',
          start: Math.floor(sec || 0),
          origin: 'https://island.local'
        },
        events: {
          onReady: function(e) {
            e.target.mute();
            try { e.target.setPlaybackQuality('hd720'); } catch (_) {}
            if (autoPlay) e.target.playVideo();
            if (!tickTimer) tickTimer = setInterval(sendTick, 600);
            sendTick();
          },
          onStateChange: function(e) {
            if (e.data === 1) {
              try { e.target.mute(); e.target.setPlaybackQuality('hd720'); } catch (_) {}
            }
            sendTick();
          },
          onError: function(e) {
            post('ERR:' + e.data);
          }
        }
      });
    } else {
      try {
        player.mute();
        player.loadVideoById({ videoId: vid, startSeconds: sec || 0, suggestedQuality: 'hd720' });
        if (!autoPlay) player.pauseVideo();
      } catch (e) {}
    }
  }

  function onYouTubeIframeAPIReady() {
    post('API_READY');
    if (pendingLoad) {
      var p = pendingLoad;
      pendingLoad = null;
      createOrLoad(p.vid, p.sec, p.autoPlay);
    }
  }

  window.islandCtrl = {
    load: function(vid, sec, autoPlay) {
      if (typeof YT === 'undefined' || !YT.Player) {
        pendingLoad = { vid: vid, sec: sec, autoPlay: autoPlay };
        return;
      }
      createOrLoad(vid, sec, autoPlay);
    },
    pause: function() {
      try { if (player && player.pauseVideo) player.pauseVideo(); } catch (e) {}
    },
    stop: function() {
      try { if (player && player.stopVideo) player.stopVideo(); } catch (e) {}
    },
    resumeAt: function(sec, rate) {
      try {
        if (!player) return;
        player.mute();
        if (player.setPlaybackRate && rate) player.setPlaybackRate(rate);
        if (player.seekTo) player.seekTo(sec, true);
        if (player.playVideo) player.playVideo();
      } catch (e) {}
    },
    seek: function(sec) {
      try { if (player && player.seekTo) player.seekTo(sec, true); } catch (e) {}
    },
    setRate: function(rate) {
      try { if (player && player.setPlaybackRate) player.setPlaybackRate(rate); } catch (e) {}
    }
  };
</script>
</body>
</html>
""";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _acceptFrames = false;
        _loadCts?.Cancel();
        _loadCts?.Dispose();

        try
        {
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                try { _webView?.Dispose(); } catch { }
                try { _hostWindow?.Close(); } catch { }
                _webView = null;
                _hostWindow = null;
            });
        }
        catch { }

        _http.Dispose();
        _initLock.Dispose();
    }
}
