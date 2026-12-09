using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WindowsDynamicIsland.Models;
using WindowsDynamicIsland.Services;
using Color = System.Windows.Media.Color;
using Forms = System.Windows.Forms;
using MediaBrush = System.Windows.Media.Brush;

namespace WindowsDynamicIsland;

public partial class MainWindow : Window
{
    private enum IslandVisualState
    {
        IdlePill,
        CompactAudio,
        Expanded
    }

    private readonly MediaSessionService _mediaService = new();
    private readonly CoreAudioService _audioService = new();
    private readonly AudioSpectrumService _spectrumService = new();
    private readonly SystemMonitorService _systemMonitor = new();

    private readonly DispatcherTimer _animTimer;
    private readonly DispatcherTimer _collapseDelayTimer;
    private readonly DispatcherTimer _volumeHudTimer;
    private readonly DispatcherTimer _slowTimer;

    private AppSettings _settings;
    private MediaSnapshot _latestSmtc = new();
    private ActiveAudioAppInfo? _fallbackAudioApp;
    private BitmapImage? _idleWallpaperImage;
    private string _loadedIdleWallpaperPath = "";

    private IslandVisualState _currentState = IslandVisualState.IdlePill;
    private int _activeTab; // 0 = Music/Home, 1 = File Shelf, 2 = Pomodoro, 3 = System
    private bool _isHovered;
    private bool _isPinnedOpen;
    private bool _isExternalFileDragging;
    private bool _isVolumeHudVisible;
    private bool _isManuallyHidden;
    private DateTime _lastMediaActiveAt = DateTime.MinValue;
    private DateTime _lastAudioPeakAt = DateTime.MinValue;
    private double _smoothedPeak;
    private double _rainbowPhase;
    private Color _artworkAccent = Color.FromRgb(96, 165, 250);
    private double _lastClipW = -1;
    private double _lastClipH = -1;
    private float _cachedMasterVol = 0.5f;
    private bool _cachedMasterMuted;
    private int _slowTickCounter;
    private bool _isHighFreqTimer = true;

    // Dynamic 5 / 7 / 9 FFT bars
    private readonly List<Border> _compactEqBars = new();
    private readonly List<Border> _expandedEqBars = new();
    private string _builtVisualizerStyle = "";

    // Pomodoro state
    private bool _pomoRunning;
    private bool _pomoIsBreak;
    private int _pomoTotalSeconds = 25 * 60;
    private int _pomoRemainingSeconds = 25 * 60;
    private DateTime _pomoFlashUntilUtc = DateTime.MinValue;

    // Drag-to-move window state (direct Win32 physical pixels -> 120fps silky smooth)
    private IntPtr _windowHandle;
    private bool _isPointerDown;
    private bool _isDragging;
    private NativeWindowHelper.POINT _dragStartCursorPx;
    private int _dragStartWinX;
    private int _dragStartWinY;
    private int _dragWinWidthPx;
    private readonly SolidColorBrush _borderBrush = new(Color.FromArgb(56, 255, 255, 255));
    private bool _isSamplingSystem;

    // Drag-out state for File Shelf tiles
    private System.Windows.Point _shelfDragStart;
    private string? _shelfDragFilePath;

    public event Action? OpenSettingsRequested;
    public AppSettings Settings => _settings;
    public bool IsManuallyHidden => _isManuallyHidden;

    public MainWindow(AppSettings settings)
    {
        _settings = settings;
        InitializeComponent();

        IslandShell.BorderBrush = _borderBrush;
        IslandContentGrid.SizeChanged += (_, _) => UpdateRoundedClip();

        SourceInitialized += (_, _) =>
        {
            _windowHandle = new WindowInteropHelper(this).Handle;
            NativeWindowHelper.ConfigureOverlayStyle(this);
            RestoreSavedOrDefaultPosition();
        };

        Loaded += async (_, _) =>
        {
            ApplySettings(_settings, persist: false);
            RestoreSavedOrDefaultPosition();
            UpdateClockAndBattery();
            UpdateVolumeDisplay();
            RebuildShelfUi();
            UpdatePomodoroUi();
            SelectTab(0);
            UpdateRoundedClip(force: true);

            _mediaService.SnapshotUpdated += OnSmtcSnapshotUpdated;
            await _mediaService.InitializeAsync();
        };

        _animTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(25)
        };
        _animTimer.Tick += OnAnimationTick;
        _animTimer.Start();

        _collapseDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _collapseDelayTimer.Tick += (_, _) =>
        {
            _collapseDelayTimer.Stop();
            if (!_isHovered && !_isPinnedOpen && !_isExternalFileDragging)
            {
                EvaluateVisualState();
            }
        };

        _volumeHudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1350) };
        _volumeHudTimer.Tick += (_, _) =>
        {
            _volumeHudTimer.Stop();
            _isVolumeHudVisible = false;
            ApplyActiveViewVisibility();
        };

        _slowTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _slowTimer.Tick += OnSlowTick;
        _slowTimer.Start();
    }

    public void ApplySettings(AppSettings updated, bool persist = true)
    {
        _settings = updated;
        if (persist) SettingsService.Save(_settings);

        // Backdrop blur & scrim darkness
        BackdropBlurEffect.Radius = Math.Clamp(_settings.BackdropBlurRadius, 0, 36);
        double dark = Math.Clamp(_settings.BackdropDarkness, 0.18, 0.94);
        byte aTop = (byte)Math.Clamp(dark * 0.72 * 255, 0, 255);
        byte aMid = (byte)Math.Clamp(dark * 1.00 * 255, 0, 255);
        byte aBot = (byte)Math.Clamp(dark * 1.18 * 255, 0, 255);
        ScrimStopTop.Color = Color.FromArgb(aTop, 9, 10, 14);
        ScrimStopMid.Color = Color.FromArgb(aMid, 8, 9, 13);
        ScrimStopBot.Color = Color.FromArgb(aBot, 7, 8, 11);

        // Idle wallpaper & greeting
        LoadIdleWallpaperIfNeeded();
        ExpandedGreetingText.Text = string.IsNullOrWhiteSpace(_settings.IdleGreeting)
            ? "Dynamic Island"
            : _settings.IdleGreeting;

        // Lock position indicator
        LockIndicatorIcon.Visibility = _settings.LockPosition ? Visibility.Visible : Visibility.Collapsed;

        // Rebuild FFT bars if style changed (Bars5 / Mirror7 / Wave9)
        if (_builtVisualizerStyle != _settings.VisualizerStyle)
        {
            RebuildVisualizerBars(_settings.VisualizerStyle);
        }

        // Update Pomodoro default when timer is not actively running
        if (!_pomoRunning && !_pomoIsBreak)
        {
            _pomoTotalSeconds = Math.Max(1, _settings.PomodoroFocusMinutes) * 60;
            _pomoRemainingSeconds = _pomoTotalSeconds;
            UpdatePomodoroUi();
        }

        RefreshBackdropSourceAndOpacity();
        UpdateBarColors();
        UpdateRoundedClip(force: true);
        AnimateToCurrentStateSize(isExpanding: _currentState == IslandVisualState.Expanded);
    }

    private void LoadIdleWallpaperIfNeeded()
    {
        string path = _settings.IdleWallpaperPath?.Trim() ?? "";
        if (path == _loadedIdleWallpaperPath) return;
        _loadedIdleWallpaperPath = path;
        _idleWallpaperImage = null;

        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 560;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            _idleWallpaperImage = bmp;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[IdleWallpaper] Failed loading {path}: {ex.Message}");
            _idleWallpaperImage = null;
        }
    }

    private void RebuildVisualizerBars(string style)
    {
        _builtVisualizerStyle = style;
        _compactEqBars.Clear();
        _expandedEqBars.Clear();
        CompactEqPanel.Children.Clear();
        ExpandedEqPanel.Children.Clear();

        int count = style switch
        {
            "Bars5" => 5,
            "Wave9" => 9,
            _ => 7
        };

        double compactW = count >= 9 ? 2.0 : 2.4;
        double expandedW = count >= 9 ? 2.4 : 2.9;
        double marginX = count >= 9 ? 0.85 : 1.1;

        for (int i = 0; i < count; i++)
        {
            var cBar = new Border
            {
                Width = compactW,
                Height = 3,
                CornerRadius = new CornerRadius(compactW / 2.0),
                Margin = new Thickness(marginX, 0, marginX, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _compactEqBars.Add(cBar);
            CompactEqPanel.Children.Add(cBar);

            var eBar = new Border
            {
                Width = expandedW,
                Height = 3,
                CornerRadius = new CornerRadius(expandedW / 2.0),
                Margin = new Thickness(marginX + 0.15, 0, marginX + 0.15, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _expandedEqBars.Add(eBar);
            ExpandedEqPanel.Children.Add(eBar);
        }

        UpdateBarColors();
    }

    public void ResetToTopCenter()
    {
        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2.0;
        Top = 2;
        _settings.SavedLeft = Left;
        _settings.SavedTop = Top;
        SettingsService.Save(_settings);
    }

    private void RestoreSavedOrDefaultPosition()
    {
        if (_settings.SavedLeft.HasValue && _settings.SavedTop.HasValue)
        {
            double minX = SystemParameters.VirtualScreenLeft - Width / 2.0 + 40;
            double maxX = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - Width / 2.0 - 40;
            double minY = SystemParameters.VirtualScreenTop;
            double maxY = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 50;
            Left = Math.Clamp(_settings.SavedLeft.Value, minX, maxX);
            Top = Math.Clamp(_settings.SavedTop.Value, minY, maxY);
            return;
        }

        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2.0;
        Top = 2;
    }

    public void SetManuallyHidden(bool hidden)
    {
        _isManuallyHidden = hidden;
        Visibility = hidden ? Visibility.Hidden : Visibility.Visible;
        if (!hidden) NativeWindowHelper.EnforceTopmost(this);
    }

    public void CycleMediaSession() => _ = _mediaService.CycleSessionAsync();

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
            if ((DateTime.UtcNow - _lastMediaActiveAt).TotalSeconds < 25) return true;
        }

        if (_fallbackAudioApp != null && (DateTime.UtcNow - _lastAudioPeakAt).TotalSeconds < 3.5)
            return true;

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
        // Keep 100% of UI thread dedicated to buttery-smooth Win32 dragging while moving the window
        if (_isDragging) return;

        UpdateRoundedClip();

        float rawPeak = _audioService.GetMasterPeak();
        bool isPlayingAudio = (!_cachedMasterMuted && rawPeak > 0.002f)
                              || (!_cachedMasterMuted && _spectrumService.IsReceivingAudio);
        if (isPlayingAudio) _lastAudioPeakAt = DateTime.UtcNow;

        bool needFast = isPlayingAudio || _isHovered || _isDragging
                        || (_latestSmtc.HasSession && _latestSmtc.IsPlaying)
                        || DateTime.UtcNow < _pomoFlashUntilUtc;
        SetTimerHighFreq(needFast);

        // Non-SMTC audio fallback (games, Folia, Discord, web audio without MediaSession)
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

        // Real multi-band FFT spectrum
        double[] bands = _spectrumService.SampleSpectrum(
            _cachedMasterVol,
            _cachedMasterMuted,
            _settings.VisualizerStyle,
            _settings.VisualizerSensitivity);

        double avg = 0;
        for (int i = 0; i < bands.Length; i++) avg += bands[i];
        avg /= Math.Max(1, bands.Length);
        _smoothedPeak = _smoothedPeak * 0.65 + avg * 0.35;

        if (_settings.VisualizerColorMode == "Rainbow" && isPlayingAudio)
        {
            _rainbowPhase = (_rainbowPhase + 2.4) % 360.0;
            UpdateBarColors();
        }

        if (_currentState == IslandVisualState.CompactAudio || (_currentState == IslandVisualState.Expanded && _activeTab == 0))
        {
            UpdateEqualizerBars(_compactEqBars, 14.0, bands);
            UpdateEqualizerBars(_expandedEqBars, 18.0, bands);
        }

        UpdateReactiveBorder(isPlayingAudio);

        if (_currentState == IslandVisualState.Expanded && _activeTab == 0 && HasActiveAudioOrMedia())
        {
            UpdateProgressBar();
        }
    }

    private void UpdateReactiveBorder(bool isPlayingAudio)
    {
        if (DateTime.UtcNow < _pomoFlashUntilUtc)
        {
            double pulse = 0.5 + 0.5 * Math.Sin(DateTime.UtcNow.Millisecond * 0.025);
            byte a = (byte)(120 + 135 * pulse);
            _borderBrush.Color = Color.FromArgb(a, 251, 113, 133);
            return;
        }

        if (_isExternalFileDragging)
        {
            _borderBrush.Color = Color.FromArgb(230, 96, 165, 250);
            return;
        }

        if (_settings.BassGlowBorder && isPlayingAudio)
        {
            double punch = _spectrumService.SubBassPunch;
            Color accent = GetEffectiveAccentColor();
            byte a = (byte)Math.Clamp(58 + punch * 185, 58, 245);
            byte r = (byte)Math.Clamp(255 * (1 - punch) + accent.R * punch, 0, 255);
            byte g = (byte)Math.Clamp(255 * (1 - punch) + accent.G * punch, 0, 255);
            byte b = (byte)Math.Clamp(255 * (1 - punch) + accent.B * punch, 0, 255);
            _borderBrush.Color = Color.FromArgb(a, r, g, b);
        }
        else
        {
            _borderBrush.Color = Color.FromArgb(56, 255, 255, 255);
        }
    }

    private void UpdateRoundedClip(bool force = false)
    {
        double w = IslandShell.ActualWidth;
        double h = IslandShell.ActualHeight;
        if (w <= 2 || h <= 2) return;
        if (!force && Math.Abs(w - _lastClipW) < 0.25 && Math.Abs(h - _lastClipH) < 0.25) return;

        _lastClipW = w;
        _lastClipH = h;

        double maxR = Math.Clamp(_settings.CornerRadiusMax, 12.0, 36.0);
        double r = Math.Min(h / 2.0, maxR);
        IslandShell.CornerRadius = new CornerRadius(r);

        double iw = IslandContentGrid.ActualWidth > 0 ? IslandContentGrid.ActualWidth : Math.Max(0, w - 2.4);
        double ih = IslandContentGrid.ActualHeight > 0 ? IslandContentGrid.ActualHeight : Math.Max(0, h - 2.4);
        double ir = Math.Max(0, r - 1.2);
        IslandClipGeometry.Rect = new Rect(0, 0, iw, ih);
        IslandClipGeometry.RadiusX = ir;
        IslandClipGeometry.RadiusY = ir;
    }

    private static void UpdateEqualizerBars(List<Border> bars, double maxHeight, double[] bands)
    {
        int n = Math.Min(bars.Count, bands.Length);
        for (int i = 0; i < n; i++)
        {
            double level = Math.Clamp(bands[i], 0.0, 1.0);
            bars[i].Height = Math.Clamp(3.0 + (maxHeight - 3.0) * level, 3.0, maxHeight);
        }
    }

    private Color GetEffectiveAccentColor()
    {
        if (_settings.VisualizerColorMode == "Custom")
        {
            return ParseHexColor(_settings.CustomAccentHex, Color.FromRgb(96, 165, 250));
        }
        if (_settings.VisualizerColorMode == "Rainbow")
        {
            return HsvToRgb(_rainbowPhase, 0.78, 1.0);
        }
        return _artworkAccent;
    }

    private void UpdateBarColors()
    {
        Color accent = GetEffectiveAccentColor();
        GlowColorStop.Color = Color.FromArgb(68, accent.R, accent.G, accent.B);

        if (_settings.VisualizerColorMode == "Rainbow")
        {
            for (int i = 0; i < _compactEqBars.Count; i++)
            {
                double hue = (_rainbowPhase + i * (300.0 / Math.Max(1, _compactEqBars.Count))) % 360.0;
                var b = new SolidColorBrush(HsvToRgb(hue, 0.78, 1.0));
                b.Freeze();
                _compactEqBars[i].Background = b;
                if (i < _expandedEqBars.Count) _expandedEqBars[i].Background = b;
            }
            return;
        }

        var solid = new SolidColorBrush(accent);
        solid.Freeze();
        foreach (var bar in _compactEqBars) bar.Background = solid;
        foreach (var bar in _expandedEqBars) bar.Background = solid;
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

            if (_latestSmtc.Thumbnail != null)
            {
                CompactArtImage.Source = _latestSmtc.Thumbnail;
                CompactArtImage.Visibility = Visibility.Visible;
                CompactArtFallback.Visibility = Visibility.Collapsed;

                ExpandedArtImage.Source = _latestSmtc.Thumbnail;
                ExpandedArtImage.Visibility = Visibility.Visible;
                ExpandedArtFallback.Visibility = Visibility.Collapsed;
            }
            else
            {
                CompactArtImage.Visibility = Visibility.Collapsed;
                CompactArtFallback.Visibility = Visibility.Visible;
                ExpandedArtImage.Visibility = Visibility.Collapsed;
                ExpandedArtFallback.Visibility = Visibility.Visible;
            }

            _artworkAccent = _latestSmtc.AccentColor;
            UpdateBarColors();

            PlayIconPath.Visibility = _latestSmtc.IsPlaying ? Visibility.Collapsed : Visibility.Visible;
            PauseIconPath.Visibility = _latestSmtc.IsPlaying ? Visibility.Visible : Visibility.Collapsed;
            PlaybackStatusHint.Text = _latestSmtc.IsPlaying ? "Đang phát" : "Tạm dừng";

            PrevButton.IsEnabled = _latestSmtc.CanPrevious;
            NextButton.IsEnabled = _latestSmtc.CanNext;
            PlayPauseButton.IsEnabled = true;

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

            _artworkAccent = Color.FromRgb(90, 230, 175);
            UpdateBarColors();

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
        else
        {
            _artworkAccent = ParseHexColor(_settings.CustomAccentHex, Color.FromRgb(96, 165, 250));
            UpdateBarColors();
        }

        RefreshBackdropSourceAndOpacity();
        UpdateExpandedTabPanels();
    }

    private void RefreshBackdropSourceAndOpacity()
    {
        bool hasMediaArt = HasActiveAudioOrMedia() && _latestSmtc.HasSession && _latestSmtc.Thumbnail != null;
        ImageSource? desired = null;

        if (hasMediaArt)
        {
            desired = _latestSmtc.Thumbnail;
        }
        else if (_settings.ShowIdleWallpaper && _idleWallpaperImage != null)
        {
            desired = _idleWallpaperImage;
        }

        if (!ReferenceEquals(BackdropArtImage.Source, desired))
        {
            BackdropArtImage.Source = desired;
        }

        double maxOp = Math.Clamp(_settings.BackdropOpacity, 0.0, 1.0);
        double targetOp = desired == null ? 0.0 : _currentState switch
        {
            IslandVisualState.Expanded => maxOp,
            IslandVisualState.CompactAudio => maxOp * 0.62,
            IslandVisualState.IdlePill => _settings.ShowIdleWallpaper && !hasMediaArt ? maxOp * 0.55 : 0.0,
            _ => 0.0
        };

        ArtworkBackdropLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(targetOp, TimeSpan.FromMilliseconds(260)));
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
        bool wantExpanded = _isHovered || _isPinnedOpen || _isExternalFileDragging;

        IslandVisualState next = wantExpanded
            ? IslandVisualState.Expanded
            : hasMedia
                ? IslandVisualState.CompactAudio
                : IslandVisualState.IdlePill;

        if (next == _currentState)
        {
            UpdateExpandedTabPanels();
            return;
        }

        _currentState = next;
        ApplyActiveViewVisibility();
        AnimateToCurrentStateSize(isExpanding: wantExpanded);
        RefreshBackdropSourceAndOpacity();
    }

    private void AnimateToCurrentStateSize(bool isExpanding)
    {
        double s = _settings.GetScaleFactor();
        double targetW, targetH, targetGlow;

        switch (_currentState)
        {
            case IslandVisualState.IdlePill:
                targetW = (_pomoRunning ? 216 : 178) * s;
                targetH = 32 * s;
                targetGlow = 0.08;
                break;
            case IslandVisualState.CompactAudio:
                targetW = (_pomoRunning ? 305 : 268) * s;
                targetH = 36 * s;
                targetGlow = 0.16;
                break;
            case IslandVisualState.Expanded:
            default:
                targetW = 428 * s;
                targetH = 204 * s;
                targetGlow = 0.85;
                break;
        }

        var duration = TimeSpan.FromMilliseconds(isExpanding ? 310 : 240);
        IEasingFunction ease = isExpanding
            ? new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.20 }
            : new CubicEase { EasingMode = EasingMode.EaseOut };

        IslandShell.BeginAnimation(WidthProperty, new DoubleAnimation(targetW, duration) { EasingFunction = ease });
        IslandShell.BeginAnimation(HeightProperty, new DoubleAnimation(targetH, duration) { EasingFunction = ease });
        AmbientGlowLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(targetGlow, TimeSpan.FromMilliseconds(260)));
    }

    private void ApplyActiveViewVisibility()
    {
        bool showVolHud = _isVolumeHudVisible && (_currentState is IslandVisualState.IdlePill or IslandVisualState.CompactAudio);

        VolumeHudView.Visibility = showVolHud ? Visibility.Visible : Visibility.Collapsed;
        IdlePillView.Visibility = !showVolHud && _currentState == IslandVisualState.IdlePill ? Visibility.Visible : Visibility.Collapsed;
        CompactAudioView.Visibility = !showVolHud && _currentState == IslandVisualState.CompactAudio ? Visibility.Visible : Visibility.Collapsed;
        ExpandedShellView.Visibility = _currentState == IslandVisualState.Expanded ? Visibility.Visible : Visibility.Collapsed;

        if (_currentState == IslandVisualState.Expanded)
        {
            UpdateExpandedTabPanels();
        }
    }

    private void SelectTab(int tabIndex, bool animate = false)
    {
        int clamped = Math.Clamp(tabIndex, 0, 3);
        bool changed = clamped != _activeTab;
        _activeTab = clamped;

        var activeBg = new SolidColorBrush(Color.FromArgb(54, 255, 255, 255));
        activeBg.Freeze();
        var activeFg = System.Windows.Media.Brushes.White;
        var inactiveBg = System.Windows.Media.Brushes.Transparent;
        var inactiveFg = new SolidColorBrush(Color.FromArgb(172, 255, 255, 255));
        inactiveFg.Freeze();

        System.Windows.Controls.Button[] tabs = { TabMusicBtn, TabShelfBtn, TabPomodoroBtn, TabSystemBtn };
        for (int i = 0; i < tabs.Length; i++)
        {
            tabs[i].Background = i == _activeTab ? activeBg : inactiveBg;
            tabs[i].Foreground = i == _activeTab ? activeFg : inactiveFg;
        }

        UpdateExpandedTabPanels();

        if (animate && changed)
        {
            UIElement activePanel = _activeTab switch
            {
                0 => HasActiveAudioOrMedia() ? ExpandedMediaContent : ExpandedIdleContent,
                1 => ExpandedShelfContent,
                2 => ExpandedPomodoroContent,
                _ => ExpandedSystemContent
            };
            AnimateTabEntrance(activePanel);
        }

        if (_activeTab == 3)
        {
            UpdateSystemMonitorUiAsync();
        }
    }

    private static void AnimateTabEntrance(UIElement panel)
    {
        var tt = new TranslateTransform(0, 5);
        panel.RenderTransform = tt;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        panel.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(5.0, 0.0, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
    }

    private void UpdateExpandedTabPanels()
    {
        bool hasMedia = HasActiveAudioOrMedia();
        ExpandedMediaContent.Visibility = (_activeTab == 0 && hasMedia) ? Visibility.Visible : Visibility.Collapsed;
        ExpandedIdleContent.Visibility = (_activeTab == 0 && !hasMedia) ? Visibility.Visible : Visibility.Collapsed;
        ExpandedShelfContent.Visibility = _activeTab == 1 ? Visibility.Visible : Visibility.Collapsed;
        ExpandedPomodoroContent.Visibility = _activeTab == 2 ? Visibility.Visible : Visibility.Collapsed;
        ExpandedSystemContent.Visibility = _activeTab == 3 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSlowTick(object? sender, EventArgs e)
    {
        UpdateClockAndBattery();
        UpdateVolumeDisplay();
        TickPomodoro();

        if (_currentState == IslandVisualState.Expanded && _activeTab == 3)
        {
            UpdateSystemMonitorUiAsync();
        }

        if (!_isManuallyHidden)
        {
            if (_settings.AutoHideOnFullscreen && NativeWindowHelper.IsForegroundFullscreen(this))
            {
                if (Visibility == Visibility.Visible) Visibility = Visibility.Hidden;
            }
            else
            {
                if (Visibility != Visibility.Visible) Visibility = Visibility.Visible;
                NativeWindowHelper.EnforceTopmost(this);
            }
        }

        EvaluateVisualState();

        _slowTickCounter++;
        if (_slowTickCounter >= 5)
        {
            _slowTickCounter = 0;
            _ = _mediaService.RefreshAsync();
        }
    }

    // ==================== POMODORO TIMER ====================

    private void TickPomodoro()
    {
        if (!_pomoRunning) return;

        if (_pomoRemainingSeconds > 0)
        {
            _pomoRemainingSeconds--;
        }

        if (_pomoRemainingSeconds <= 0)
        {
            _pomoRunning = false;
            _pomoFlashUntilUtc = DateTime.UtcNow.AddSeconds(4);
            try { SystemSounds.Asterisk.Play(); } catch { }

            // Auto-switch between Focus and Break
            _pomoIsBreak = !_pomoIsBreak;
            int nextMin = _pomoIsBreak
                ? Math.Max(1, _settings.PomodoroBreakMinutes)
                : Math.Max(1, _settings.PomodoroFocusMinutes);
            _pomoTotalSeconds = nextMin * 60;
            _pomoRemainingSeconds = _pomoTotalSeconds;
        }

        UpdatePomodoroUi();
    }

    private void UpdatePomodoroUi()
    {
        string clock = $"{_pomoRemainingSeconds / 60:D2}:{_pomoRemainingSeconds % 60:D2}";
        PomoTimeDisplay.Text = clock;
        IdlePomodoroText.Text = clock;
        CompactPomodoroText.Text = clock;

        IdlePomodoroBadge.Visibility = _pomoRunning ? Visibility.Visible : Visibility.Collapsed;
        CompactPomodoroBadge.Visibility = _pomoRunning ? Visibility.Visible : Visibility.Collapsed;

        TabPomodoroBtn.Content = _pomoRunning ? $"Học ({clock})" : "Học bài";
        PomoStartPauseText.Text = _pomoRunning ? "Tạm dừng" : "Bắt đầu";

        if (_pomoIsBreak)
        {
            PomoPhaseText.Text = "Nghỉ giải lao";
            PomoPhaseText.Foreground = new SolidColorBrush(Color.FromRgb(110, 231, 183));
            PomoPhaseBadge.Background = new SolidColorBrush(Color.FromArgb(44, 52, 211, 153));
            PomoProgressFill.Background = new SolidColorBrush(Color.FromRgb(52, 211, 153));
        }
        else
        {
            PomoPhaseText.Text = "Tập trung học bài";
            PomoPhaseText.Foreground = new SolidColorBrush(Color.FromRgb(147, 197, 253));
            PomoPhaseBadge.Background = new SolidColorBrush(Color.FromArgb(44, 96, 165, 250));
            PomoProgressFill.Background = new SolidColorBrush(Color.FromRgb(96, 165, 250));
        }

        double ratio = _pomoTotalSeconds > 0
            ? Math.Clamp(1.0 - (double)_pomoRemainingSeconds / _pomoTotalSeconds, 0.0, 1.0)
            : 0;
        double maxW = ExpandedPomodoroContent.ActualWidth > 0 ? ExpandedPomodoroContent.ActualWidth : 380;
        PomoProgressFill.Width = maxW * ratio;
    }

    private void PomoStartPauseBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _pomoRunning = !_pomoRunning;
        UpdatePomodoroUi();
        if (_currentState != IslandVisualState.Expanded) AnimateToCurrentStateSize(false);
    }

    private void PomoResetBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _pomoRunning = false;
        _pomoRemainingSeconds = _pomoTotalSeconds;
        UpdatePomodoroUi();
    }

    private void PomoPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string tag) return;
        var parts = tag.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[1], out int mins)) return;

        _pomoRunning = false;
        _pomoIsBreak = parts[0] == "break";
        _pomoTotalSeconds = mins * 60;
        _pomoRemainingSeconds = _pomoTotalSeconds;
        UpdatePomodoroUi();
    }

    // ==================== FILE SHELF (DRAG IN & DRAG OUT) ====================

    private void Window_PreviewDragEnter(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            e.Handled = true;
            _isExternalFileDragging = true;
            _collapseDelayTimer.Stop();
            SelectTab(1);
            EvaluateVisualState();
            ShelfDropZone.BorderBrush = new SolidColorBrush(Color.FromRgb(96, 165, 250));
            ShelfDropLabel.Text = "Thả file vào ngay để lưu tạm!";
        }
    }

    private void Window_PreviewDragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void Window_PreviewDragLeave(object sender, System.Windows.DragEventArgs e)
    {
        _isExternalFileDragging = false;
        ShelfDropZone.BorderBrush = new SolidColorBrush(Color.FromArgb(56, 255, 255, 255));
        ShelfDropLabel.Text = "Kéo thả ảnh, PDF, tài liệu vào đây để giữ tạm";
    }

    private void Window_PreviewDrop(object sender, System.Windows.DragEventArgs e)
    {
        _isExternalFileDragging = false;
        ShelfDropZone.BorderBrush = new SolidColorBrush(Color.FromArgb(56, 255, 255, 255));
        ShelfDropLabel.Text = "Kéo thả ảnh, PDF, tài liệu vào đây để giữ tạm";

        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        e.Handled = true;

        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] dropped)
        {
            AddFilesToShelf(dropped);
        }
    }

    private void AddFilesToShelf(IEnumerable<string> paths)
    {
        bool changed = false;
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p) || (!File.Exists(p) && !Directory.Exists(p))) continue;
            if (!_settings.ShelfFiles.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase)))
            {
                _settings.ShelfFiles.Insert(0, p);
                changed = true;
            }
        }

        if (_settings.ShelfFiles.Count > 20)
            _settings.ShelfFiles = _settings.ShelfFiles.Take(20).ToList();

        if (changed)
        {
            SettingsService.Save(_settings);
            RebuildShelfUi();
        }
    }

    private void RebuildShelfUi()
    {
        ShelfItemsPanel.Children.Clear();
        int count = _settings.ShelfFiles.Count;

        TabShelfBtn.Content = count > 0 ? $"File ({count})" : "File";
        ShelfCountHint.Text = count > 0 ? $"{count} file đang giữ (kéo ra ngoài để thả vào app khác)" : "0 file đang giữ tạm";
        ShelfEmptyHint.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShelfScrollViewer.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShelfClearBtn.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var filePath in _settings.ShelfFiles)
        {
            ShelfItemsPanel.Children.Add(CreateShelfTile(filePath));
        }
    }

    private UIElement CreateShelfTile(string filePath)
    {
        string name = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(name)) name = filePath;

        var tile = new Border
        {
            Width = 76,
            Height = 76,
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(5),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = $"{filePath}\n(Kéo ra ngoài để thả • Double-click để mở)"
        };

        var root = new Grid();

        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };

        var iconImg = new System.Windows.Controls.Image
        {
            Width = 34,
            Height = 34,
            Stretch = Stretch.Uniform,
            Source = LoadFilePreviewOrIcon(filePath),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };
        RenderOptions.SetBitmapScalingMode(iconImg, BitmapScalingMode.HighQuality);

        var label = new TextBlock
        {
            Text = name,
            Foreground = new SolidColorBrush(Color.FromArgb(230, 255, 255, 255)),
            FontSize = 9.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 64,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Margin = new Thickness(0, 5, 0, 0)
        };

        stack.Children.Add(iconImg);
        stack.Children.Add(label);
        root.Children.Add(stack);

        // Quick remove X badge
        var removeBtn = new System.Windows.Controls.Button
        {
            Content = "×",
            Width = 17,
            Height = 17,
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -3, -3, 0),
            Style = (Style)System.Windows.Application.Current.Resources["IslandIconButton"],
            Background = new SolidColorBrush(Color.FromArgb(145, 20, 20, 26)),
            ToolTip = "Gỡ khỏi ngăn kéo"
        };
        removeBtn.Click += (_, args) =>
        {
            args.Handled = true;
            _settings.ShelfFiles.Remove(filePath);
            SettingsService.Save(_settings);
            RebuildShelfUi();
        };
        root.Children.Add(removeBtn);

        tile.Child = root;

        tile.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ClickCount == 2)
            {
                args.Handled = true;
                try { Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true }); } catch { }
                return;
            }
            _shelfDragStart = args.GetPosition(tile);
            _shelfDragFilePath = filePath;
            args.Handled = true;
        };

        tile.MouseMove += (_, args) =>
        {
            if (args.LeftButton != MouseButtonState.Pressed || _shelfDragFilePath != filePath) return;
            var pos = args.GetPosition(tile);
            if (Math.Abs(pos.X - _shelfDragStart.X) > 6 || Math.Abs(pos.Y - _shelfDragStart.Y) > 6)
            {
                _shelfDragFilePath = null;
                try
                {
                    var dataObj = new System.Windows.DataObject(System.Windows.DataFormats.FileDrop, new[] { filePath });
                    DragDrop.DoDragDrop(tile, dataObj, System.Windows.DragDropEffects.Copy | System.Windows.DragDropEffects.Move);
                }
                catch { }
            }
        };

        return tile;
    }

    private static ImageSource? LoadFilePreviewOrIcon(string filePath)
    {
        try
        {
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (File.Exists(filePath) && ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp")
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 68;
                bmp.UriSource = new Uri(filePath, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }

            if (File.Exists(filePath))
            {
                using var ico = System.Drawing.Icon.ExtractAssociatedIcon(filePath);
                if (ico != null)
                {
                    var src = Imaging.CreateBitmapSourceFromHIcon(ico.Handle, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(36, 36));
                    src.Freeze();
                    return src;
                }
            }
        }
        catch { }

        return null;
    }

    private void ShelfAddBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Chọn file muốn giữ tạm trên Dynamic Island",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
        {
            AddFilesToShelf(dlg.FileNames);
        }
    }

    private void ShelfClearBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _settings.ShelfFiles.Clear();
        SettingsService.Save(_settings);
        RebuildShelfUi();
    }

    // ==================== SYSTEM MONITOR (NON-BLOCKING ASYNC) ====================

    private async void UpdateSystemMonitorUiAsync()
    {
        if (_isSamplingSystem) return;
        _isSamplingSystem = true;
        try
        {
            var stats = await Task.Run(() => _systemMonitor.Sample());
            SysCpuText.Text = $"{stats.CpuPercent:F0}%";
            SysRamText.Text = $"{stats.RamUsedGb:F1} / {stats.RamTotalGb:F0} GB";
            SysNetDownText.Text = $"↓ {SystemMonitorService.FormatSpeed(stats.DownloadBytesPerSec)}";
            SysNetUpText.Text = $"↑ {SystemMonitorService.FormatSpeed(stats.UploadBytesPerSec)}";

            double barMax = 158.0 * _settings.GetScaleFactor();
            SysCpuBar.Width = Math.Max(4, barMax * (stats.CpuPercent / 100.0));
            SysRamBar.Width = Math.Max(4, barMax * (stats.RamPercent / 100.0));

            try
            {
                var power = Forms.SystemInformation.PowerStatus;
                if (power.BatteryChargeStatus != Forms.BatteryChargeStatus.NoSystemBattery)
                {
                    int pct = (int)Math.Round(power.BatteryLifePercent * 100);
                    string status = power.PowerLineStatus == Forms.PowerLineStatus.Online ? "Đang sạc" : "Dùng pin";
                    SysPowerText.Text = $"{pct}% • {status}";
                }
                else
                {
                    SysPowerText.Text = "Nguồn AC (Desktop)";
                }
            }
            catch { }
        }
        finally
        {
            _isSamplingSystem = false;
        }
    }

    // ==================== CLOCK, BATTERY & VOLUME ====================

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

        double idleTrackW = IdleVolTrack.ActualWidth > 0 ? IdleVolTrack.ActualWidth : 280;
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

    // ==================== INTERACTION & DRAG-TO-MOVE ====================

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

    private void IslandShell_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep)
        {
            if (FindParent<System.Windows.Controls.Button>(dep) != null) return;
            if (IsInsideElement(dep, TabNavCapsule)
                || IsInsideElement(dep, SeekBarContainer)
                || IsInsideElement(dep, IdleVolTrack)
                || IsInsideElement(dep, ShelfItemsPanel))
            {
                return;
            }
        }

        if (_settings.LockPosition) return;

        if (_windowHandle == IntPtr.Zero)
            _windowHandle = new WindowInteropHelper(this).Handle;

        NativeWindowHelper.GetCursorPos(out _dragStartCursorPx);
        if (NativeWindowHelper.GetWindowRect(_windowHandle, out var rect))
        {
            _dragStartWinX = rect.Left;
            _dragStartWinY = rect.Top;
            _dragWinWidthPx = rect.Right - rect.Left;
        }

        _isPointerDown = true;
        _isDragging = false;
        IslandShell.CaptureMouse();
    }

    private void IslandShell_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isPointerDown || e.LeftButton != MouseButtonState.Pressed) return;

        NativeWindowHelper.GetCursorPos(out var curPx);
        int dx = curPx.X - _dragStartCursorPx.X;
        int dy = curPx.Y - _dragStartCursorPx.Y;

        if (!_isDragging && (Math.Abs(dx) > 3 || Math.Abs(dy) > 3))
        {
            _isDragging = true;
            IslandShell.Cursor = System.Windows.Input.Cursors.SizeAll;
        }

        if (_isDragging)
        {
            var vs = Forms.SystemInformation.VirtualScreen;
            int minX = vs.Left - _dragWinWidthPx / 2 + 50;
            int maxX = vs.Right - _dragWinWidthPx / 2 - 50;
            int minY = vs.Top;
            int maxY = vs.Bottom - 60;

            int nextX = Math.Clamp(_dragStartWinX + dx, minX, maxX);
            int nextY = Math.Clamp(_dragStartWinY + dy, minY, maxY);
            NativeWindowHelper.MoveWindowDirect(_windowHandle, nextX, nextY);
        }
    }

    private void IslandShell_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool wasDragging = _isDragging;
        _isPointerDown = false;
        _isDragging = false;
        IslandShell.Cursor = System.Windows.Input.Cursors.Arrow;
        if (IslandShell.IsMouseCaptured) IslandShell.ReleaseMouseCapture();

        if (wasDragging)
        {
            if (NativeWindowHelper.GetWindowRect(_windowHandle, out var rect))
            {
                var source = PresentationSource.FromVisual(this);
                if (source?.CompositionTarget != null)
                {
                    var m = source.CompositionTarget.TransformFromDevice;
                    Left = rect.Left * m.M11;
                    Top = rect.Top * m.M22;
                }
            }
            _settings.SavedLeft = Left;
            _settings.SavedTop = Top;
            SettingsService.Save(_settings);
            return;
        }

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

    private void IslandShell_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Let Shelf horizontal scroll work naturally when on File tab
        if (_currentState == IslandVisualState.Expanded && _activeTab == 1 && _settings.ShelfFiles.Count > 0)
            return;

        float delta = e.Delta > 0 ? 0.04f : -0.04f;
        _audioService.AdjustMasterVolume(delta);
        ShowVolumeHudBriefly();
        e.Handled = true;
    }

    private void TabButton_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is System.Windows.Controls.Button btn && int.TryParse(btn.Tag?.ToString(), out int idx))
        {
            SelectTab(idx, animate: true);
        }
    }

    private void SettingsGearBtn_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenSettingsRequested?.Invoke();
    }

    private void PrevButton_Click(object sender, RoutedEventArgs e) { e.Handled = true; _ = _mediaService.SkipPreviousAsync(); }
    private void PlayPauseButton_Click(object sender, RoutedEventArgs e) { e.Handled = true; _ = _mediaService.TogglePlayPauseAsync(); }
    private void NextButton_Click(object sender, RoutedEventArgs e) { e.Handled = true; _ = _mediaService.SkipNextAsync(); }
    private void SessionSwitchButton_Click(object sender, RoutedEventArgs e) { e.Handled = true; _ = _mediaService.CycleSessionAsync(); }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _audioService.ToggleMute();
        ShowVolumeHudBriefly();
    }

    private void SeekBarContainer_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!_latestSmtc.HasSession || !_latestSmtc.CanSeek || _latestSmtc.Duration <= TimeSpan.Zero) return;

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

    // ==================== HELPERS ====================

    private static Color ParseHexColor(string? hex, Color fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex) && System.Windows.Media.ColorConverter.ConvertFromString(hex.Trim()) is Color c)
                return c;
        }
        catch { }
        return fallback;
    }

    private static Color HsvToRgb(double h, double s, double v)
    {
        double c = v * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = v - c;
        double r1 = 0, g1 = 0, b1 = 0;

        if (h < 60) { r1 = c; g1 = x; }
        else if (h < 120) { r1 = x; g1 = c; }
        else if (h < 180) { g1 = c; b1 = x; }
        else if (h < 240) { g1 = x; b1 = c; }
        else if (h < 300) { r1 = x; b1 = c; }
        else { r1 = c; b1 = x; }

        return Color.FromRgb(
            (byte)Math.Clamp((r1 + m) * 255, 0, 255),
            (byte)Math.Clamp((g1 + m) * 255, 0, 255),
            (byte)Math.Clamp((b1 + m) * 255, 0, 255));
    }

    private static string FormatDuration(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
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
