using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;
using Color = System.Windows.Media.Color;

namespace WindowsDynamicIsland.Services;

public sealed class MediaSnapshot
{
    public bool HasSession { get; init; }
    public bool IsPlaying { get; init; }
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string SourceApp { get; init; } = "";
    public string SessionKey { get; init; } = "";
    public int SessionIndex { get; init; }
    public int SessionCount { get; init; }
    public BitmapImage? Thumbnail { get; init; }
    public Color AccentColor { get; init; } = Color.FromRgb(120, 190, 255);
    public TimeSpan Position { get; init; }
    public TimeSpan Duration { get; init; }
    public double PlaybackRate { get; init; } = 1.0;
    public DateTimeOffset TimelineUpdatedAt { get; init; }
    public bool CanSeek { get; init; }
    public bool CanPrevious { get; init; }
    public bool CanNext { get; init; }
    public bool CanTogglePlayPause { get; init; }

    public TimeSpan GetLivePosition()
    {
        if (Duration <= TimeSpan.Zero) return TimeSpan.Zero;
        var pos = Position;
        if (IsPlaying && TimelineUpdatedAt.Year >= 2000)
        {
            var elapsed = DateTimeOffset.UtcNow - TimelineUpdatedAt;
            if (elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromHours(12))
            {
                double rate = Math.Clamp(PlaybackRate <= 0 ? 1.0 : PlaybackRate, 0.25, 4.0);
                pos += TimeSpan.FromTicks((long)(elapsed.Ticks * rate));
            }
        }
        if (pos < TimeSpan.Zero) return TimeSpan.Zero;
        if (pos > Duration) return Duration;
        return pos;
    }
}

public sealed class MediaSessionService : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private readonly List<GlobalSystemMediaTransportControlsSession> _sessions = new();
    private string? _pinnedSessionId;
    private string? _lastThumbHash;
    private BitmapImage? _cachedThumbnail;
    private Color _cachedAccent = Color.FromRgb(120, 190, 255);
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private volatile bool _refreshPending;
    private bool _disposed;

    public event Action<MediaSnapshot>? SnapshotUpdated;
    public MediaSnapshot CurrentSnapshot { get; private set; } = new();

    public async Task InitializeAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.SessionsChanged += OnSessionsChanged;
            _manager.CurrentSessionChanged += OnCurrentSessionChanged;
            HookAllSessions();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SMTC] Init failed: {ex.Message}");
        }
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        HookAllSessions();
        _ = RefreshAsync();
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
    {
        _ = RefreshAsync();
    }

    private void HookAllSessions()
    {
        if (_manager == null || _disposed) return;

        lock (_sessions)
        {
            foreach (var old in _sessions)
            {
                try
                {
                    old.MediaPropertiesChanged -= OnSessionChanged;
                    old.PlaybackInfoChanged -= OnSessionPlaybackChanged;
                    old.TimelinePropertiesChanged -= OnSessionTimelineChanged;
                }
                catch { }
            }
            _sessions.Clear();

            try
            {
                var list = _manager.GetSessions();
                if (list != null)
                {
                    foreach (var s in list)
                    {
                        s.MediaPropertiesChanged += OnSessionChanged;
                        s.PlaybackInfoChanged += OnSessionPlaybackChanged;
                        s.TimelinePropertiesChanged += OnSessionTimelineChanged;
                        _sessions.Add(s);
                    }
                }
            }
            catch { }
        }
    }

    private void OnSessionChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        _ = RefreshAsync();
    }

    private void OnSessionPlaybackChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        // Auto-follow whichever app starts playing
        try
        {
            if (sender.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
            {
                _pinnedSessionId = sender.SourceAppUserModelId;
            }
        }
        catch { }
        _ = RefreshAsync();
    }

    private void OnSessionTimelineChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        _ = RefreshAsync();
    }

    private (GlobalSystemMediaTransportControlsSession? Active, int Index, int Total) PickActiveSession()
    {
        if (_manager == null) return (null, 0, 0);

        List<GlobalSystemMediaTransportControlsSession> list;
        lock (_sessions)
        {
            list = _sessions.ToList();
        }

        if (list.Count == 0)
        {
            var cur = _manager.GetCurrentSession();
            return cur != null ? (cur, 0, 1) : (null, 0, 0);
        }

        // Priority 1: Pinned session if it still exists and is playing
        if (!string.IsNullOrEmpty(_pinnedSessionId))
        {
            int pinnedIdx = list.FindIndex(s => string.Equals(s.SourceAppUserModelId, _pinnedSessionId, StringComparison.OrdinalIgnoreCase));
            if (pinnedIdx >= 0)
            {
                var pinned = list[pinnedIdx];
                if (IsSessionPlaying(pinned))
                    return (pinned, pinnedIdx, list.Count);
            }
        }

        // Priority 2: Any currently playing session
        int playingIdx = list.FindIndex(IsSessionPlaying);
        if (playingIdx >= 0)
        {
            _pinnedSessionId = list[playingIdx].SourceAppUserModelId;
            return (list[playingIdx], playingIdx, list.Count);
        }

        // Priority 3: Pinned session even if paused
        if (!string.IsNullOrEmpty(_pinnedSessionId))
        {
            int pinnedIdx = list.FindIndex(s => string.Equals(s.SourceAppUserModelId, _pinnedSessionId, StringComparison.OrdinalIgnoreCase));
            if (pinnedIdx >= 0)
                return (list[pinnedIdx], pinnedIdx, list.Count);
        }

        // Priority 4: Windows current session or first available
        var current = _manager.GetCurrentSession();
        if (current != null)
        {
            int curIdx = list.FindIndex(s => string.Equals(s.SourceAppUserModelId, current.SourceAppUserModelId, StringComparison.OrdinalIgnoreCase));
            if (curIdx >= 0)
                return (list[curIdx], curIdx, list.Count);
        }

        return (list[0], 0, list.Count);
    }

    private static bool IsSessionPlaying(GlobalSystemMediaTransportControlsSession s)
    {
        try
        {
            return s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch
        {
            return false;
        }
    }

    public async Task CycleSessionAsync()
    {
        lock (_sessions)
        {
            if (_sessions.Count <= 1) return;
            int idx = _sessions.FindIndex(s => string.Equals(s.SourceAppUserModelId, _pinnedSessionId, StringComparison.OrdinalIgnoreCase));
            int nextIdx = (idx + 1) % _sessions.Count;
            _pinnedSessionId = _sessions[nextIdx].SourceAppUserModelId;
        }
        await RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (_disposed || _manager == null) return;
        if (!await _refreshLock.WaitAsync(0))
        {
            // Never silently drop TimelinePropertiesChanged / MediaPropertiesChanged bursts!
            _refreshPending = true;
            return;
        }

        try
        {
            do
            {
                _refreshPending = false;
                await RefreshOnceCoreAsync();
                if (_refreshPending && !_disposed)
                    await Task.Delay(35);
            }
            while (_refreshPending && !_disposed);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task RefreshOnceCoreAsync()
    {
        if (_disposed || _manager == null) return;
        try
        {
            var (session, index, total) = PickActiveSession();
            if (session == null)
            {
                CurrentSnapshot = new MediaSnapshot { HasSession = false };
                SnapshotUpdated?.Invoke(CurrentSnapshot);
                return;
            }

            GlobalSystemMediaTransportControlsSessionMediaProperties? props = null;
            try { props = await session.TryGetMediaPropertiesAsync(); } catch { }

            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();
            bool isPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            double rate = Math.Clamp(playback?.PlaybackRate ?? 1.0, 0.25, 4.0);

            string appId = session.SourceAppUserModelId ?? "";
            string friendlyApp = FormatFriendlyAppName(appId);
            string title = (props?.Title ?? "").Trim();
            string artist = (props?.Artist ?? "").Trim();

            if (string.IsNullOrEmpty(title) && !string.IsNullOrEmpty(props?.Subtitle))
                title = props.Subtitle.Trim();
            if (string.IsNullOrEmpty(artist) && !string.IsNullOrEmpty(props?.AlbumArtist))
                artist = props.AlbumArtist.Trim();

            // Skip empty ghost sessions that are not playing
            if (string.IsNullOrEmpty(title) && !isPlaying)
            {
                CurrentSnapshot = new MediaSnapshot { HasSession = false };
                SnapshotUpdated?.Invoke(CurrentSnapshot);
                return;
            }

            if (string.IsNullOrEmpty(title))
                title = friendlyApp;

            var (thumb, accent) = await LoadOrReuseThumbnailAsync(props?.Thumbnail);

            var start = timeline?.StartTime ?? TimeSpan.Zero;
            var end = timeline?.EndTime ?? TimeSpan.Zero;
            var duration = end > start ? end - start : (end > TimeSpan.Zero ? end : TimeSpan.Zero);
            var rawPos = timeline?.Position ?? TimeSpan.Zero;
            var position = rawPos >= start ? rawPos - start : rawPos;
            var updatedAt = timeline?.LastUpdatedTime ?? DateTimeOffset.UtcNow;
            if (updatedAt.Year < 2000) updatedAt = DateTimeOffset.UtcNow;

            var controls = playback?.Controls;

            CurrentSnapshot = new MediaSnapshot
            {
                HasSession = true,
                IsPlaying = isPlaying,
                Title = title,
                Artist = artist,
                SourceApp = friendlyApp,
                SessionKey = appId,
                SessionIndex = index,
                SessionCount = total,
                Thumbnail = thumb,
                AccentColor = accent,
                Position = position,
                Duration = duration,
                PlaybackRate = rate,
                TimelineUpdatedAt = updatedAt,
                CanSeek = controls?.IsPlaybackPositionEnabled ?? false,
                CanPrevious = controls?.IsPreviousEnabled ?? true,
                CanNext = controls?.IsNextEnabled ?? true,
                CanTogglePlayPause = (controls?.IsPlayPauseToggleEnabled ?? false)
                                     || (controls?.IsPlayEnabled ?? false)
                                     || (controls?.IsPauseEnabled ?? false)
            };

            SnapshotUpdated?.Invoke(CurrentSnapshot);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SMTC] Refresh error: {ex.Message}");
        }
    }

    public async Task TogglePlayPauseAsync()
    {
        var (session, _, _) = PickActiveSession();
        if (session == null) return;
        try
        {
            await session.TryTogglePlayPauseAsync();
            await Task.Delay(120);
            await RefreshAsync();
        }
        catch { }
    }

    public async Task SkipNextAsync()
    {
        var (session, _, _) = PickActiveSession();
        if (session == null) return;
        try
        {
            await session.TrySkipNextAsync();
            await Task.Delay(200);
            await RefreshAsync();
        }
        catch { }
    }

    public async Task SkipPreviousAsync()
    {
        var (session, _, _) = PickActiveSession();
        if (session == null) return;
        try
        {
            await session.TrySkipPreviousAsync();
            await Task.Delay(200);
            await RefreshAsync();
        }
        catch { }
    }

    public async Task SeekAsync(TimeSpan target)
    {
        var (session, _, _) = PickActiveSession();
        if (session == null) return;
        try
        {
            await session.TryChangePlaybackPositionAsync(target.Ticks);
            await Task.Delay(100);
            await RefreshAsync();
        }
        catch { }
    }

    private async Task<(BitmapImage? Image, Color Accent)> LoadOrReuseThumbnailAsync(IRandomAccessStreamReference? thumbRef)
    {
        Color defaultAccent = Color.FromRgb(120, 195, 255);
        if (thumbRef == null)
        {
            _lastThumbHash = null;
            _cachedThumbnail = null;
            _cachedAccent = defaultAccent;
            return (null, defaultAccent);
        }

        try
        {
            using var stream = await thumbRef.OpenReadAsync();
            using var netStream = stream.AsStreamForRead();
            using var ms = new MemoryStream();
            await netStream.CopyToAsync(ms);
            byte[] bytes = ms.ToArray();
            if (bytes.Length == 0) return (_cachedThumbnail, _cachedAccent);

            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            if (hash == _lastThumbHash && _cachedThumbnail != null)
            {
                return (_cachedThumbnail, _cachedAccent);
            }

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 256;
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.EndInit();
            bmp.Freeze();

            Color accent = ExtractVibrantAccent(bmp, defaultAccent);
            _lastThumbHash = hash;
            _cachedThumbnail = bmp;
            _cachedAccent = accent;
            return (bmp, accent);
        }
        catch
        {
            return (_cachedThumbnail, _cachedAccent);
        }
    }

    private static Color ExtractVibrantAccent(BitmapSource source, Color fallback)
    {
        try
        {
            var formatted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int w = formatted.PixelWidth;
            int h = formatted.PixelHeight;
            if (w <= 0 || h <= 0) return fallback;

            int stride = w * 4;
            byte[] pixels = new byte[stride * h];
            formatted.CopyPixels(pixels, stride, 0);

            double rSum = 0, gSum = 0, bSum = 0, weightSum = 0;
            int step = Math.Max(1, (w * h) / 400);

            for (int idx = 0; idx < w * h; idx += step)
            {
                int off = idx * 4;
                byte b = pixels[off];
                byte g = pixels[off + 1];
                byte r = pixels[off + 2];
                byte a = pixels[off + 3];
                if (a < 128) continue;

                int max = Math.Max(r, Math.Max(g, b));
                int min = Math.Min(r, Math.Min(g, b));
                double sat = max == 0 ? 0 : (double)(max - min) / max;
                double lum = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;

                // Favor vibrant mid-bright pixels for an iOS-style glow
                if (lum < 0.12 || lum > 0.94) continue;
                double weight = 0.25 + sat * sat * 3.0;
                rSum += r * weight;
                gSum += g * weight;
                bSum += b * weight;
                weightSum += weight;
            }

            if (weightSum < 1.0) return fallback;

            byte rr = (byte)Math.Clamp(rSum / weightSum, 0, 255);
            byte gg = (byte)Math.Clamp(gSum / weightSum, 0, 255);
            byte bb = (byte)Math.Clamp(bSum / weightSum, 0, 255);

            // Lift luminance so equalizer bars always stay legible on pure black
            double avgLum = (0.299 * rr + 0.587 * gg + 0.114 * bb);
            if (avgLum < 125 && avgLum > 1)
            {
                double boost = 145.0 / avgLum;
                rr = (byte)Math.Clamp(rr * boost, 0, 255);
                gg = (byte)Math.Clamp(gg * boost, 0, 255);
                bb = (byte)Math.Clamp(bb * boost, 0, 255);
            }

            return Color.FromRgb(rr, gg, bb);
        }
        catch
        {
            return fallback;
        }
    }

    public static string FormatFriendlyAppName(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return "Media";
        string low = appId.ToLowerInvariant();

        if (low.Contains("spotify")) return "Spotify";
        if (low.Contains("folia")) return "Folia";
        if (low.Contains("chrome")) return "Chrome";
        if (low.Contains("msedge") || low.Contains("edge")) return "Edge";
        if (low.Contains("firefox") || low.Contains("308046b0af4a39cb")) return "Firefox";
        if (low.Contains("brave")) return "Brave";
        if (low.Contains("opera")) return "Opera";
        if (low.Contains("coccoc")) return "Cốc Cốc";
        if (low.Contains("applemusic") || low.Contains("appleinc.applemusic")) return "Apple Music";
        if (low.Contains("soundcloud")) return "SoundCloud";
        if (low.Contains("vlc")) return "VLC";
        if (low.Contains("potplayer")) return "PotPlayer";
        if (low.Contains("discord")) return "Discord";
        if (low.Contains("zalo")) return "Zalo";
        if (low.Contains("telegram")) return "Telegram";
        if (low.Contains("zunemusic") || low.Contains("mediaplayer")) return "Media Player";

        string cleaned = appId;
        int bang = cleaned.IndexOf('!');
        if (bang > 0) cleaned = cleaned[..bang];
        int under = cleaned.IndexOf('_');
        if (under > 0) cleaned = cleaned[..under];
        if (cleaned.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[..^4];
        int dot = cleaned.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < cleaned.Length)
            cleaned = cleaned[(dot + 1)..];

        return string.IsNullOrWhiteSpace(cleaned) ? "Media" : cleaned;
    }

    public void Dispose()
    {
        _disposed = true;
        if (_manager != null)
        {
            _manager.SessionsChanged -= OnSessionsChanged;
            _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
        }
        lock (_sessions)
        {
            foreach (var s in _sessions)
            {
                try
                {
                    s.MediaPropertiesChanged -= OnSessionChanged;
                    s.PlaybackInfoChanged -= OnSessionPlaybackChanged;
                    s.TimelinePropertiesChanged -= OnSessionTimelineChanged;
                }
                catch { }
            }
            _sessions.Clear();
        }
        _refreshLock.Dispose();
    }
}
