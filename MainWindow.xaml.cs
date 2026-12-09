using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WindowsDynamicIsland.Services;
using Color = System.Windows.Media.Color;
using Forms = System.Windows.Forms;

namespace WindowsDynamicIsland;

public partial class MainWindow : Window
{
    private enum IslandVisualState
    {
        IdlePill,
        CompactAudio,
        ExpandedIdle,
        ExpandedMedia
    }

    private readonly MediaSessionService _mediaService = new();
    private readonly CoreAudioService _audioService = new();
    private readonly AudioSpectrumService _spectrumService = new();
    private readonly DispatcherTimer _animTimer;
    private readonly DispatcherTimer _collapseDelayTimer;
    private readonly DispatcherTimer _volumeHudTimer;
    private readonly DispatcherTimer _slowTimer;

    private MediaSnapshot _latestSmtc = new();
    private ActiveAudioAppInfo? _fallbackAudioApp;
    private IslandVisualState _currentState = IslandVisualState.IdlePill;
    private bool _isHovered;
    private bool _isPinnedOpen;
    private bool _isVolumeHudVisible;
    private bool _isManuallyHidden;
    private DateTime _lastMediaActiveAt = DateTime.MinValue;
    private DateTime _lastAudioPeakAt = DateTime.MinValue;
    private double _smoothedPeak;
    private Color _currentAccent = Color.FromRgb(120, 195, 255);
    private double _lastClipW = -1;
    private double _lastClipH = -1;
    private float _cachedMasterVol = 0.5f;
    private bool _cachedMasterMuted;
    private int _slowTickCounter;
    private bool _isHighFreqTimer = true;

    private readonly Border[] _compactEqBars;
    private readonly Border[] _expandedEqBars;

    // Drag-to-move state
    private bool _isPointerDown;
    private bool _isDragging;
    private System.Windows.Point _dragMouseStartDip;
    private System.Windows.Point _dragWinStart;
    private static readonly string PositionConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WindowsDynamicIsland",
        "position.json");

    public bool AutoHideOnFullscreen { get; set; }
    public bool IsManuallyHidden => _isManuallyHidden;

    public MainWindow()
    {
        InitializeComponent();

        _compactEqBars = new[] { EqC1, EqC2, EqC3, EqC4, EqC5 };
        _expandedEqBars = new[] { EqE1, EqE2, EqE3, EqE4, EqE5 };
        IslandContentGrid.SizeChanged += (_, _) => UpdateRoundedClip();

        SourceInitialized += (_, _) =>
        {
            NativeWindowHelper.ConfigureOverlayStyle(this);
            RestoreSavedOrDefaultPosition();
        };

        Loaded += async (_, _) =>
        {
            RestoreSavedOrDefaultPosition();
            UpdateClockAndBattery();
            UpdateVolumeDisplay();
            UpdateRoundedClip();
            _mediaService.SnapshotUpdated += OnSmtcSnapshotUpdated;
            await _mediaService.InitializeAsync();
        };

        // Adaptive timer: 40fps when playing/hovering, drops to 3fps when idle to save battery
        _animTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(25)
        };
        _animTimer.Tick += OnAnimationTick;
        _animTimer.Start();

        // Grace delay before collapsing on mouse leave
        _collapseDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        _collapseDelayTimer.Tick += (_, _) =>
        {
            _collapseDelayTimer.Stop();
            if (!_isHovered && !_isPinnedOpen)
            {
                EvaluateVisualState();
            }
        };

        // Brief volume HUD timer when scrolling wheel over compact/idle pill
        _volumeHudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1350) };
        _volumeHudTimer.Tick += (_, _) =>
        {
            _volumeHudTimer.Stop();
            _isVolumeHudVisible = false;
            ApplyActiveViewVisibility();
        };

        // 1s timer for clock, battery, screen positioning, fullscreen check, fallback SMTC refresh
        _slowTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _slowTimer.Tick += OnSlowTick;
        _slowTimer.Start();
    }

    public void ResetToTopCenter()
    {
        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2.0;
        Top = 2;
        SaveCurrentPosition();
    }

    private void RestoreSavedOrDefaultPosition()
    {
        try
        {
            if (File.Exists(PositionConfigPath))
            {
                var doc = JsonSerializer.Deserialize<SavedPosition>(File.ReadAllText(PositionConfigPath));
                if (doc != null)
                {
                    double minX = SystemParameters.VirtualScreenLeft - Width / 2.0 + 40;
                    double maxX = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - Width / 2.0 - 40;
                    double minY = SystemParameters.VirtualScreenTop;
                    double maxY = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 50;
                    Left = Math.Clamp(doc.Left, minX, maxX);
                    Top = Math.Clamp(doc.Top, minY, maxY);
                    return;
                }
            }
        }
        catch { }

        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2.0;
        Top = 2;
    }

    private void SaveCurrentPosition()
    {
        try
        {
            string? dir = Path.GetDirectoryName(PositionConfigPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(PositionConfigPath, JsonSerializer.Serialize(new SavedPosition(Left, Top)));
        }
        catch { }
    }

    private sealed record SavedPosition(double Left, double Top);

    public void SetManuallyHidden(bool hidden)
    {
        _isManuallyHidden = hidden;
        Visibility = hidden ? Visibility.Hidden : Visibility.Visible;
        if (!hidden)
        {
            NativeWindowHelper.EnforceTopmost(this);
        }
    }

    public void CycleMediaSession()
    {
        _ = _mediaService.CycleSessionAsync();
    }

    private void OnSmtcSnapshotUpdated(MediaSnapshot snapshot)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _latestSmtc = snapshot;
            if (snapshot.HasSession && snapshot.IsPlaying)
            {
                _lastMediaActiveAt = DateTime.UtcNow;
            }
            UpdateMediaContent();
            EvaluateVisualState();
        });
    }

    private bool HasActiveAudioOrMedia()
    {
        if (_latestSmtc.HasSession)
        {
            if (_latestSmtc.IsPlaying) return true;
            // Keep paused media visible in compact pill for 25 seconds before collapsing to idle clock
            if ((DateTime.UtcNow - _lastMediaActiveAt).TotalSeconds < 25) return true;
        }

        if (_fallbackAudioApp != null && (DateTime.UtcNow - _lastAudioPeakAt).TotalSeconds < 3.5)
        {
            return true;
        }

        return false;
    }

    private void SetTimerHighFreq(bool highFreq)
    {
        if (_isHighFreqTimer == highFreq) return;
        _isHighFreqTimer = highFreq;
        _animTimer.Interval = TimeSpan.FromMilliseconds(highFreq ? 25 : 300);
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        // Only update clip geometry when width/height actually changes (avoids GPU blur re-rasterization!)
        UpdateRoundedClip();

        // Read real-time Windows master audio peak via WASAPI (volume cached every 1s / on scroll)
        float rawPeak = _audioService.GetMasterPeak();
        bool isPlayingAudio = (!_cachedMasterMuted && rawPeak > 0.002f) || (!_cachedMasterMuted && _spectrumService.IsReceivingAudio);
        if (isPlayingAudio)
        {
            _lastAudioPeakAt = DateTime.UtcNow;
        }

        // Switch smoothly between 40fps (active audio / hovered) and 3fps (idle battery saver)
        bool needFast = isPlayingAudio || _isHovered || _isDragging || (_latestSmtc.HasSession && _latestSmtc.IsPlaying);
        SetTimerHighFreq(needFast);

        // Detect non-SMTC audio apps (games, Folia without SMTC, web apps without MediaSession, etc.)
        if (!_latestSmtc.HasSession || !_latestSmtc.IsPlaying)
        {
            if (isPlayingAudio)
            {
                var topApp = _audioService.GetLoudestActiveAudioApp();
                if (topApp != null)
                {
                    bool changed = _fallbackAudioApp == null
                                   || _fallbackAudioApp.ProcessId != topApp.ProcessId
                                   || _fallbackAudioApp.WindowTitle != topApp.WindowTitle;
                    _fallbackAudioApp = topApp;
                    if (changed)
                    {
                        UpdateMediaContent();
                        EvaluateVisualState();
                    }
                }
            }
            else if (_fallbackAudioApp != null && (DateTime.UtcNow - _lastAudioPeakAt).TotalSeconds > 3.5)
            {
                _fallbackAudioApp = null;
                UpdateMediaContent();
                EvaluateVisualState();
            }
        }
        else if (_fallbackAudioApp != null)
        {
            _fallbackAudioApp = null;
        }

        // Compute REAL 5-band FFT spectrum (Sub-bass, Bass, Vocals/Mid, Snare/Upper-Mid, Treble)
        double[] bands = _spectrumService.SampleFiveBands(_cachedMasterVol, _cachedMasterMuted);
        double avgBand = (bands[0] + bands[1] + bands[2] + bands[3] + bands[4]) / 5.0;
        _smoothedPeak = _smoothedPeak * 0.65 + avgBand * 0.35;

        if (_currentState is IslandVisualState.CompactAudio or IslandVisualState.ExpandedMedia)
        {
            UpdateEqualizerBars(_compactEqBars, 14.0, bands);
            UpdateEqualizerBars(_expandedEqBars, 18.0, bands);
        }

        // Live timeline progress interpolation in ExpandedMedia mode
        if (_currentState == IslandVisualState.ExpandedMedia)
        {
            UpdateProgressBar();
        }
    }

    private void UpdateRoundedClip()
    {
        double w = IslandShell.ActualWidth;
        double h = IslandShell.ActualHeight;
        if (w <= 2 || h <= 2) return;
        if (Math.Abs(w - _lastClipW) < 0.25 && Math.Abs(h - _lastClipH) < 0.25) return;

        _lastClipW = w;
        _lastClipH = h;

        double r = Math.Min(h / 2.0, 32.0);
        IslandShell.CornerRadius = new CornerRadius(r);

        // Clip inner content (including blurred video backdrop) to true rounded corners inside the 1px border
        double iw = IslandContentGrid.ActualWidth > 0 ? IslandContentGrid.ActualWidth : Math.Max(0, w - 2.0);
        double ih = IslandContentGrid.ActualHeight > 0 ? IslandContentGrid.ActualHeight : Math.Max(0, h - 2.0);
        double ir = Math.Max(0, r - 1.0);
        IslandClipGeometry.Rect = new Rect(0, 0, iw, ih);
        IslandClipGeometry.RadiusX = ir;
        IslandClipGeometry.RadiusY = ir;
    }

    private static void UpdateEqualizerBars(Border[] bars, double maxHeight, double[] bands)
    {
        // Map 5 real FFT bands symmetrically or L->R (Sub-bass, Bass, Mid/Vocals, High-Mid, Treble)
        for (int i = 0; i < bars.Length && i < bands.Length; i++)
        {
            double level = Math.Clamp(bands[i], 0.0, 1.0);
            double targetH = 3.0 + (maxHeight - 3.0) * level;
            bars[i].Height = Math.Clamp(targetH, 3.0, maxHeight);
        }
    }

    private void UpdateMediaContent()
    {
        bool useSmtc = _latestSmtc.HasSession && (_latestSmtc.IsPlaying || _fallbackAudioApp == null);

        if (useSmtc)
        {
            string title = _latestSmtc.Title;
            string artist = string.IsNullOrWhiteSpace(_latestSmtc.Artist)
                ? _latestSmtc.SourceApp
                : _latestSmtc.Artist;

            CompactTitleText.Text = title;
            ExpandedTitleText.Text = title;
            ExpandedArtistText.Text = artist;
            ExpandedAppBadge.Text = _latestSmtc.SourceApp;

            // Album Art (thumbnail + full blurred video/album backdrop)
            if (_latestSmtc.Thumbnail != null)
            {
                CompactArtImage.Source = _latestSmtc.Thumbnail;
                CompactArtImage.Visibility = Visibility.Visible;
                CompactArtFallback.Visibility = Visibility.Collapsed;

                ExpandedArtImage.Source = _latestSmtc.Thumbnail;
                ExpandedArtImage.Visibility = Visibility.Visible;
                ExpandedArtFallback.Visibility = Visibility.Collapsed;

                BackdropArtImage.Source = _latestSmtc.Thumbnail;
                UpdateBackdropOpacity(_currentState);
            }
            else
            {
                CompactArtImage.Visibility = Visibility.Collapsed;
                CompactArtFallback.Visibility = Visibility.Visible;
                ExpandedArtImage.Visibility = Visibility.Collapsed;
                ExpandedArtFallback.Visibility = Visibility.Visible;

                BackdropArtImage.Source = null;
                ArtworkBackdropLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220)));
            }

            ApplyAccentColor(_latestSmtc.AccentColor);

            // Play/Pause icon
            PlayIconPath.Visibility = _latestSmtc.IsPlaying ? Visibility.Collapsed : Visibility.Visible;
            PauseIconPath.Visibility = _latestSmtc.IsPlaying ? Visibility.Visible : Visibility.Collapsed;
            PlaybackStatusHint.Text = _latestSmtc.IsPlaying ? "Đang phát" : "Tạm dừng";

            PrevButton.IsEnabled = _latestSmtc.CanPrevious;
            NextButton.IsEnabled = _latestSmtc.CanNext;
            PlayPauseButton.IsEnabled = true;

            // Multi-session switcher (e.g., Spotify + YouTube + Folia open together)
            if (_latestSmtc.SessionCount > 1)
            {
                SessionSwitchButton.Visibility = Visibility.Visible;
                SessionSwitchText.Text = $"{_latestSmtc.SessionIndex + 1}/{_latestSmtc.SessionCount} ⇄";
            }
            else
            {
                SessionSwitchButton.Visibility = Visibility.Collapsed;
            }

            UpdateProgressBar();
        }
        else if (_fallbackAudioApp != null)
        {
            string displayTitle = !string.IsNullOrWhiteSpace(_fallbackAudioApp.WindowTitle)
                ? _fallbackAudioApp.WindowTitle
                : _fallbackAudioApp.AppName;

            CompactTitleText.Text = displayTitle;
            ExpandedTitleText.Text = displayTitle;
            ExpandedArtistText.Text = "Đang phát âm thanh hệ thống";
            ExpandedAppBadge.Text = _fallbackAudioApp.AppName;

            CompactArtImage.Visibility = Visibility.Collapsed;
            CompactArtFallback.Visibility = Visibility.Visible;
            ExpandedArtImage.Visibility = Visibility.Collapsed;
            ExpandedArtFallback.Visibility = Visibility.Visible;
            BackdropArtImage.Source = null;
            ArtworkBackdropLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220)));

            ApplyAccentColor(Color.FromRgb(90, 230, 175));

            PlayIconPath.Visibility = Visibility.Collapsed;
            PauseIconPath.Visibility = Visibility.Visible;
            PlaybackStatusHint.Text = "Live Audio";
            PrevButton.IsEnabled = false;
            NextButton.IsEnabled = false;
            PlayPauseButton.IsEnabled = false;
            SessionSwitchButton.Visibility = Visibility.Collapsed;

            ElapsedTimeText.Text = "LIVE";
            TotalTimeText.Text = "AUDIO";
        }
    }

    private void ApplyAccentColor(Color accent)
    {
        _currentAccent = accent;
        var brush = new SolidColorBrush(accent);
        brush.Freeze();

        foreach (var b in _compactEqBars) b.Background = brush;
        foreach (var b in _expandedEqBars) b.Background = brush;

        GlowColorStop.Color = Color.FromArgb(72, accent.R, accent.G, accent.B);
    }

    private void UpdateProgressBar()
    {
        double trackWidth = SeekBarContainer.ActualWidth;
        if (trackWidth <= 0) return;

        bool useSmtc = _latestSmtc.HasSession && (_latestSmtc.IsPlaying || _fallbackAudioApp == null);
        if (useSmtc && _latestSmtc.Duration > TimeSpan.Zero)
        {
            var pos = _latestSmtc.GetLivePosition();
            double ratio = Math.Clamp(pos.TotalSeconds / _latestSmtc.Duration.TotalSeconds, 0.0, 1.0);
            ProgressFillBar.Width = trackWidth * ratio;
            ElapsedTimeText.Text = FormatDuration(pos);
            TotalTimeText.Text = FormatDuration(_latestSmtc.Duration);
            SeekBarContainer.Cursor = _latestSmtc.CanSeek ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
        }
        else if (_fallbackAudioApp != null || (_latestSmtc.HasSession && _latestSmtc.IsPlaying))
        {
            // Live stream / audio without duration -> show live audio level bar
            ProgressFillBar.Width = trackWidth * Math.Clamp(_smoothedPeak, 0.06, 1.0);
            ElapsedTimeText.Text = "LIVE";
            TotalTimeText.Text = "";
            SeekBarContainer.Cursor = System.Windows.Input.Cursors.Arrow;
        }
        else
        {
            ProgressFillBar.Width = 0;
            ElapsedTimeText.Text = "0:00";
            TotalTimeText.Text = "0:00";
        }
    }

    private void EvaluateVisualState()
    {
        bool hasMedia = HasActiveAudioOrMedia();
        bool wantExpanded = _isHovered || _isPinnedOpen;

        IslandVisualState next = (wantExpanded, hasMedia) switch
        {
            (true, true) => IslandVisualState.ExpandedMedia,
            (true, false) => IslandVisualState.ExpandedIdle,
            (false, true) => IslandVisualState.CompactAudio,
            (false, false) => IslandVisualState.IdlePill
        };

        if (next == _currentState) return;
        _currentState = next;

        double targetW, targetH, targetGlow;
        switch (next)
        {
            case IslandVisualState.IdlePill:
                targetW = 168;
                targetH = 32;
                targetGlow = 0.0;
                break;
            case IslandVisualState.CompactAudio:
                targetW = 258;
                targetH = 36;
                targetGlow = 0.14;
                break;
            case IslandVisualState.ExpandedIdle:
                targetW = 296;
                targetH = 104;
                targetGlow = 0.10;
                break;
            case IslandVisualState.ExpandedMedia:
            default:
                targetW = 408;
                targetH = 166;
                targetGlow = 1.0;
                break;
        }

        ApplyActiveViewVisibility();
        AnimateIslandSize(targetW, targetH, targetGlow, isExpanding: wantExpanded);
        UpdateBackdropOpacity(next);
    }

    private void UpdateBackdropOpacity(IslandVisualState state)
    {
        bool hasArt = BackdropArtImage.Source != null;
        double targetBackdrop = !hasArt ? 0.0 : state switch
        {
            IslandVisualState.ExpandedMedia => 0.88,
            IslandVisualState.CompactAudio => 0.52,
            _ => 0.0
        };
        ArtworkBackdropLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(targetBackdrop, TimeSpan.FromMilliseconds(280)));
    }

    private void ApplyActiveViewVisibility()
    {
        bool showVolHud = _isVolumeHudVisible && (_currentState is IslandVisualState.IdlePill or IslandVisualState.CompactAudio);

        VolumeHudView.Visibility = showVolHud ? Visibility.Visible : Visibility.Collapsed;
        IdlePillView.Visibility = !showVolHud && _currentState == IslandVisualState.IdlePill ? Visibility.Visible : Visibility.Collapsed;
        CompactAudioView.Visibility = !showVolHud && _currentState == IslandVisualState.CompactAudio ? Visibility.Visible : Visibility.Collapsed;
        ExpandedIdleView.Visibility = _currentState == IslandVisualState.ExpandedIdle ? Visibility.Visible : Visibility.Collapsed;
        ExpandedMediaView.Visibility = _currentState == IslandVisualState.ExpandedMedia ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AnimateIslandSize(double width, double height, double glowOpacity, bool isExpanding)
    {
        var duration = TimeSpan.FromMilliseconds(isExpanding ? 320 : 250);
        IEasingFunction ease = isExpanding
            ? new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 }
            : new CubicEase { EasingMode = EasingMode.EaseOut };

        var animW = new DoubleAnimation(width, duration) { EasingFunction = ease };
        var animH = new DoubleAnimation(height, duration) { EasingFunction = ease };
        var animGlow = new DoubleAnimation(glowOpacity, TimeSpan.FromMilliseconds(260));

        IslandShell.BeginAnimation(WidthProperty, animW);
        IslandShell.BeginAnimation(HeightProperty, animH);
        AmbientGlowLayer.BeginAnimation(OpacityProperty, animGlow);
    }

    private void OnSlowTick(object? sender, EventArgs e)
    {
        UpdateClockAndBattery();
        UpdateVolumeDisplay();

        if (!_isManuallyHidden)
        {
            if (AutoHideOnFullscreen && NativeWindowHelper.IsForegroundFullscreen(this))
            {
                if (Visibility == Visibility.Visible) Visibility = Visibility.Hidden;
            }
            else
            {
                if (Visibility != Visibility.Visible) Visibility = Visibility.Visible;
                NativeWindowHelper.EnforceTopmost(this);
            }
        }

        // Collapse paused media back to IdlePill after timeout
        EvaluateVisualState();

        // Periodic SMTC safety sync every 5s (real-time changes already arrive via push events)
        _slowTickCounter++;
        if (_slowTickCounter >= 5)
        {
            _slowTickCounter = 0;
            _ = _mediaService.RefreshAsync();
        }
    }

    private void UpdateClockAndBattery()
    {
        var now = DateTime.Now;
        string timeStr = now.ToString("HH:mm");
        IdleClockText.Text = timeStr;
        ExpandedClockText.Text = timeStr;

        var viCulture = CultureInfo.GetCultureInfo("vi-VN");
        string dayName = viCulture.DateTimeFormat.GetDayName(now.DayOfWeek);
        if (!string.IsNullOrEmpty(dayName))
            dayName = char.ToUpper(dayName[0], viCulture) + dayName[1..];
        ExpandedDateText.Text = $"{dayName}, {now:dd/MM/yyyy}";

        try
        {
            var power = Forms.SystemInformation.PowerStatus;
            if (power.BatteryChargeStatus != Forms.BatteryChargeStatus.NoSystemBattery)
            {
                double frac = Math.Clamp(power.BatteryLifePercent, 0.0, 1.0);
                int pct = (int)Math.Round(frac * 100);
                bool charging = power.PowerLineStatus == Forms.PowerLineStatus.Online;

                IdleBatteryIconPanel.Visibility = Visibility.Visible;
                ExpandedBatteryIconPanel.Visibility = Visibility.Visible;
                IdleBatteryText.Text = $"{pct}%";
                ExpandedBatteryText.Text = charging ? $"Đang sạc {pct}%" : $"{pct}%";

                var fillColor = charging
                    ? Color.FromRgb(74, 222, 128)
                    : pct <= 20
                        ? Color.FromRgb(248, 113, 113)
                        : Color.FromArgb(230, 255, 255, 255);
                var fillBrush = new SolidColorBrush(fillColor);
                fillBrush.Freeze();

                IdleBatteryFill.Background = fillBrush;
                IdleBatteryFill.Width = Math.Max(2.0, 13.4 * frac);
                ExpandedBatteryFill.Background = fillBrush;
                ExpandedBatteryFill.Width = Math.Max(2.0, 16.8 * frac);
            }
            else
            {
                IdleBatteryIconPanel.Visibility = Visibility.Collapsed;
                ExpandedBatteryIconPanel.Visibility = Visibility.Collapsed;
                IdleBatteryText.Text = now.ToString("dd/MM");
                ExpandedBatteryText.Text = "Desktop";
            }
        }
        catch { }
    }

    private void UpdateVolumeDisplay()
    {
        var (vol, muted) = _audioService.GetMasterVolume();
        _cachedMasterVol = vol;
        _cachedMasterMuted = muted;
        int pct = (int)Math.Round(vol * 100);
        bool isSilent = muted || pct == 0;
        bool isLow = !isSilent && pct < 45;
        bool isHigh = !isSilent && pct >= 45;

        ApplySpeakerVectorState(MediaVolWave1, MediaVolWave2, MediaVolMuteX, isSilent, isLow, isHigh);
        ApplySpeakerVectorState(IdleVolWave1, IdleVolWave2, IdleVolMuteX, isSilent, isLow, isHigh);
        ApplySpeakerVectorState(HudVolWave1, HudVolWave2, HudVolMuteX, isSilent, isLow, isHigh);

        MediaVolText.Text = muted ? "Tắt" : $"{pct}%";
        IdleVolPercent.Text = muted ? "0%" : $"{pct}%";

        double idleTrackW = IdleVolTrack.ActualWidth > 0 ? IdleVolTrack.ActualWidth : 150;
        IdleVolFill.Width = muted ? 0 : idleTrackW * vol;

        VolumeHudPercent.Text = muted ? "0%" : $"{pct}%";
        double hudMaxW = Math.Max(40, IslandShell.ActualWidth - 88);
        VolumeHudFill.Width = muted ? 0 : hudMaxW * vol;
    }

    private static void ApplySpeakerVectorState(
        System.Windows.Shapes.Path wave1,
        System.Windows.Shapes.Path wave2,
        System.Windows.Shapes.Path muteX,
        bool isSilent,
        bool isLow,
        bool isHigh)
    {
        muteX.Visibility = isSilent ? Visibility.Visible : Visibility.Collapsed;
        wave1.Visibility = (isLow || isHigh) ? Visibility.Visible : Visibility.Collapsed;
        wave2.Visibility = isHigh ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowVolumeHudBriefly()
    {
        UpdateVolumeDisplay();
        if (_currentState is IslandVisualState.IdlePill or IslandVisualState.CompactAudio)
        {
            _isVolumeHudVisible = true;
            ApplyActiveViewVisibility();
            _volumeHudTimer.Stop();
            _volumeHudTimer.Start();
        }
    }

    private void IslandShell_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isHovered = true;
        SetTimerHighFreq(true);
        _collapseDelayTimer.Stop();
        _isVolumeHudVisible = false;
        EvaluateVisualState();
    }

    private void IslandShell_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isDragging) return;
        _isHovered = false;
        _collapseDelayTimer.Stop();
        _collapseDelayTimer.Start();
    }

    private System.Windows.Point GetCursorDipPosition()
    {
        NativeWindowHelper.GetCursorPos(out var pt);
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
        {
            var m = source.CompositionTarget.TransformFromDevice;
            return new System.Windows.Point(pt.X * m.M11, pt.Y * m.M22);
        }
        return new System.Windows.Point(pt.X, pt.Y);
    }

    private void IslandShell_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep)
        {
            if (FindParent<System.Windows.Controls.Button>(dep) != null) return;
            if (IsInsideElement(dep, SeekBarContainer) || IsInsideElement(dep, IdleVolTrack)) return;
        }

        _isPointerDown = true;
        _isDragging = false;
        _dragMouseStartDip = GetCursorDipPosition();
        _dragWinStart = new System.Windows.Point(Left, Top);
        IslandShell.CaptureMouse();
    }

    private void IslandShell_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isPointerDown || e.LeftButton != MouseButtonState.Pressed) return;

        var cur = GetCursorDipPosition();
        double dx = cur.X - _dragMouseStartDip.X;
        double dy = cur.Y - _dragMouseStartDip.Y;

        if (!_isDragging && (Math.Abs(dx) > 4 || Math.Abs(dy) > 4))
        {
            _isDragging = true;
            IslandShell.Cursor = System.Windows.Input.Cursors.SizeAll;
        }

        if (_isDragging)
        {
            double minX = SystemParameters.VirtualScreenLeft - Width / 2.0 + 40;
            double maxX = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - Width / 2.0 - 40;
            double minY = SystemParameters.VirtualScreenTop;
            double maxY = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 50;

            Left = Math.Clamp(_dragWinStart.X + dx, minX, maxX);
            Top = Math.Clamp(_dragWinStart.Y + dy, minY, maxY);
        }
    }

    private void IslandShell_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool wasDragging = _isDragging;
        _isPointerDown = false;
        _isDragging = false;
        IslandShell.Cursor = System.Windows.Input.Cursors.Arrow;
        if (IslandShell.IsMouseCaptured)
        {
            IslandShell.ReleaseMouseCapture();
        }

        if (wasDragging)
        {
            SaveCurrentPosition();
            return;
        }

        // Ignore clicks on buttons/seekbar
        if (e.OriginalSource is DependencyObject dep && FindParent<System.Windows.Controls.Button>(dep) != null)
            return;

        if (_currentState is IslandVisualState.IdlePill or IslandVisualState.CompactAudio)
        {
            _isPinnedOpen = true;
            EvaluateVisualState();
        }
        else if (_isPinnedOpen)
        {
            _isPinnedOpen = false;
            if (!_isHovered) EvaluateVisualState();
        }
    }

    private static bool IsInsideElement(DependencyObject source, DependencyObject container)
    {
        DependencyObject? cur = source;
        while (cur != null)
        {
            if (ReferenceEquals(cur, container)) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void IslandShell_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        float delta = e.Delta > 0 ? 0.04f : -0.04f;
        _audioService.AdjustMasterVolume(delta);
        ShowVolumeHudBriefly();
        e.Handled = true;
    }

    private void PrevButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _ = _mediaService.SkipPreviousAsync();
    }

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _ = _mediaService.TogglePlayPauseAsync();
    }

    private void NextButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _ = _mediaService.SkipNextAsync();
    }

    private void SessionSwitchButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _ = _mediaService.CycleSessionAsync();
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _audioService.ToggleMute();
        ShowVolumeHudBriefly();
    }

    private void SeekBarContainer_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!_latestSmtc.HasSession || !_latestSmtc.CanSeek || _latestSmtc.Duration <= TimeSpan.Zero)
            return;

        double x = e.GetPosition(SeekBarContainer).X;
        double ratio = Math.Clamp(x / Math.Max(1.0, SeekBarContainer.ActualWidth), 0.0, 1.0);
        var target = TimeSpan.FromSeconds(_latestSmtc.Duration.TotalSeconds * ratio);
        ProgressFillBar.Width = SeekBarContainer.ActualWidth * ratio;
        _ = _mediaService.SeekAsync(target);
    }

    private void VolumeTrack_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        double x = e.GetPosition(IdleVolTrack).X;
        float ratio = (float)Math.Clamp(x / Math.Max(1.0, IdleVolTrack.ActualWidth), 0.0, 1.0);
        var (current, _) = _audioService.GetMasterVolume();
        _audioService.AdjustMasterVolume(ratio - current);
        UpdateVolumeDisplay();
    }

    private static string FormatDuration(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
    }

    private static T? FindParent<T>(DependencyObject child) where T : DependencyObject
    {
        var current = VisualTreeHelper.GetParent(child);
        while (current != null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    protected override void OnClosed(EventArgs e)
    {
        _animTimer.Stop();
        _collapseDelayTimer.Stop();
        _volumeHudTimer.Stop();
        _slowTimer.Stop();
        _mediaService.Dispose();
        _spectrumService.Dispose();
        _audioService.Dispose();
        base.OnClosed(e);
    }
}
