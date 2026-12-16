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
using Microsoft.Win32;
using WindowsDynamicIsland.Models;
using WindowsDynamicIsland.Services;
using Color = System.Windows.Media.Color;
using Forms = System.Windows.Forms;

namespace WindowsDynamicIsland;

public partial class MainWindow : Window
{
    private enum IslandVisualState
    {
        Tucked,
        IdlePill,
        CompactAudio,
        Expanded
    }

    private static readonly SolidColorBrush LyricActiveBrush = CreateFrozenBrush(Color.FromArgb(245, 255, 255, 255));
    private static readonly SolidColorBrush LyricDimBrush = CreateFrozenBrush(Color.FromArgb(148, 255, 255, 255));
    private static readonly SolidColorBrush LyricToastBrush = CreateFrozenBrush(Color.FromRgb(48, 209, 88));

    // Apple Intelligence Aurora Spectrum Stops (Cyan -> Blue -> Indigo -> Purple -> Pink -> Amber)
    private static readonly Color[] AuroraPalette =
    {
        Color.FromRgb(100, 210, 255),
        Color.FromRgb(10, 132, 255),
        Color.FromRgb(94, 92, 230),
        Color.FromRgb(191, 90, 242),
        Color.FromRgb(255, 55, 95),
        Color.FromRgb(255, 159, 10)
    };

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private readonly MediaSessionService _mediaService = new();
    private readonly CoreAudioService _audioService = new();
    private readonly AudioSpectrumService _spectrumService = new();
    private readonly SystemMonitorService _systemMonitor = new();
    private readonly LyricsService _lyricsService = new();
    private readonly WeatherService _weatherService = new();
    private readonly ClipboardHistoryService _clipboardService = new();
    private readonly YouTubeThumbnailService _youtubeThumb = new();
    private readonly NotificationListenerService _notificationService = new();
    private readonly PrivacyIndicatorService _privacyService = new();
    private readonly BluetoothAudioService _bluetoothService = new();
    private readonly DownloadWatcherService _downloadService = new();
    private readonly ScheduleService _scheduleService = new();
    private readonly GeminiService _geminiService = new();

    // v4.4 Live Activities state
    private bool _isDownloadHudActive;
    private DateTime _downloadDoneUntilUtc = DateTime.MinValue;
    private string? _lastCompletedDownload;
    private readonly HashSet<string> _remindedScheduleKeys = new();
    private string _scheduleKind = "Class";
    private CancellationTokenSource? _aiCts;
    private string _lastAiAnswer = "";

    private readonly DispatcherTimer _animTimer;
    private readonly DispatcherTimer _collapseDelayTimer;
    private readonly DispatcherTimer _volumeHudTimer;
    private readonly DispatcherTimer _systemHudTimer;
    private readonly DispatcherTimer _notifHudTimer;
    private readonly DispatcherTimer _noteSaveTimer;
    private readonly DispatcherTimer _noteIdleCollapseTimer;
    private readonly DispatcherTimer _trackLookupTimer;
    private readonly DispatcherTimer _slowTimer;

    private AppSettings _settings;
    private MediaSnapshot _latestSmtc = new();
    private ActiveAudioAppInfo? _fallbackAudioApp;
    private BitmapImage? _idleWallpaperImage;
    private string _loadedIdleWallpaperPath = "";
    private bool _idleWallpaperIsVideo;
    private bool _isVideoPlaying;
    private DateTime _videoPausedAtUtc = DateTime.MinValue;
    private DateTime _lastWorkingSetTrimUtc = DateTime.MinValue;
    private SolidColorBrush? _tuckedBrush;
    private BitmapSource? _youtubeHdBackdrop;
    private string _youtubeHdTrackKey = "";

    // Live Lyrics state
    private string _lastLyricsTrackKey = "";
    private LyricsResult? _currentLyrics;
    private string _lastDisplayedLyric = "";
    private readonly Dictionary<string, double> _perTrackLyricOffsets = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lyricSyncToastUntilUtc = DateTime.MinValue;
    private string _lyricSyncToastText = "";

    // Visual & interaction state
    private IslandVisualState _currentState = IslandVisualState.IdlePill;
    private int _activeTab; // 0 = Nhạc, 1 = File, 2 = Học, 3 = Ghi chú, 4 = Máy
    private bool _isHovered;
    private bool _isPinnedOpen;
    private bool _isEditingNote;
    private bool _noteTypedSinceFocus;
    private bool _isExternalFileDragging;
    private bool _isVolumeHudVisible;
    private bool _isSystemHudVisible;
    private bool _isNotifHudVisible;
    private Color _systemHudBorderColor = Color.FromRgb(48, 209, 88);
    private Color _notifBorderColor = Color.FromRgb(56, 189, 248);
    private int _unreadNotifCount;
    private int _lastTabBeforeNotif;
    private int _sampleNotifIndex;
    private bool _isManuallyHidden;
    private bool _isManuallyTucked;
    private bool _isTopBrowserActive;
    private bool _isAltClickThrough;
    private double _lastBeatPunch;
    private int _beatSwingDir = 1;
    private DateTime _lastMediaActiveAt = DateTime.MinValue;
    private DateTime _lastAudioPeakAt = DateTime.MinValue;
    private double _smoothedPeak;
    private double _rainbowPhase;
    private double _auroraAngle;
    private double _motionPhase;
    private double _artAngleCurrent;
    private double _artScaleCurrent = 1.0;
    private double _artBobCurrent;
    private Color _artworkAccent = Color.FromRgb(96, 165, 250);
    private double _lastClipW = -1;
    private double _lastClipH = -1;

    // Hardware volume / power change tracking for System Live Activities HUD
    private float _cachedMasterVol = -1f;
    private bool _cachedMasterMuted;
    private bool? _lastPowerOnline;
    private bool _lowBatteryAlertShown;
    private int _slowTickCounter;
    private int _animTickCounter;
    private bool _isHighFreqTimer = true;
    private bool _isSamplingSystem;

    // Dynamic 5 / 7 / 9 FFT bars (ScaleTransform avoids per-frame WPF Measure/Arrange layout thrashing!)
    private readonly List<Border> _compactEqBars = new();
    private readonly List<Border> _expandedEqBars = new();
    private readonly List<ScaleTransform> _compactEqScales = new();
    private readonly List<ScaleTransform> _expandedEqScales = new();
    private readonly SolidColorBrush[] _reusableBarBrushes = Enumerable.Range(0, 9)
        .Select(_ => new SolidColorBrush(Color.FromRgb(100, 210, 255)))
        .ToArray();
    private string _builtVisualizerStyle = "";

    // Zero-allocation border brushes (Directional Specular Glass + Solid + Rotating Apple Intelligence Aurora)
    private readonly SolidColorBrush _solidBorderBrush = new(Color.FromArgb(56, 255, 255, 255));
    private readonly LinearGradientBrush _specularBorderBrush;
    private readonly RotateTransform _auroraRotate = new(0, 0.5, 0.5);
    private readonly LinearGradientBrush _auroraBorderBrush;

    // Pomodoro state
    private bool _pomoRunning;
    private bool _pomoIsBreak;
    private int _pomoTotalSeconds = 25 * 60;
    private int _pomoRemainingSeconds = 25 * 60;
    private DateTime _pomoFlashUntilUtc = DateTime.MinValue;

    // Direct Win32 1:1 Dragging
    private IntPtr _windowHandle;
    private bool _isPointerDown;
    private bool _isDragging;
    private NativeWindowHelper.POINT _dragStartCursorPx;
    private int _dragStartWinX;
    private int _dragStartWinY;
    private int _dragWinWidthPx;

    // File Shelf drag-out & Clipboard highlight
    private System.Windows.Point _shelfDragStart;
    private string? _shelfDragFilePath;
    private string? _lastCopiedClipText;

    public event Action? OpenSettingsRequested;
    public AppSettings Settings => _settings;
    public bool IsManuallyHidden => _isManuallyHidden;

    public MainWindow(AppSettings settings)
    {
        _settings = settings;
        InitializeComponent();

        _specularBorderBrush = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new(Color.FromArgb(78, 255, 255, 255), 0.00),
                new(Color.FromArgb(28, 255, 255, 255), 0.45),
                new(Color.FromArgb(14, 255, 255, 255), 1.00)
            }
        };
        _specularBorderBrush.Freeze();

        _auroraBorderBrush = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1),
            RelativeTransform = _auroraRotate,
            GradientStops = new GradientStopCollection
            {
                new(Color.FromRgb(100, 210, 255), 0.00),
                new(Color.FromRgb(10, 132, 255), 0.22),
                new(Color.FromRgb(191, 90, 242), 0.48),
                new(Color.FromRgb(255, 55, 95), 0.72),
                new(Color.FromRgb(255, 159, 10), 0.88),
                new(Color.FromRgb(100, 210, 255), 1.00)
            }
        };

        IslandShell.BorderBrush = _specularBorderBrush;
        IslandContentGrid.SizeChanged += (_, _) => UpdateRoundedClip();
        VolumeHudTrack.SizeChanged += (_, _) =>
        {
            if (_cachedMasterVol >= 0 && VolumeHudTrack.ActualWidth > 10)
                VolumeHudFill.Width = _cachedMasterMuted ? 0 : VolumeHudTrack.ActualWidth * _cachedMasterVol;
        };

        SourceInitialized += (_, _) =>
        {
            _windowHandle = new WindowInteropHelper(this).Handle;
            NativeWindowHelper.ConfigureOverlayStyle(this);
            _clipboardService.Attach(this);
            RestoreSavedOrDefaultPosition();
        };

        Loaded += (_, _) =>
        {
            QuickNoteBox.Text = _settings.QuickNoteText ?? "";
            ApplySettings(_settings, persist: false, deferHeavyAssets: true);
            RestoreSavedOrDefaultPosition();
            UpdateClockAndBattery(triggerHud: false);
            RebuildShelfUi();
            UpdatePomodoroUi();
            SelectTab(0, animate: false);
            UpdateRoundedClip(force: true);

            _clipboardService.HistoryChanged += () => Dispatcher.BeginInvoke(RebuildClipboardUi);
            _mediaService.SnapshotUpdated += OnSmtcSnapshotUpdated;
            _youtubeThumb.ThumbnailReady += OnYouTubeThumbnailReady;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;

            // Defer audio/SMTC/video/weather initialization right after first frame paints so the pill appears instantly!
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(async () =>
            {
                _spectrumService.StartAsync();
                UpdateVolumeDisplay(triggerHud: false);
                RebuildClipboardUi();
                LoadIdleWallpaperIfNeeded();
                RefreshBackdropSourceAndOpacity();
                _notificationService.FilterSystemNoise = _settings.FilterSystemNotifications;
                _notificationService.NotificationReceived += OnAppNotificationReceived;
                _notificationService.HistoryChanged += () => Dispatcher.BeginInvoke(RebuildNotificationsUi);
                _notificationService.Start();

                // v4.4 Live Activities (all event-driven or piggy-backed on the 1s slow timer)
                _privacyService.UsageStarted += OnPrivacyUsageStarted;
                _bluetoothService.HeadsetConnected += OnHeadsetConnected;
                _bluetoothService.Start();
                _downloadService.DownloadCompleted += OnDownloadCompleted;
                _downloadService.Start();
                _scheduleService.IcsUpdated += () => Dispatcher.BeginInvoke(RebuildScheduleUi);
                _scheduleService.RefreshIcsIfNeeded(_settings.ScheduleIcsUrl);
                UpdateCircularArc(DownloadRingArc, 18.0, 2.1, 0.3);
                UpdateScheduleKindButtons();
                RebuildScheduleUi();
                await _mediaService.InitializeAsync();
                _ = RefreshWeatherAsync(force: true);
            }));
        };

        _animTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _animTimer.Tick += OnAnimationTick;
        _animTimer.Start();

        _collapseDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(360) };
        _collapseDelayTimer.Tick += (_, _) =>
        {
            _collapseDelayTimer.Stop();
            if (!_isHovered && !_isPinnedOpen && !_isExternalFileDragging && !_isEditingNote)
            {
                EvaluateVisualState();
            }
        };

        _volumeHudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _volumeHudTimer.Tick += (_, _) =>
        {
            _volumeHudTimer.Stop();
            _isVolumeHudVisible = false;
            ApplyActiveViewVisibility();
            AnimateToCurrentStateSize(isExpanding: false);
        };

        _systemHudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3200) };
        _systemHudTimer.Tick += (_, _) =>
        {
            _systemHudTimer.Stop();
            _isSystemHudVisible = false;
            ApplyActiveViewVisibility();
            AnimateToCurrentStateSize(isExpanding: false);
        };

        _notifHudTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5.5) };
        _notifHudTimer.Tick += (_, _) =>
        {
            _notifHudTimer.Stop();
            DismissNotificationHud();
        };

        _noteSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _noteSaveTimer.Tick += (_, _) =>
        {
            _noteSaveTimer.Stop();
            _settings.QuickNoteText = QuickNoteBox.Text;
            SettingsService.Save(_settings);
            NoteSavedHint.Text = "Đã lưu ✓";
        };

        _noteIdleCollapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        _noteIdleCollapseTimer.Tick += (_, _) =>
        {
            _noteIdleCollapseTimer.Stop();
            if (_isEditingNote && !_isHovered && !_isDragging)
            {
                EndQuickNoteEditing(collapseImmediately: true);
            }
        };

        Deactivated += (_, _) =>
        {
            if (_isEditingNote)
                EndQuickNoteEditing(collapseImmediately: !_isHovered);
        };

        _trackLookupTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        _trackLookupTimer.Tick += (_, _) =>
        {
            _trackLookupTimer.Stop();
            ExecuteTrackLookups();
        };

        _slowTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _slowTimer.Tick += OnSlowTick;
        _slowTimer.Start();
    }

    public void ApplySettings(AppSettings updated, bool persist = true, bool deferHeavyAssets = false)
    {
        _settings = updated;
        if (persist) SettingsService.Save(_settings);

        // Blur & Scrim (skip GPU blur shader completely when Radius == 0)
        double blurR = Math.Clamp(_settings.BackdropBlurRadius, 0, 28);
        BackdropBlurEffect.Radius = blurR;
        BackdropArtImage.Effect = blurR > 0.1 ? BackdropBlurEffect : null;
        double videoBlurR = Math.Clamp(blurR * 0.45, 0, 14);
        BackdropVideoBlurEffect.Radius = videoBlurR;
        BackdropVideoPlayer.Effect = videoBlurR > 0.5 ? BackdropVideoBlurEffect : null;

        if (!_settings.LiveVideoBackdrop)
        {
            _youtubeThumb.ClearActive();
            _youtubeHdBackdrop = null;
            _youtubeHdTrackKey = "";
        }
        else if (!deferHeavyAssets && _latestSmtc.HasSession && _latestSmtc.IsPlaying)
        {
            ScheduleTrackLookups();
        }

        UpdateBackdropScrimColors();

        // Static Idle wallpaper & Greeting
        if (!deferHeavyAssets)
            LoadIdleWallpaperIfNeeded();
        ExpandedGreetingText.Text = string.IsNullOrWhiteSpace(_settings.IdleGreeting)
            ? "Dynamic Island"
            : _settings.IdleGreeting;

        LockIndicatorIcon.Visibility = _settings.LockPosition ? Visibility.Visible : Visibility.Collapsed;
        _geminiService.SetPreferredModel(_settings.GeminiModel);
        if (!deferHeavyAssets)
        {
            _scheduleService.RefreshIcsIfNeeded(_settings.ScheduleIcsUrl);
            if (IsLoaded) RebuildScheduleUi();
        }
        _notificationService.FilterSystemNoise = _settings.FilterSystemNotifications;
        _notifHudTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(_settings.NotificationDurationSeconds, 3.0, 10.0));
        if (!_settings.ShowAppNotifications && _isNotifHudVisible)
            DismissNotificationHud();

        if (_builtVisualizerStyle != _settings.VisualizerStyle)
            RebuildVisualizerBars(_settings.VisualizerStyle);

        if (!_pomoRunning && !_pomoIsBreak)
        {
            _pomoTotalSeconds = Math.Max(1, _settings.PomodoroFocusMinutes) * 60;
            _pomoRemainingSeconds = _pomoTotalSeconds;
            UpdatePomodoroUi();
        }

        if (!_settings.ShowLiveLyrics)
        {
            LiveLyricBar.Visibility = Visibility.Collapsed;
        }
        else if (_currentLyrics != null)
        {
            _lastDisplayedLyric = "";
            UpdateLiveLyricDisplay();
        }
        else if (_latestSmtc.HasSession)
        {
            _lastLyricsTrackKey = "";
            ScheduleTrackLookups();
        }

        if (!_settings.ShowWeather)
        {
            IdleWeatherPanel.Visibility = Visibility.Collapsed;
            ExpandedWeatherBadge.Visibility = Visibility.Collapsed;
        }
        else
        {
            _ = RefreshWeatherAsync(force: false);
        }

        RefreshBackdropSourceAndOpacity();
        UpdateBarColors();
        UpdateRoundedClip(force: true);
        _isTopBrowserActive = _settings.TopTabDodgeMode == "AutoTuck" && NativeWindowHelper.IsForegroundTopTabbedBrowser(this);
        EvaluateVisualState();
        AnimateToCurrentStateSize(isExpanding: _currentState == IslandVisualState.Expanded);
    }

    private void LoadIdleWallpaperIfNeeded()
    {
        string path = _settings.IdleWallpaperPath?.Trim() ?? "";
        if (path == _loadedIdleWallpaperPath) return;
        _loadedIdleWallpaperPath = path;
        _idleWallpaperImage = null;
        _idleWallpaperIsVideo = false;
        StopBackdropVideo();

        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".mp4" or ".wmv" or ".mov" or ".avi" or ".gif")
        {
            _idleWallpaperIsVideo = true;
            // Static poster frame (same-name .png/.jpg) shown in the collapsed pill so the video decoder can sleep
            string png = Path.ChangeExtension(path, ".png");
            string jpg = Path.ChangeExtension(path, ".jpg");
            string poster = File.Exists(png) ? png : File.Exists(jpg) ? jpg : "";
            if (poster.Length > 0)
            {
                try
                {
                    var pbmp = new BitmapImage();
                    pbmp.BeginInit();
                    pbmp.CacheOption = BitmapCacheOption.OnLoad;
                    pbmp.DecodePixelWidth = 320;
                    pbmp.UriSource = new Uri(poster, UriKind.Absolute);
                    pbmp.EndInit();
                    pbmp.Freeze();
                    _idleWallpaperImage = pbmp;
                }
                catch { _idleWallpaperImage = null; }
            }
            try
            {
                BackdropVideoPlayer.Source = new Uri(path, UriKind.Absolute);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[IdleVideo] Failed loading {path}: {ex.Message}");
                _idleWallpaperIsVideo = false;
            }
            return;
        }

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

    private void BackdropVideoPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (_isVideoPlaying)
        {
            BackdropVideoPlayer.Position = TimeSpan.Zero;
            BackdropVideoPlayer.Play();
        }
    }

    private void PlayBackdropVideo()
    {
        if (!_idleWallpaperIsVideo || string.IsNullOrEmpty(_loadedIdleWallpaperPath) || Visibility != Visibility.Visible) return;
        _videoPausedAtUtc = DateTime.MinValue;
        BackdropVideoPlayer.Visibility = Visibility.Visible;
        if (BackdropVideoPlayer.Source == null)
        {
            try { BackdropVideoPlayer.Source = new Uri(_loadedIdleWallpaperPath, UriKind.Absolute); } catch { return; }
        }
        if (!_isVideoPlaying)
        {
            _isVideoPlaying = true;
            try { BackdropVideoPlayer.Play(); } catch { }
        }
    }

    /// <summary>
    /// Pauses (keeps decoder warm for instant resume on hover). The slow timer fully releases
    /// the decoder after 45s of being paused so idle RAM drops back down.
    /// </summary>
    private void PauseBackdropVideo()
    {
        if (_isVideoPlaying)
        {
            _isVideoPlaying = false;
            try { BackdropVideoPlayer.Pause(); } catch { }
            _videoPausedAtUtc = DateTime.UtcNow;
        }
        BackdropVideoPlayer.Visibility = Visibility.Collapsed;
    }

    private void StopBackdropVideo()
    {
        _videoPausedAtUtc = DateTime.MinValue;
        if (_isVideoPlaying || BackdropVideoPlayer.Source != null)
        {
            _isVideoPlaying = false;
            try
            {
                BackdropVideoPlayer.Stop();
                BackdropVideoPlayer.Close();
                BackdropVideoPlayer.Source = null;
            }
            catch { }
        }
        BackdropVideoPlayer.Visibility = Visibility.Collapsed;
    }

    private void RebuildVisualizerBars(string style)
    {
        _builtVisualizerStyle = style;
        _compactEqBars.Clear();
        _expandedEqBars.Clear();
        _compactEqScales.Clear();
        _expandedEqScales.Clear();
        CompactEqPanel.Children.Clear();
        ExpandedEqPanel.Children.Clear();

        int count = style switch { "Bars5" => 5, "Wave9" => 9, _ => 7 };
        double compactW = count >= 9 ? 2.2 : 2.8;
        double expandedW = count >= 9 ? 2.6 : 3.0;
        double marginX = count >= 9 ? 0.9 : 1.15;

        for (int i = 0; i < count; i++)
        {
            var cScale = new ScaleTransform(1.0, 0.22);
            var cBar = new Border
            {
                Width = compactW,
                Height = 14.0,
                CornerRadius = new CornerRadius(compactW / 2.0),
                Margin = new Thickness(marginX, 0, marginX, 0),
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                RenderTransform = cScale,
                Background = _reusableBarBrushes[i]
            };
            _compactEqBars.Add(cBar);
            _compactEqScales.Add(cScale);
            CompactEqPanel.Children.Add(cBar);

            var eScale = new ScaleTransform(1.0, 0.18);
            var eBar = new Border
            {
                Width = expandedW,
                Height = 18.0,
                CornerRadius = new CornerRadius(expandedW / 2.0),
                Margin = new Thickness(marginX + 0.15, 0, marginX + 0.15, 0),
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                RenderTransform = eScale,
                Background = _reusableBarBrushes[i]
            };
            _expandedEqBars.Add(eBar);
            _expandedEqScales.Add(eScale);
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
        if (hidden)
        {
            StopBackdropVideo();
        }
        else
        {
            NativeWindowHelper.EnforceTopmost(this);
            RefreshBackdropSourceAndOpacity();
        }
    }

    public void CycleMediaSession() => _ = _mediaService.CycleSessionAsync();

    // ==================== SMTC & LIVE LYRICS ====================

    private void OnSmtcSnapshotUpdated(MediaSnapshot snapshot)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _latestSmtc = snapshot;
            if (snapshot.HasSession && snapshot.IsPlaying)
                _lastMediaActiveAt = DateTime.UtcNow;

            UpdateMediaContent();
            EvaluateVisualState();
            ScheduleTrackLookups();
        });
    }

    private void ScheduleTrackLookups()
    {
        if (!_latestSmtc.HasSession || string.IsNullOrWhiteSpace(_latestSmtc.Title))
        {
            _trackLookupTimer.Stop();
            _lastLyricsTrackKey = "";
            _currentLyrics = null;
            LiveLyricBar.Visibility = Visibility.Collapsed;
            _youtubeThumb.ClearActive();
            _youtubeHdBackdrop = null;
            _youtubeHdTrackKey = "";
            return;
        }

        // Coalesce MediaPropertiesChanged + TimelinePropertiesChanged (Chrome sends Title before Duration!)
        _trackLookupTimer.Stop();
        _trackLookupTimer.Start();
    }

    private void ExecuteTrackLookups()
    {
        if (!_latestSmtc.HasSession || string.IsNullOrWhiteSpace(_latestSmtc.Title))
            return;

        string title = _latestSmtc.Title;
        string artist = _latestSmtc.Artist;
        string sourceApp = _latestSmtc.SourceApp;
        TimeSpan duration = _latestSmtc.Duration;

        // 1. Lightweight static 16:9 HD YouTube still thumbnail (0 WebView2, 0 video decode!)
        if (_settings.LiveVideoBackdrop && Visibility == Visibility.Visible)
        {
            int thumbBucket = (int)Math.Round(duration.TotalSeconds / 3.0) * 3;
            string expectedKey = $"{title.Trim()}|{artist.Trim()}|{thumbBucket}";
            if (expectedKey != _youtubeHdTrackKey)
            {
                _youtubeHdBackdrop = null;
                _youtubeHdTrackKey = expectedKey;
                RefreshBackdropSourceAndOpacity();
            }
            _youtubeThumb.RequestTrack(title, artist, sourceApp, duration);
        }

        // 2. Duration-strict synced lyrics lookup
        if (!_settings.ShowLiveLyrics)
        {
            _currentLyrics = null;
            LiveLyricBar.Visibility = Visibility.Collapsed;
            return;
        }

        int durBucket = (int)Math.Round(duration.TotalSeconds / 3.0);
        string trackKey = $"{title}|{artist}|{durBucket}";
        if (trackKey == _lastLyricsTrackKey) return;

        _lastLyricsTrackKey = trackKey;
        _currentLyrics = null;
        _lastDisplayedLyric = "";
        LiveLyricBar.Visibility = Visibility.Collapsed;

        _ = Task.Run(async () =>
        {
            var result = await _lyricsService.FetchLyricsAsync(title, artist, duration);
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (trackKey != _lastLyricsTrackKey) return;
                _currentLyrics = result;
                UpdateLiveLyricDisplay();
            });
        });
    }

    private double GetEffectiveLyricOffsetSeconds()
    {
        double perTrack = !string.IsNullOrEmpty(_lastLyricsTrackKey)
                          && _perTrackLyricOffsets.TryGetValue(_lastLyricsTrackKey, out double v)
            ? v
            : 0.0;
        return _settings.LyricsOffsetSeconds + perTrack;
    }

    private void UpdateLiveLyricDisplay()
    {
        if (!_settings.ShowLiveLyrics || _currentLyrics == null || !_currentLyrics.HasSynced || !_latestSmtc.HasSession)
        {
            LiveLyricBar.Visibility = Visibility.Collapsed;
            return;
        }

        LiveLyricBar.Visibility = Visibility.Visible;

        if (DateTime.UtcNow < _lyricSyncToastUntilUtc && !string.IsNullOrEmpty(_lyricSyncToastText))
        {
            if (LiveLyricText.Text != _lyricSyncToastText)
            {
                LiveLyricText.Text = _lyricSyncToastText;
                LiveLyricText.Foreground = LyricToastBrush;
            }
            return;
        }

        double offsetSec = GetEffectiveLyricOffsetSeconds();
        string line = _currentLyrics.GetLineAt(_latestSmtc.GetLivePosition(), offsetSec);
        bool isInstrumental = string.IsNullOrWhiteSpace(line);
        string rendered = isInstrumental ? "♪  • • •" : $"♪  {line}";

        if (rendered != _lastDisplayedLyric)
        {
            _lastDisplayedLyric = rendered;
            LiveLyricText.Text = rendered;
            LiveLyricText.Foreground = isInstrumental ? LyricDimBrush : LyricActiveBrush;
            LiveLyricText.BeginAnimation(OpacityProperty, new DoubleAnimation(0.38, 1.0, TimeSpan.FromMilliseconds(170)));
        }
    }

    private void LyricNudgeBtn_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (string.IsNullOrEmpty(_lastLyricsTrackKey)) return;
        if (sender is not System.Windows.Controls.Button btn
            || !double.TryParse(btn.Tag?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double delta))
            return;

        double cur = _perTrackLyricOffsets.TryGetValue(_lastLyricsTrackKey, out double v) ? v : 0.0;
        double next = Math.Clamp(Math.Round((cur + delta) * 10.0) / 10.0, -10.0, 10.0);
        _perTrackLyricOffsets[_lastLyricsTrackKey] = next;

        double total = GetEffectiveLyricOffsetSeconds();
        string sign = total > 0 ? "+" : "";
        _lyricSyncToastText = $"Đồng bộ lời: {sign}{total:F1}s";
        _lyricSyncToastUntilUtc = DateTime.UtcNow.AddMilliseconds(1100);
        _lastDisplayedLyric = "";
        UpdateLiveLyricDisplay();
    }

    private void LiveLyricText_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (string.IsNullOrEmpty(_lastLyricsTrackKey)) return;
        _perTrackLyricOffsets.Remove(_lastLyricsTrackKey);
        double total = GetEffectiveLyricOffsetSeconds();
        string sign = total > 0 ? "+" : "";
        _lyricSyncToastText = $"Đã đặt lại đồng bộ: {sign}{total:F1}s";
        _lyricSyncToastUntilUtc = DateTime.UtcNow.AddMilliseconds(1100);
        _lastDisplayedLyric = "";
        UpdateLiveLyricDisplay();
    }

    // ==================== WEATHER ====================

    private async Task RefreshWeatherAsync(bool force)
    {
        if (!_settings.ShowWeather) return;
        var w = await _weatherService.RefreshIfNeededAsync(_settings.WeatherCity, force);
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (w.HasData && _settings.ShowWeather)
            {
                IdleWeatherIcon.Text = w.IconGlyph;
                IdleWeatherText.Text = w.TempText;
                IdleWeatherPanel.Visibility = Visibility.Visible;

                string locSuffix = string.IsNullOrWhiteSpace(w.City) ? "" : $" · {w.City}";
                ExpandedWeatherText.Text = $"{w.IconGlyph} {w.TempText} · {w.Condition}{locSuffix}";
                ExpandedWeatherBadge.Visibility = Visibility.Visible;

                if (_currentState == IslandVisualState.IdlePill)
                    AnimateToCurrentStateSize(isExpanding: false);
            }
            else
            {
                IdleWeatherPanel.Visibility = Visibility.Collapsed;
                ExpandedWeatherBadge.Visibility = Visibility.Collapsed;
            }
        });
    }

    // ==================== SYSTEM LIVE ACTIVITIES HUD ====================

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.StatusChange)
        {
            Dispatcher.BeginInvoke(() => UpdateClockAndBattery(triggerHud: true));
        }
    }

    private void ShowSystemLiveHud(string title, string value, Color accentColor, bool isChargingBolt = false, double ringFraction = 0.85, string? glyph = null)
    {
        if (!_settings.ShowSystemLiveHud || _isManuallyHidden) return;

        SystemHudTitle.Text = title;
        SystemHudValue.Text = value;
        var brush = CreateFrozenBrush(accentColor);
        var ringBgBrush = CreateFrozenBrush(Color.FromArgb(62, accentColor.R, accentColor.G, accentColor.B));
        SystemHudRingBg.Stroke = ringBgBrush;
        SystemHudRingArc.Stroke = brush;
        UpdateCircularArc(SystemHudRingArc, 18.0, 2.1, ringFraction);

        SystemHudBolt.Visibility = isChargingBolt ? Visibility.Visible : Visibility.Collapsed;
        SystemHudBoltPath.Fill = brush;
        bool hasGlyph = !isChargingBolt && !string.IsNullOrEmpty(glyph);
        SystemHudGlyph.Visibility = hasGlyph ? Visibility.Visible : Visibility.Collapsed;
        SystemHudGlyph.Text = glyph ?? "";
        SystemHudGlyph.Foreground = brush;
        SystemHudDot.Visibility = isChargingBolt || hasGlyph ? Visibility.Collapsed : Visibility.Visible;
        SystemHudDot.Fill = brush;

        SystemHudValue.Foreground = brush;
        _systemHudBorderColor = accentColor;

        _isSystemHudVisible = true;
        _isVolumeHudVisible = false;
        RootShellHost.Margin = new Thickness(0, 3, 0, 0);
        SetTimerHighFreq(true);
        ApplyActiveViewVisibility();

        if (_currentState != IslandVisualState.Expanded)
        {
            double s = _settings.GetScaleFactor();
            double hudW = isChargingBolt ? 256 : 268;
            IslandShell.BeginAnimation(WidthProperty, new DoubleAnimation(hudW * s, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 }
            });
            IslandShell.BeginAnimation(HeightProperty, new DoubleAnimation(36 * s, TimeSpan.FromMilliseconds(240)));
        }

        _systemHudTimer.Stop();
        _systemHudTimer.Start();
    }

    // ==================== MAIN ANIMATION & FFT LOOP ====================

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
        _animTimer.Interval = TimeSpan.FromMilliseconds(highFreq ? 33 : 260);
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        if (_isDragging) return;
        _animTickCounter++;

        UpdateRoundedClip();

        // Hold Alt = Instant Ghost Click-Through so user can click browser tabs directly through Dynamic Island
        UpdateAltClickThrough();

        // Check if a top-tabbed browser (Chrome/Edge/Brave/Firefox...) is focused (~350ms cadence, 0 allocs)
        if (_animTickCounter % 10 == 0 && _settings.TopTabDodgeMode == "AutoTuck")
        {
            bool browserTop = NativeWindowHelper.IsForegroundTopTabbedBrowser(this);
            if (browserTop != _isTopBrowserActive)
            {
                _isTopBrowserActive = browserTop;
                EvaluateVisualState();
            }
        }

        // Detect hardware keyboard Volume / Mute keys (~130ms polling saves ~75% COM overhead)
        if (_animTickCounter % 4 == 0)
            CheckHardwareVolumeChange();

        float rawPeak = _audioService.GetMasterPeak();
        // Wake the sleeping WASAPI loopback capture the instant real sound returns
        if (!_spectrumService.IsCaptureEnabled && !_cachedMasterMuted && rawPeak > 0.002f)
            _spectrumService.SetCaptureEnabled(true);
        bool isPlayingAudio = (!_cachedMasterMuted && rawPeak > 0.002f)
                              || (!_cachedMasterMuted && _spectrumService.IsReceivingAudio);
        if (isPlayingAudio) _lastAudioPeakAt = DateTime.UtcNow;

        bool auroraActive = _settings.BorderStyle == "Aurora" && (isPlayingAudio || _currentState == IslandVisualState.Expanded);
        bool needFast = isPlayingAudio || _isHovered || _isDragging || auroraActive
                        || _isSystemHudVisible || _isVolumeHudVisible || _isNotifHudVisible || _isDownloadHudActive
                        || (_latestSmtc.HasSession && _latestSmtc.IsPlaying)
                        || DateTime.UtcNow < _pomoFlashUntilUtc;
        SetTimerHighFreq(needFast);

        if (_isDownloadHudActive && _downloadService.Current != null)
            DownloadRingRotate.Angle = (DownloadRingRotate.Angle + 11) % 360;

        // Non-SMTC audio fallback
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

        // Only compute FFT spectrum when audio is active or visualizer bars are visible & decaying
        bool eqVisible = (_currentState == IslandVisualState.CompactAudio && !_isNotifHudVisible && !_isSystemHudVisible && !_isVolumeHudVisible)
                         || (_currentState == IslandVisualState.Expanded && _activeTab == 0 && HasActiveAudioOrMedia());

        if (isPlayingAudio || eqVisible || _smoothedPeak > 0.005)
        {
            double[] bands = _spectrumService.SampleSpectrum(
                Math.Max(0.05f, _cachedMasterVol),
                _cachedMasterMuted,
                _settings.VisualizerStyle,
                _settings.VisualizerSensitivity);

            double avg = 0;
            for (int i = 0; i < bands.Length; i++) avg += bands[i];
            avg /= Math.Max(1, bands.Length);
            _smoothedPeak = _smoothedPeak * 0.65 + avg * 0.35;

            if (_settings.VisualizerColorMode == "Rainbow" && isPlayingAudio && _animTickCounter % 3 == 0)
            {
                _rainbowPhase = (_rainbowPhase + 6.5) % 360.0;
                UpdateBarColors();
            }

            if (_currentState == IslandVisualState.CompactAudio)
                UpdateEqualizerBars(_compactEqScales, 0.21, bands);
            else if (_currentState == IslandVisualState.Expanded && _activeTab == 0)
                UpdateEqualizerBars(_expandedEqScales, 0.17, bands);
        }

        // Run BassGlow border at full 30 FPS for zero-lag kick/clap reactivity; Aurora rotates smoothly at 15 FPS
        bool bassGlowMode = _settings.BorderStyle == "BassGlow" && isPlayingAudio;
        if (bassGlowMode || _animTickCounter % 2 == 0 || _isSystemHudVisible || _isNotifHudVisible)
            UpdateReactiveBorder(isPlayingAudio);

        if (eqVisible)
            UpdateAlbumArtMotion(isPlayingAudio);

        if (_currentState == IslandVisualState.Tucked)
        {
            Color tc = isPlayingAudio ? GetEffectiveAccentColor() : Color.FromArgb(140, 255, 255, 255);
            double boost = isPlayingAudio ? Math.Clamp(0.55 + _spectrumService.SubBassPunch * 0.45, 0.55, 1.0) : 0.55;
            _tuckedBrush ??= new SolidColorBrush();
            _tuckedBrush.Color = Color.FromArgb((byte)(boost * 255), tc.R, tc.G, tc.B);
            if (!ReferenceEquals(TuckedAccentBar.Background, _tuckedBrush))
                TuckedAccentBar.Background = _tuckedBrush;
        }

        if (_animTickCounter % 4 == 0 && _currentState == IslandVisualState.Expanded && _activeTab == 0 && HasActiveAudioOrMedia())
        {
            UpdateProgressBar();
            if (_settings.ShowLiveLyrics && _currentLyrics != null)
                UpdateLiveLyricDisplay();
        }
    }

    private void UpdateAltClickThrough()
    {
        bool wantGhost = !_isEditingNote && !_isDragging && NativeWindowHelper.IsAltKeyPressed();
        if (wantGhost == _isAltClickThrough) return;
        _isAltClickThrough = wantGhost;

        if (_windowHandle == IntPtr.Zero)
            _windowHandle = new WindowInteropHelper(this).Handle;

        NativeWindowHelper.SetClickThrough(_windowHandle, wantGhost);
        IslandShell.BeginAnimation(OpacityProperty, new DoubleAnimation(wantGhost ? 0.18 : 1.0, TimeSpan.FromMilliseconds(120)));

        if (wantGhost && _isHovered)
        {
            _isHovered = false;
            EvaluateVisualState();
        }
    }

    /// <summary>
    /// Real beat-driven album cover motion: kicks sharply ON genuine spectral-flux drum/clap onsets
    /// (alternating subtle tilt direction per hit) instead of a fake fixed sine wobble!
    /// </summary>
    private void UpdateAlbumArtMotion(bool isPlayingAudio)
    {
        double punch = isPlayingAudio ? _spectrumService.SubBassPunch : 0.0;
        double bass = isPlayingAudio ? _spectrumService.BassEnergy : 0.0;
        double energy = isPlayingAudio ? Math.Clamp(_smoothedPeak, 0.0, 1.0) : 0.0;

        bool isMediaPlaying = (_latestSmtc.HasSession && _latestSmtc.IsPlaying) || isPlayingAudio;
        if (_settings.AnimateAlbumArt && isMediaPlaying && HasActiveAudioOrMedia())
        {
            if (isPlayingAudio)
            {
                // Flip micro-tilt direction whenever a fresh real kick/clap transient hits!
                if (punch > 0.38 && _lastBeatPunch <= 0.30)
                    _beatSwingDir = -_beatSwingDir;
                _lastBeatPunch = punch;

                _motionPhase += 0.045 + energy * 0.04;
                double targetAngle = Math.Sin(_motionPhase) * (1.8 + bass * 2.2) + _beatSwingDir * punch * 5.2;
                double targetScale = 1.0 + punch * 0.135 + bass * 0.025;
                double targetBob = -punch * 2.4 + Math.Sin(_motionPhase * 1.5) * 0.7;

                // Fast attack on real beats, smooth spring settle between beats
                _artAngleCurrent = _artAngleCurrent * 0.55 + targetAngle * 0.45;
                _artScaleCurrent = targetScale > _artScaleCurrent
                    ? _artScaleCurrent * 0.25 + targetScale * 0.75
                    : _artScaleCurrent * 0.68 + targetScale * 0.32;
                _artBobCurrent = _artBobCurrent * 0.55 + targetBob * 0.45;
            }
            else
            {
                // Soft gentle breathing sway when media is playing while speaker is muted
                _motionPhase += 0.055;
                double targetAngle = Math.Sin(_motionPhase) * 3.0;
                double targetScale = 1.0 + 0.015 * Math.Max(0.0, Math.Sin(_motionPhase * 2.0));
                _artAngleCurrent = _artAngleCurrent * 0.80 + targetAngle * 0.20;
                _artScaleCurrent = _artScaleCurrent * 0.80 + targetScale * 0.20;
                _artBobCurrent *= 0.80;
            }
        }
        else
        {
            _lastBeatPunch = 0;
            _artAngleCurrent *= 0.80;
            _artScaleCurrent = _artScaleCurrent * 0.80 + 0.20;
            _artBobCurrent *= 0.80;
        }

        if (_currentState == IslandVisualState.Expanded)
        {
            ExpandedArtRotate.Angle = _artAngleCurrent;
            ExpandedArtScale.ScaleX = _artScaleCurrent;
            ExpandedArtScale.ScaleY = _artScaleCurrent;
            ExpandedArtTranslate.Y = _artBobCurrent;
        }
        else if (_currentState == IslandVisualState.CompactAudio)
        {
            CompactArtRotate.Angle = _artAngleCurrent * 0.85;
            CompactArtScale.ScaleX = 1.0 + (_artScaleCurrent - 1.0) * 0.85;
            CompactArtScale.ScaleY = 1.0 + (_artScaleCurrent - 1.0) * 0.85;
            CompactArtTranslate.Y = _artBobCurrent * 0.45;
        }
    }

    private void OnYouTubeThumbnailReady(string trackKey, BitmapSource hdImage)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!_settings.LiveVideoBackdrop || !HasActiveAudioOrMedia() || trackKey != _youtubeHdTrackKey)
                return;

            _youtubeHdBackdrop = hdImage;
            RefreshBackdropSourceAndOpacity();
        });
    }

    private void UpdateBackdropScrimColors()
    {
        double dark = Math.Clamp(_settings.BackdropDarkness, 0.16, 0.94);
        ScrimStopTop.Color = Color.FromArgb((byte)Math.Clamp(dark * 0.62 * 255, 0, 255), 8, 9, 13);
        ScrimStopMid.Color = Color.FromArgb((byte)Math.Clamp(dark * 0.78 * 255, 0, 255), 7, 8, 12);
        ScrimStopBot.Color = Color.FromArgb((byte)Math.Clamp(dark * 1.05 * 255, 0, 255), 6, 7, 10);
    }

    private void CheckHardwareVolumeChange()
    {
        if (!_settings.ShowSystemLiveHud) return;
        var (vol, muted) = _audioService.GetMasterVolume();
        if (_cachedMasterVol < 0)
        {
            _cachedMasterVol = vol;
            _cachedMasterMuted = muted;
            return;
        }

        if (Math.Abs(vol - _cachedMasterVol) > 0.008f || muted != _cachedMasterMuted)
        {
            _cachedMasterVol = vol;
            _cachedMasterMuted = muted;
            ShowVolumeHudBriefly();
        }
    }

    private void UpdateReactiveBorder(bool isPlayingAudio)
    {
        if (DateTime.UtcNow < _pomoFlashUntilUtc)
        {
            double pulse = 0.5 + 0.5 * Math.Sin(DateTime.UtcNow.Millisecond * 0.025);
            _solidBorderBrush.Color = Color.FromArgb((byte)(120 + 135 * pulse), 251, 113, 133);
            if (!ReferenceEquals(IslandShell.BorderBrush, _solidBorderBrush))
                IslandShell.BorderBrush = _solidBorderBrush;
            return;
        }

        if (_isNotifHudVisible)
        {
            _solidBorderBrush.Color = Color.FromArgb(210, _notifBorderColor.R, _notifBorderColor.G, _notifBorderColor.B);
            if (!ReferenceEquals(IslandShell.BorderBrush, _solidBorderBrush))
                IslandShell.BorderBrush = _solidBorderBrush;
            return;
        }

        if (_isSystemHudVisible)
        {
            _solidBorderBrush.Color = Color.FromArgb(220, _systemHudBorderColor.R, _systemHudBorderColor.G, _systemHudBorderColor.B);
            if (!ReferenceEquals(IslandShell.BorderBrush, _solidBorderBrush))
                IslandShell.BorderBrush = _solidBorderBrush;
            return;
        }

        if (_isExternalFileDragging)
        {
            _solidBorderBrush.Color = Color.FromArgb(230, 96, 165, 250);
            if (!ReferenceEquals(IslandShell.BorderBrush, _solidBorderBrush))
                IslandShell.BorderBrush = _solidBorderBrush;
            return;
        }

        // Apple Intelligence Rotating Aurora Glow Border!
        if (_settings.BorderStyle == "Aurora" && (isPlayingAudio || _currentState == IslandVisualState.Expanded))
        {
            double punch = isPlayingAudio ? _spectrumService.SubBassPunch : 0.25;
            _auroraAngle = (_auroraAngle + (isPlayingAudio ? 2.6 + punch * 3.0 : 1.1)) % 360.0;
            _auroraRotate.Angle = _auroraAngle;
            _auroraBorderBrush.Opacity = Math.Clamp(0.55 + punch * 0.45, 0.50, 1.0);
            if (!ReferenceEquals(IslandShell.BorderBrush, _auroraBorderBrush))
                IslandShell.BorderBrush = _auroraBorderBrush;
            return;
        }

        if (!ReferenceEquals(IslandShell.BorderBrush, _solidBorderBrush))
            IslandShell.BorderBrush = _solidBorderBrush;

        if ((_settings.BorderStyle == "BassGlow" || _settings.BassGlowBorder) && _settings.BorderStyle != "Minimal" && isPlayingAudio)
        {
            // Sharp spectral-flux BeatPunch flash ON real kicks/claps, settling cleanly back to subtle rim between beats!
            double punch = _spectrumService.SubBassPunch;
            double bass = _spectrumService.BassEnergy;
            double intensity = Math.Clamp(punch * 0.92 + bass * 0.20, 0.0, 1.0);
            Color accent = GetEffectiveAccentColor();
            byte a = (byte)Math.Clamp(48 + intensity * 207, 48, 255);
            byte r = (byte)Math.Clamp(225 * (1 - intensity) + accent.R * intensity, 0, 255);
            byte g = (byte)Math.Clamp(225 * (1 - intensity) + accent.G * intensity, 0, 255);
            byte b = (byte)Math.Clamp(225 * (1 - intensity) + accent.B * intensity, 0, 255);
            _solidBorderBrush.Color = Color.FromArgb(a, r, g, b);
        }
        else
        {
            if (!ReferenceEquals(IslandShell.BorderBrush, _specularBorderBrush))
                IslandShell.BorderBrush = _specularBorderBrush;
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

        double iw = IslandContentGrid.ActualWidth > 0 ? IslandContentGrid.ActualWidth : Math.Max(0, w - 2.7);
        double ih = IslandContentGrid.ActualHeight > 0 ? IslandContentGrid.ActualHeight : Math.Max(0, h - 2.7);
        double ir = Math.Max(0, r - 1.35);
        IslandClipGeometry.Rect = new Rect(0, 0, iw, ih);
        IslandClipGeometry.RadiusX = ir;
        IslandClipGeometry.RadiusY = ir;
    }

    private static void UpdateEqualizerBars(List<ScaleTransform> scales, double minScale, double[] bands)
    {
        int n = Math.Min(scales.Count, bands.Length);
        for (int i = 0; i < n; i++)
        {
            double level = Math.Clamp(bands[i], 0.0, 1.0);
            double target = Math.Clamp(minScale + (1.0 - minScale) * level, minScale, 1.0);
            if (Math.Abs(scales[i].ScaleY - target) > 0.015)
                scales[i].ScaleY = target;
        }
    }

    private static Color SampleAuroraColor(double t)
    {
        double wrapped = ((t % 1.0) + 1.0) % 1.0;
        double scaled = wrapped * (AuroraPalette.Length - 1);
        int idx = Math.Clamp((int)Math.Floor(scaled), 0, AuroraPalette.Length - 2);
        double frac = scaled - idx;
        Color a = AuroraPalette[idx];
        Color b = AuroraPalette[idx + 1];
        return Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * frac),
            (byte)(a.G + (b.G - a.G) * frac),
            (byte)(a.B + (b.B - a.B) * frac));
    }

    private Color GetEffectiveAccentColor()
    {
        if (_settings.VisualizerColorMode == "Custom")
            return ParseHexColor(_settings.CustomAccentHex, Color.FromRgb(10, 132, 255));
        if (_settings.VisualizerColorMode == "Rainbow")
            return SampleAuroraColor(_rainbowPhase / 360.0);
        return _artworkAccent;
    }

    private void UpdateBarColors()
    {
        Color accent = GetEffectiveAccentColor();
        GlowColorStop.Color = Color.FromArgb(68, accent.R, accent.G, accent.B);

        int n = Math.Min(_reusableBarBrushes.Length, Math.Max(1, _compactEqBars.Count));
        if (_settings.VisualizerColorMode == "Rainbow")
        {
            double shift = (_rainbowPhase / 360.0) * 0.22;
            for (int i = 0; i < n; i++)
            {
                double baseT = n > 1 ? (double)i / (n - 1) : 0.0;
                double t = Math.Clamp(baseT * 0.88 + Math.Sin(shift * Math.PI * 2.0) * 0.12 + 0.06, 0.0, 1.0);
                _reusableBarBrushes[i].Color = SampleAuroraColor(t);
            }
            return;
        }

        for (int i = 0; i < n; i++)
            _reusableBarBrushes[i].Color = accent;
    }

    private void UpdateMediaContent()
    {
        bool useSmtc = _latestSmtc.HasSession && (_latestSmtc.IsPlaying || _fallbackAudioApp == null);

        if (useSmtc)
        {
            string title = _latestSmtc.Title;
            string artist = string.IsNullOrWhiteSpace(_latestSmtc.Artist) ? _latestSmtc.SourceApp : _latestSmtc.Artist;

            bool hasDistinctArtist = !string.IsNullOrWhiteSpace(_latestSmtc.Artist)
                                     && !string.Equals(_latestSmtc.Artist, _latestSmtc.SourceApp, StringComparison.OrdinalIgnoreCase);
            CompactTitleText.Text = hasDistinctArtist ? $"{title} · {_latestSmtc.Artist}" : title;
            ExpandedTitleText.Text = title;
            ExpandedArtistText.Text = artist;
            ExpandedAppBadge.Text = _latestSmtc.SourceApp;
            string appLow = (_latestSmtc.SourceApp ?? "").ToLowerInvariant();
            Color dotCol = appLow.Contains("spotify") ? Color.FromRgb(48, 209, 88)
                         : (appLow.Contains("chrome") || appLow.Contains("edge") || appLow.Contains("firefox") || appLow.Contains("brave"))
                             ? Color.FromRgb(255, 55, 95)
                             : Color.FromRgb(100, 210, 255);
            ExpandedSourceDot.Fill = CreateFrozenBrush(dotCol);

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
            LiveLyricBar.Visibility = Visibility.Collapsed;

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
            LiveLyricBar.Visibility = Visibility.Collapsed;
            UpdateBarColors();
        }

        RefreshBackdropSourceAndOpacity();
        UpdateExpandedTabPanels();
    }

    private void RefreshBackdropSourceAndOpacity()
    {
        bool mediaActive = HasActiveAudioOrMedia() && _latestSmtc.HasSession;
        ImageSource? mediaBackdrop = mediaActive
            ? ((_settings.LiveVideoBackdrop && _youtubeHdBackdrop != null) ? _youtubeHdBackdrop : _latestSmtc.Thumbnail)
            : null;
        // Video decoder only runs while the card is Expanded; collapsed pill shows the static poster (0% decode CPU)
        bool useIdleVideo = mediaBackdrop == null && _settings.ShowIdleWallpaper && _idleWallpaperIsVideo
                            && Visibility == Visibility.Visible && _currentState == IslandVisualState.Expanded;
        bool useIdleImage = mediaBackdrop == null && !useIdleVideo && _settings.ShowIdleWallpaper && _idleWallpaperImage != null;

        if (mediaBackdrop != null)
        {
            StopBackdropVideo();
            BackdropArtImage.Visibility = Visibility.Visible;
            if (!ReferenceEquals(BackdropArtImage.Source, mediaBackdrop))
                BackdropArtImage.Source = mediaBackdrop;
        }
        else if (useIdleVideo)
        {
            BackdropArtImage.Visibility = Visibility.Collapsed;
            BackdropArtImage.Source = null;
            PlayBackdropVideo();
        }
        else if (useIdleImage)
        {
            PauseBackdropVideo();
            BackdropArtImage.Visibility = Visibility.Visible;
            if (!ReferenceEquals(BackdropArtImage.Source, _idleWallpaperImage))
                BackdropArtImage.Source = _idleWallpaperImage;
        }
        else
        {
            StopBackdropVideo();
            BackdropArtImage.Visibility = Visibility.Collapsed;
            BackdropArtImage.Source = null;
        }

        bool hasBackdrop = mediaBackdrop != null || useIdleVideo || useIdleImage;
        double maxOp = Math.Clamp(_settings.BackdropOpacity, 0.0, 1.0);
        double targetOp = !hasBackdrop ? 0.0 : _currentState switch
        {
            IslandVisualState.Expanded => maxOp,
            IslandVisualState.CompactAudio => maxOp * 0.62,
            IslandVisualState.IdlePill => (useIdleVideo || useIdleImage) ? maxOp * 0.62 : 0.0,
            IslandVisualState.Tucked => 0.0,
            _ => 0.0
        };

        ArtworkBackdropLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(targetOp, TimeSpan.FromMilliseconds(240)));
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
            double fillW = trackWidth * ratio;
            ProgressFillBar.Width = fillW;
            SeekBarThumb.Visibility = Visibility.Visible;
            SeekThumbX.X = Math.Clamp(fillW - 5.0, 0.0, Math.Max(0.0, trackWidth - 10.0));
            ElapsedTimeText.Text = FormatDuration(pos);
            TotalTimeText.Text = FormatDuration(_latestSmtc.Duration);
            SeekBarContainer.Cursor = _latestSmtc.CanSeek ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
        }
        else if (_fallbackAudioApp != null || (_latestSmtc.HasSession && _latestSmtc.IsPlaying))
        {
            ProgressFillBar.Width = trackWidth * Math.Clamp(_smoothedPeak, 0.06, 1.0);
            SeekBarThumb.Visibility = Visibility.Collapsed;
            ElapsedTimeText.Text = "LIVE";
            TotalTimeText.Text = "";
            SeekBarContainer.Cursor = System.Windows.Input.Cursors.Arrow;
        }
        else
        {
            ProgressFillBar.Width = 0;
            SeekBarThumb.Visibility = Visibility.Collapsed;
            ElapsedTimeText.Text = "0:00";
            TotalTimeText.Text = "0:00";
        }
    }

    private void EvaluateVisualState()
    {
        bool hasMedia = HasActiveAudioOrMedia();
        bool hasHud = _isNotifHudVisible || _isSystemHudVisible || _isVolumeHudVisible;
        bool wantExpanded = !_isAltClickThrough && (_isHovered || _isPinnedOpen || _isExternalFileDragging || _isEditingNote);
        bool nearTopEdge = Top <= SystemParameters.VirtualScreenTop + 44;
        bool wantTucked = !wantExpanded && !hasHud
                          && (_isManuallyTucked || (_settings.TopTabDodgeMode == "AutoTuck" && nearTopEdge && _isTopBrowserActive));

        IslandVisualState next = wantExpanded
            ? IslandVisualState.Expanded
            : wantTucked
                ? IslandVisualState.Tucked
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
            case IslandVisualState.Tucked:
                // Ultra-slim 8px top-edge handle -> leaves 100% of Chrome/Edge tabs (Y=8..42px) completely clickable!
                targetW = 118 * s;
                targetH = 8;
                targetGlow = 0.0;
                break;
            case IslandVisualState.IdlePill:
                bool hasWeather = IdleWeatherPanel.Visibility == Visibility.Visible;
                double baseW = _pomoRunning ? (hasWeather ? 286 : 238) : (hasWeather ? 236 : 194);
                targetW = baseW * s;
                targetH = 34 * s;
                targetGlow = 0.08;
                break;
            case IslandVisualState.CompactAudio:
                targetW = (_pomoRunning ? 322 : 296) * s;
                targetH = 36 * s;
                targetGlow = 0.16;
                break;
            case IslandVisualState.Expanded:
            default:
                targetW = 464 * s;
                targetH = 234 * s;
                targetGlow = 0.42;
                break;
        }

        RootShellHost.Margin = _currentState == IslandVisualState.Tucked
            ? new Thickness(0, 0, 0, 0)
            : new Thickness(0, 3, 0, 0);

        // Download Live Activity widens the collapsed pill
        if (_currentState is IslandVisualState.IdlePill or IslandVisualState.CompactAudio && IsDownloadHudShown())
        {
            targetW = 304 * s;
            targetH = 36 * s;
        }

        var duration = TimeSpan.FromMilliseconds(isExpanding ? 290 : 210);
        IEasingFunction ease = isExpanding
            ? new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.18 }
            : new CubicEase { EasingMode = EasingMode.EaseOut };

        IslandShell.BeginAnimation(WidthProperty, new DoubleAnimation(targetW, duration) { EasingFunction = ease });
        IslandShell.BeginAnimation(HeightProperty, new DoubleAnimation(targetH, duration) { EasingFunction = ease });
        AmbientGlowLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(targetGlow, TimeSpan.FromMilliseconds(240)));
    }

    private void ApplyActiveViewVisibility()
    {
        bool inCompact = _currentState is IslandVisualState.Tucked or IslandVisualState.IdlePill or IslandVisualState.CompactAudio;
        bool showNotifHud = _isNotifHudVisible && inCompact;
        bool showSysHud = !showNotifHud && _isSystemHudVisible && inCompact;
        bool showVolHud = !showNotifHud && !showSysHud && _isVolumeHudVisible && inCompact;
        bool noHud = !showNotifHud && !showSysHud && !showVolHud;
        bool showDlHud = noHud && IsDownloadHudShown();

        NotificationHudView.Visibility = showNotifHud ? Visibility.Visible : Visibility.Collapsed;
        SystemHudView.Visibility = showSysHud ? Visibility.Visible : Visibility.Collapsed;
        VolumeHudView.Visibility = showVolHud ? Visibility.Visible : Visibility.Collapsed;
        DownloadHudView.Visibility = showDlHud ? Visibility.Visible : Visibility.Collapsed;
        TuckedHandleView.Visibility = noHud && _currentState == IslandVisualState.Tucked ? Visibility.Visible : Visibility.Collapsed;
        IdlePillView.Visibility = noHud && !showDlHud && _currentState == IslandVisualState.IdlePill ? Visibility.Visible : Visibility.Collapsed;
        CompactAudioView.Visibility = noHud && !showDlHud && _currentState == IslandVisualState.CompactAudio ? Visibility.Visible : Visibility.Collapsed;
        ExpandedShellView.Visibility = _currentState == IslandVisualState.Expanded ? Visibility.Visible : Visibility.Collapsed;

        if (_currentState == IslandVisualState.Expanded)
            UpdateExpandedTabPanels();
    }

    private bool IsDownloadHudShown() =>
        _settings.ShowDownloadActivity
        && _currentState is IslandVisualState.IdlePill or IslandVisualState.CompactAudio
        && !_isNotifHudVisible && !_isSystemHudVisible && !_isVolumeHudVisible
        && (_downloadService.Current != null || DateTime.UtcNow < _downloadDoneUntilUtc);

    private void SelectTab(int tabIndex, bool animate = false)
    {
        int clamped = Math.Clamp(tabIndex, 0, 7);
        bool changed = clamped != _activeTab;
        if (clamped != 5) _lastTabBeforeNotif = clamped;
        _activeTab = clamped;

        if (changed && _isEditingNote)
            EndQuickNoteEditing();

        var activeBg = CreateFrozenBrush(Color.FromArgb(56, 255, 255, 255));
        var activeBorder = CreateFrozenBrush(Color.FromArgb(62, 255, 255, 255));
        var activeFg = System.Windows.Media.Brushes.White;
        var inactiveBg = System.Windows.Media.Brushes.Transparent;
        var inactiveBorder = System.Windows.Media.Brushes.Transparent;
        var inactiveFg = CreateFrozenBrush(Color.FromArgb(162, 255, 255, 255));

        System.Windows.Controls.Button[] tabs = { TabMusicBtn, TabShelfBtn, TabPomodoroBtn, TabScheduleBtn, TabNotesBtn, TabAiBtn, TabSystemBtn };
        foreach (var tab in tabs)
        {
            bool on = int.TryParse(tab.Tag?.ToString(), out int idx) && idx == _activeTab;
            tab.Background = on ? activeBg : inactiveBg;
            tab.BorderBrush = on ? activeBorder : inactiveBorder;
            tab.Foreground = on ? activeFg : inactiveFg;
        }

        // Highlight symmetrical Bell button when Notification Center (Tab 5) is open
        bool isNotifOpen = _activeTab == 5;
        NotificationBellBtn.Background = isNotifOpen
            ? CreateFrozenBrush(Color.FromArgb(58, 255, 255, 255))
            : CreateFrozenBrush(Color.FromArgb(18, 255, 255, 255));
        NotificationBellBtn.BorderBrush = isNotifOpen
            ? CreateFrozenBrush(Color.FromArgb(72, 255, 255, 255))
            : CreateFrozenBrush(Color.FromArgb(28, 255, 255, 255));
        NotifBellPath.Fill = isNotifOpen
            ? System.Windows.Media.Brushes.White
            : CreateFrozenBrush(Color.FromArgb(194, 255, 255, 255));

        if (isNotifOpen)
        {
            _unreadNotifCount = 0;
            NotifUnreadDot.Visibility = Visibility.Collapsed;
            RebuildNotificationsUi();
        }

        UpdateExpandedTabPanels();

        if (animate && changed)
        {
            UIElement activePanel = _activeTab switch
            {
                0 => HasActiveAudioOrMedia() ? ExpandedMediaContent : ExpandedIdleContent,
                1 => ExpandedShelfContent,
                2 => ExpandedPomodoroContent,
                3 => ExpandedNotesContent,
                4 => ExpandedSystemContent,
                6 => ExpandedScheduleContent,
                7 => ExpandedAiContent,
                _ => ExpandedNotificationsContent
            };
            AnimateTabEntrance(activePanel);
        }

        if (_activeTab == 4)
            UpdateSystemMonitorUiAsync();
        if (_activeTab == 6)
            RebuildScheduleUi();
    }

    private static void AnimateTabEntrance(UIElement panel)
    {
        var tt = new TranslateTransform(0, 5);
        panel.RenderTransform = tt;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        panel.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(135)) { EasingFunction = ease });
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(5.0, 0.0, TimeSpan.FromMilliseconds(145)) { EasingFunction = ease });
    }

    private void UpdateExpandedTabPanels()
    {
        bool hasMedia = HasActiveAudioOrMedia();
        ExpandedMediaContent.Visibility = (_activeTab == 0 && hasMedia) ? Visibility.Visible : Visibility.Collapsed;
        ExpandedIdleContent.Visibility = (_activeTab == 0 && !hasMedia) ? Visibility.Visible : Visibility.Collapsed;
        ExpandedShelfContent.Visibility = _activeTab == 1 ? Visibility.Visible : Visibility.Collapsed;
        ExpandedPomodoroContent.Visibility = _activeTab == 2 ? Visibility.Visible : Visibility.Collapsed;
        ExpandedNotesContent.Visibility = _activeTab == 3 ? Visibility.Visible : Visibility.Collapsed;
        ExpandedSystemContent.Visibility = _activeTab == 4 ? Visibility.Visible : Visibility.Collapsed;
        ExpandedNotificationsContent.Visibility = _activeTab == 5 ? Visibility.Visible : Visibility.Collapsed;
        ExpandedScheduleContent.Visibility = _activeTab == 6 ? Visibility.Visible : Visibility.Collapsed;
        ExpandedAiContent.Visibility = _activeTab == 7 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSlowTick(object? sender, EventArgs e)
    {
        UpdateClockAndBattery(triggerHud: true);
        UpdateVolumeDisplay(triggerHud: false);
        TickPomodoro();

        if (_currentState == IslandVisualState.Expanded && _activeTab == 4)
            UpdateSystemMonitorUiAsync();

        if (!_isManuallyHidden)
        {
            if (_settings.AutoHideOnFullscreen && NativeWindowHelper.IsForegroundFullscreen(this))
            {
                if (Visibility == Visibility.Visible)
                {
                    Visibility = Visibility.Hidden;
                    StopBackdropVideo();
                }
            }
            else
            {
                if (Visibility != Visibility.Visible)
                {
                    Visibility = Visibility.Visible;
                    RefreshBackdropSourceAndOpacity();
                }
                NativeWindowHelper.EnforceTopmost(this);
            }
        }

        _isTopBrowserActive = _settings.TopTabDodgeMode == "AutoTuck" && NativeWindowHelper.IsForegroundTopTabbedBrowser(this);
        EvaluateVisualState();

        // ---- Idle resource reclaim ----
        bool smtcPlaying = _latestSmtc.HasSession && _latestSmtc.IsPlaying;
        bool recentSound = (DateTime.UtcNow - _lastAudioPeakAt).TotalSeconds < 12;
        if (!smtcPlaying && !recentSound && _spectrumService.IsCaptureEnabled)
            _spectrumService.SetCaptureEnabled(false);

        if (_videoPausedAtUtc != DateTime.MinValue && (DateTime.UtcNow - _videoPausedAtUtc).TotalSeconds > 45)
            StopBackdropVideo(); // release Media Foundation decoder RAM

        if (_currentState != IslandVisualState.Expanded && !smtcPlaying && !recentSound && !_isVideoPlaying
            && (DateTime.UtcNow - _lastWorkingSetTrimUtc).TotalMinutes > 5)
        {
            _lastWorkingSetTrimUtc = DateTime.UtcNow;
            NativeWindowHelper.TrimWorkingSet();
        }

        _slowTickCounter++;
        TickLiveActivities();
        if (_slowTickCounter % 2 == 0 && _settings.ShowAppNotifications && !_isManuallyHidden)
            _notificationService.CheckForNewNotificationsIfChanged();
        int smtcPollInterval = (_latestSmtc.HasSession && _latestSmtc.IsPlaying) ? 2 : 6;
        if (_slowTickCounter % smtcPollInterval == 0)
            _ = _mediaService.RefreshAsync();
        if (_slowTickCounter % 1800 == 0)
            _ = RefreshWeatherAsync(force: false);
    }

    // ==================== v4.4 LIVE ACTIVITIES: PRIVACY DOTS, HEADPHONES, DOWNLOADS, SCHEDULE ====================

    private void TickLiveActivities()
    {
        // 1. Mic / camera privacy dots (registry read ~0.2 ms)
        if (_settings.ShowPrivacyIndicator)
        {
            _privacyService.Poll();
            CameraDot.Visibility = _privacyService.CameraInUse ? Visibility.Visible : Visibility.Collapsed;
            MicDot.Visibility = _privacyService.MicInUse ? Visibility.Visible : Visibility.Collapsed;
            string tip = string.Join(" · ",
                _privacyService.CameraApps.Select(a => $"{a} dùng camera")
                    .Concat(_privacyService.MicApps.Select(a => $"{a} dùng micro")));
            IslandShell.ToolTip = tip.Length > 0 ? tip : null;
        }
        else if (CameraDot.Visibility == Visibility.Visible || MicDot.Visibility == Visibility.Visible)
        {
            CameraDot.Visibility = Visibility.Collapsed;
            MicDot.Visibility = Visibility.Collapsed;
            IslandShell.ToolTip = null;
        }

        // 2. Download progress
        if (_settings.ShowDownloadActivity)
        {
            _downloadService.Sample();
            var dl = _downloadService.Current;
            if (dl != null)
            {
                DownloadHudTitle.Text = dl.Count > 1 ? $"{dl.Name} (+{dl.Count - 1})" : dl.Name;
                DownloadHudValue.Text = dl.BytesPerSec > 1024
                    ? $"{DownloadWatcherService.FormatBytes(dl.Bytes)} · {DownloadWatcherService.FormatBytes(dl.BytesPerSec)}/s"
                    : DownloadWatcherService.FormatBytes(dl.Bytes);
                SetDownloadHudColors(Color.FromRgb(10, 132, 255), Color.FromRgb(100, 210, 255), done: false);
            }
            bool active = IsDownloadHudShown();
            if (active != _isDownloadHudActive)
            {
                _isDownloadHudActive = active;
                ApplyActiveViewVisibility();
                AnimateToCurrentStateSize(isExpanding: false);
            }
        }

        // 3. Schedule: iCal sync, idle subtitle, reminders
        if (_slowTickCounter % 60 == 1)
            _scheduleService.RefreshIcsIfNeeded(_settings.ScheduleIcsUrl);
        if (_slowTickCounter % 5 == 0)
            CheckScheduleReminders();
        if (_slowTickCounter % 60 == 0 && _currentState == IslandVisualState.Expanded && _activeTab == 6)
            RebuildScheduleUi();
    }

    private void SetDownloadHudColors(Color ring, Color text, bool done)
    {
        DownloadRingArc.Stroke = CreateFrozenBrush(ring);
        DownloadRingBg.Stroke = CreateFrozenBrush(Color.FromArgb(58, ring.R, ring.G, ring.B));
        DownloadIconPath.Stroke = CreateFrozenBrush(text);
        DownloadHudValue.Foreground = CreateFrozenBrush(text);
        DownloadIconPath.Data = Geometry.Parse(done ? "M 5,12.5 L 10,17.5 L 19,7" : "M 12,3 L 12,17 M 5.5,11 L 12,17.5 L 18.5,11");
        if (done) UpdateCircularArc(DownloadRingArc, 18.0, 2.1, 1.0);
        else UpdateCircularArc(DownloadRingArc, 18.0, 2.1, 0.3);
    }

    private void OnDownloadCompleted(string finalPath)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_settings.ShowDownloadActivity) return;
            _lastCompletedDownload = finalPath;
            _downloadDoneUntilUtc = DateTime.UtcNow.AddSeconds(4.5);
            DownloadRingRotate.Angle = 0;
            DownloadHudTitle.Text = Path.GetFileName(finalPath);
            DownloadHudValue.Text = "Đã tải xong";
            SetDownloadHudColors(Color.FromRgb(48, 209, 88), Color.FromRgb(110, 240, 150), done: true);
            _isDownloadHudActive = IsDownloadHudShown();
            SetTimerHighFreq(true);
            ApplyActiveViewVisibility();
            AnimateToCurrentStateSize(isExpanding: false);
        });
    }

    private void DownloadHudView_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        try
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (!string.IsNullOrEmpty(_lastCompletedDownload) && File.Exists(_lastCompletedDownload) && DateTime.UtcNow < _downloadDoneUntilUtc)
                Process.Start("explorer.exe", $"/select,\"{_lastCompletedDownload}\"");
            else
                Process.Start("explorer.exe", $"\"{folder}\"");
        }
        catch { }
    }

    private void OnPrivacyUsageStarted(bool isCamera, string app)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_settings.ShowPrivacyIndicator) return;
            ShowSystemLiveHud(
                isCamera ? $"{app} đang dùng camera" : $"{app} đang dùng micro",
                "",
                isCamera ? Color.FromRgb(48, 209, 88) : Color.FromRgb(255, 159, 10),
                isChargingBolt: false,
                ringFraction: 1.0,
                glyph: isCamera ? "\uE722" : "\uE720");
        });
    }

    private void OnHeadsetConnected(BluetoothAudioService.HeadsetInfo info)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_settings.ShowBluetoothHud) return;
            int? pct = info.BatteryPercent;
            Color accent = pct is int p && p <= 20 ? Color.FromRgb(255, 69, 58) : Color.FromRgb(10, 132, 255);
            ShowSystemLiveHud(
                info.Name,
                pct is int b ? $"{b}%" : "Đã kết nối",
                accent,
                isChargingBolt: false,
                ringFraction: pct is int f ? f / 100.0 : 1.0,
                glyph: "\uE7F6");
        });
    }

    private List<ScheduleService.Occurrence> GetUpcomingSchedule(int days) =>
        _scheduleService.GetUpcoming(_settings.ScheduleItems, DateTime.Now, days);

    private void CheckScheduleReminders()
    {
        var now = DateTime.Now;
        var upcoming = GetUpcomingSchedule(1);

        // Idle home subtitle shows what's next today/tomorrow
        var next = upcoming.FirstOrDefault(o => o.End > now);
        if (next != null && next.Start - now < TimeSpan.FromHours(24))
        {
            string when = next.Start <= now ? "Đang diễn ra" : next.Start.Date == now.Date ? next.Start.ToString("HH:mm") : $"Mai {next.Start:HH:mm}";
            ExpandedIdleSubtitle.Text = next.Kind == "Deadline" ? $"Hạn nộp: {next.Title} · {when}" : $"Tiếp theo: {next.Title} · {when}";
        }

        if (!_settings.ScheduleReminders) return;
        int lead = Math.Clamp(_settings.ScheduleReminderMinutes, 1, 120);
        foreach (var o in upcoming)
        {
            var until = o.Start - now;
            if (until.TotalSeconds < 0 || until.TotalMinutes > lead) continue;
            if (!_remindedScheduleKeys.Add(o.Key)) continue;
            int mins = Math.Max(1, (int)Math.Ceiling(until.TotalMinutes));
            bool deadline = o.Kind == "Deadline";
            ShowSystemLiveHud(
                deadline ? $"Hạn nộp: {o.Title}" : $"{o.Title}{(string.IsNullOrWhiteSpace(o.Location) ? "" : " · " + o.Location)}",
                $"{mins}p nữa",
                deadline ? Color.FromRgb(255, 55, 95) : Color.FromRgb(191, 90, 242),
                isChargingBolt: false,
                ringFraction: 1.0 - Math.Clamp(until.TotalMinutes / lead, 0, 1),
                glyph: "\uE787");
            break;
        }
        if (_remindedScheduleKeys.Count > 200) _remindedScheduleKeys.Clear();
    }

    private void RebuildScheduleUi()
    {
        var now = DateTime.Now;
        var items = GetUpcomingSchedule(7).Take(14).ToList();
        ScheduleListPanel.Children.Clear();
        ScheduleEmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ScheduleCountText.Text = string.IsNullOrEmpty(_scheduleService.LastIcsStatus) || string.IsNullOrWhiteSpace(_settings.ScheduleIcsUrl)
            ? $"{items.Count} mục · 7 ngày"
            : $"{items.Count} mục · iCal ✓";

        var viCulture = CultureInfo.GetCultureInfo("vi-VN");
        foreach (var o in items)
        {
            bool deadline = o.Kind == "Deadline";
            bool ongoing = o.Start <= now && o.End > now && !deadline;
            Color accent = ongoing ? Color.FromRgb(48, 209, 88) : deadline ? Color.FromRgb(255, 55, 95) : Color.FromRgb(10, 132, 255);

            string dayLabel = o.Start.Date == now.Date ? "Hôm nay"
                : o.Start.Date == now.Date.AddDays(1) ? "Mai"
                : $"{DayShort(o.Start.DayOfWeek)} {o.Start:dd/MM}";

            var row = new Border
            {
                Background = CreateFrozenBrush(Color.FromArgb(ongoing ? (byte)34 : (byte)18, accent.R, accent.G, accent.B)),
                BorderBrush = CreateFrozenBrush(Color.FromArgb(ongoing ? (byte)110 : (byte)40, accent.R, accent.G, accent.B)),
                BorderThickness = new Thickness(0.8),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 5, 6, 5),
                Margin = new Thickness(0, 0, 0, 5)
            };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var timeCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            timeCol.Children.Add(new TextBlock
            {
                Text = o.Start.ToString("HH:mm"),
                Foreground = CreateFrozenBrush(Color.FromRgb((byte)Math.Min(255, accent.R + 70), (byte)Math.Min(255, accent.G + 70), (byte)Math.Min(255, accent.B + 70))),
                FontSize = 10.5,
                FontWeight = FontWeights.Bold
            });
            timeCol.Children.Add(new TextBlock { Text = dayLabel, Foreground = CreateFrozenBrush(Color.FromArgb(140, 255, 255, 255)), FontSize = 9 });
            Grid.SetColumn(timeCol, 0);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = o.Title,
                Foreground = CreateFrozenBrush(Color.FromArgb(240, 255, 255, 255)),
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            string sub = ongoing ? "Đang học" : deadline ? "Deadline" : $"{o.Start:HH:mm}–{o.End:HH:mm}";
            if (!string.IsNullOrWhiteSpace(o.Location)) sub += " · " + o.Location;
            if (o.FromIcs) sub += " · iCal";
            info.Children.Add(new TextBlock
            {
                Text = sub,
                Foreground = CreateFrozenBrush(Color.FromArgb(125, 255, 255, 255)),
                FontSize = 9,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(info, 1);
            g.Children.Add(timeCol);
            g.Children.Add(info);

            if (!o.FromIcs)
            {
                string itemId = o.Key.Split('|')[0];
                var del = new System.Windows.Controls.Button
                {
                    Content = "×",
                    Width = 16,
                    Height = 16,
                    FontSize = 10.5,
                    FontWeight = FontWeights.Bold,
                    Opacity = 0.55,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(4, 0, 0, 0),
                    Style = (Style)System.Windows.Application.Current.Resources["IslandIconButton"],
                    Background = CreateFrozenBrush(Color.FromArgb(40, 255, 255, 255)),
                    ToolTip = "Xóa (lớp hằng tuần sẽ xóa cả lịch lặp)"
                };
                del.Click += (_, args) =>
                {
                    args.Handled = true;
                    _settings.ScheduleItems.RemoveAll(x => x.Id == itemId);
                    SettingsService.Save(_settings);
                    RebuildScheduleUi();
                };
                Grid.SetColumn(del, 2);
                g.Children.Add(del);
            }

            row.Child = g;
            ScheduleListPanel.Children.Add(row);
        }
    }

    private static string DayShort(DayOfWeek d) => d == DayOfWeek.Sunday ? "CN" : $"T{(int)d + 1}";

    private void UpdateScheduleKindButtons()
    {
        foreach (var (btn, kind) in new[] { (ScheduleKindClassBtn, "Class"), (ScheduleKindDeadlineBtn, "Deadline") })
        {
            bool on = _scheduleKind == kind;
            Color c = kind == "Class" ? Color.FromRgb(10, 132, 255) : Color.FromRgb(255, 55, 95);
            btn.Background = on ? CreateFrozenBrush(Color.FromArgb(60, c.R, c.G, c.B)) : CreateFrozenBrush(Color.FromArgb(22, 255, 255, 255));
            btn.BorderBrush = on ? CreateFrozenBrush(Color.FromArgb(150, c.R, c.G, c.B)) : CreateFrozenBrush(Color.FromArgb(34, 255, 255, 255));
            btn.Foreground = on ? System.Windows.Media.Brushes.White : CreateFrozenBrush(Color.FromArgb(180, 255, 255, 255));
        }
        ScheduleTimeBox.Tag = _scheduleKind == "Deadline" ? "Giờ 23:59" : "Giờ 7:30";
    }

    private void ScheduleKindBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is System.Windows.Controls.Button b && b.Tag is string kind)
        {
            _scheduleKind = kind;
            UpdateScheduleKindButtons();
        }
    }

    private void ScheduleInput_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ScheduleAddBtn_Click(sender, new RoutedEventArgs());
            return;
        }
        QuickNoteBox_PreviewKeyDown(sender, e);
    }

    private void ScheduleAddBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        string title = ScheduleTitleBox.Text.Trim();
        string timeText = ScheduleTimeBox.Text.Trim();
        if (title.Length == 0) { SetScheduleHint("Nhập tên môn / deadline trước nhé", error: true); return; }
        if (timeText.Length == 0 && _scheduleKind == "Deadline") timeText = "23:59";
        if (!ScheduleService.TryParseTime(timeText, out var tod)) { SetScheduleHint("Giờ chưa đúng (vd 7:30, 13h, 23:59)", error: true); return; }
        if (!ScheduleService.TryParseDay(ScheduleDayBox.Text, out int? weekly, out DateTime? date)) { SetScheduleHint("Ngày chưa đúng (T2–T7, CN, 20/12, mai)", error: true); return; }

        var item = new ScheduleItem
        {
            Title = title,
            Kind = _scheduleKind,
            Start = $"{tod.Hours:D2}:{tod.Minutes:D2}",
            WeeklyDay = weekly,
            Date = weekly == null ? date?.ToString("yyyy-MM-dd") : null,
            DurationMinutes = _scheduleKind == "Deadline" ? 1 : 90
        };
        _settings.ScheduleItems.Add(item);
        SettingsService.Save(_settings);

        ScheduleTitleBox.Text = "";
        ScheduleTimeBox.Text = "";
        ScheduleDayBox.Text = "";
        string when = weekly is int w ? $"mỗi {DayShort((DayOfWeek)w)}" : date?.ToString("dd/MM") ?? "";
        SetScheduleHint($"Đã thêm ✓ {title} · {item.Start} {when}", error: false);
        RebuildScheduleUi();
        CheckScheduleReminders();
    }

    private void SetScheduleHint(string text, bool error)
    {
        ScheduleFormHint.Text = text;
        ScheduleFormHint.Foreground = CreateFrozenBrush(error ? Color.FromRgb(255, 105, 97) : Color.FromRgb(110, 240, 150));
    }

    // ==================== v4.4 QUICK AI (GEMINI) ====================

    private void AiInputBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            _ = SendAiAsync();
            return;
        }
        QuickNoteBox_PreviewKeyDown(sender, e);
    }

    private void AiSendBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _ = SendAiAsync();
    }

    private async Task SendAiAsync()
    {
        string prompt = AiInputBox.Text.Trim();
        if (prompt.Length == 0 || _aiCts != null) return;

        AiInputBox.Text = "";
        _aiCts = new CancellationTokenSource();
        var ct = _aiCts.Token;
        AiSendBtn.IsEnabled = false;
        AiStatusText.Text = "đang trả lời...";
        AiAnswerText.Foreground = CreateFrozenBrush(Color.FromArgb(235, 255, 255, 255));
        string header = $"› {prompt}\n\n";
        AiAnswerText.Text = header;
        var sb = new System.Text.StringBuilder();

        try
        {
            string key = GeminiService.Unprotect(_settings.GeminiApiKeyProtected);
            string answer = await _geminiService.AskAsync(key, _settings.GeminiModel, prompt, delta =>
            {
                lock (sb) sb.Append(delta);
                Dispatcher.BeginInvoke(() =>
                {
                    string text;
                    lock (sb) text = sb.ToString();
                    AiAnswerText.Text = header + CleanMarkdown(text);
                    AiAnswerScroll.ScrollToEnd();
                });
            }, ct);
            _lastAiAnswer = CleanMarkdown(answer);
            AiAnswerText.Text = header + _lastAiAnswer;
            AiStatusText.Text = "";
        }
        catch (OperationCanceledException)
        {
            AiStatusText.Text = "";
        }
        catch (Exception ex)
        {
            AiAnswerText.Text = header + (ex is InvalidOperationException ? ex.Message : "Không kết nối được Gemini: " + ex.Message);
            AiAnswerText.Foreground = CreateFrozenBrush(Color.FromRgb(255, 140, 130));
            AiStatusText.Text = "lỗi";
        }
        finally
        {
            _aiCts?.Dispose();
            _aiCts = null;
            AiSendBtn.IsEnabled = true;
        }
    }

    /// <summary>Strips the noisiest markdown so answers read cleanly in a plain TextBlock.</summary>
    private static string CleanMarkdown(string s)
    {
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\*\*(.+?)\*\*", "$1");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"(?m)^#{1,6}\s*", "");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"(?m)^\s*[\*\-]\s+", "• ");
        s = s.Replace("```", "");
        return s;
    }

    private void AiCopyBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (string.IsNullOrWhiteSpace(_lastAiAnswer)) return;
        try
        {
            System.Windows.Clipboard.SetText(_lastAiAnswer);
            AiStatusText.Text = "đã copy ✓";
        }
        catch { }
    }

    private void AiClearBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _aiCts?.Cancel();
        _geminiService.ClearHistory();
        _lastAiAnswer = "";
        AiStatusText.Text = "";
        AiAnswerText.Foreground = CreateFrozenBrush(Color.FromArgb(235, 255, 255, 255));
        AiAnswerText.Text = "Hỏi bất cứ điều gì: giải bài, dịch nhanh, giải thích code...";
    }

    // ==================== QUICK NOTES & CLIPBOARD HISTORY ====================

    private void QuickNoteBox_PreviewMouseDown(object sender, MouseButtonEventArgs e) => BeginIslandTextEditing(QuickNoteBox);

    private void IslandInput_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox tb) BeginIslandTextEditing(tb);
    }

    /// <summary>
    /// Island windows are WS_EX_NOACTIVATE (never steal focus). Typing into any island TextBox
    /// temporarily allows keyboard focus; it is restored when editing ends.
    /// </summary>
    private void BeginIslandTextEditing(System.Windows.Controls.TextBox box)
    {
        _isEditingNote = true;
        _noteTypedSinceFocus = false;
        _noteIdleCollapseTimer.Stop();
        NativeWindowHelper.SetAllowKeyboardFocus(this, allowFocus: true);
        box.Focus();
    }

    private void QuickNoteBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            EndQuickNoteEditing(collapseImmediately: !_isHovered);
            return;
        }

        _noteTypedSinceFocus = true;
        if (!_isHovered)
        {
            // Keep island open while user is actively typing, then smoothly collapse 2s after finishing
            _noteIdleCollapseTimer.Stop();
            _noteIdleCollapseTimer.Interval = TimeSpan.FromMilliseconds(2000);
            _noteIdleCollapseTimer.Start();
        }
    }

    private void QuickNoteBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Moving focus between island text boxes (e.g. Title -> Time) keeps editing mode alive
        if (e.NewFocus is DependencyObject next && IsInsideElement(next, IslandShell)) return;
        EndQuickNoteEditing(collapseImmediately: false);
    }

    private void EndQuickNoteEditing(bool collapseImmediately = false)
    {
        _noteIdleCollapseTimer.Stop();
        bool wasEditing = _isEditingNote;
        _isEditingNote = false;
        _noteTypedSinceFocus = false;

        if (Keyboard.FocusedElement is DependencyObject focused && IsInsideElement(focused, IslandShell))
            Keyboard.ClearFocus();

        NativeWindowHelper.SetAllowKeyboardFocus(this, allowFocus: false);

        if (wasEditing && !_isHovered && !_isPinnedOpen)
        {
            _collapseDelayTimer.Stop();
            if (collapseImmediately)
                EvaluateVisualState();
            else
                _collapseDelayTimer.Start();
        }
    }

    private void QuickNoteBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        NoteSavedHint.Text = "Đang lưu...";
        _noteSaveTimer.Stop();
        _noteSaveTimer.Start();
        if (_isEditingNote)
        {
            _noteTypedSinceFocus = true;
            if (!_isHovered)
            {
                _noteIdleCollapseTimer.Stop();
                _noteIdleCollapseTimer.Interval = TimeSpan.FromMilliseconds(2000);
                _noteIdleCollapseTimer.Start();
            }
        }
    }

    private void RebuildClipboardUi()
    {
        ClipboardListPanel.Children.Clear();
        var entries = _clipboardService.Entries;
        ClipboardEmptyHint.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var copiedBg = CreateFrozenBrush(Color.FromArgb(38, 48, 209, 88));
        var copiedBorder = CreateFrozenBrush(Color.FromArgb(95, 48, 209, 88));
        var copiedFg = CreateFrozenBrush(Color.FromRgb(110, 240, 150));
        var normalBg = CreateFrozenBrush(Color.FromArgb(20, 255, 255, 255));
        var normalBorder = CreateFrozenBrush(Color.FromArgb(30, 255, 255, 255));
        var normalFg = CreateFrozenBrush(Color.FromArgb(232, 255, 255, 255));

        foreach (var text in entries)
        {
            string oneLine = text.Replace("\r", " ").Replace("\n", " ").Trim();
            if (oneLine.Length > 52) oneLine = oneLine[..52] + "…";
            bool isCopied = string.Equals(text, _lastCopiedClipText, StringComparison.Ordinal);

            var itemBtn = new System.Windows.Controls.Button
            {
                Content = new TextBlock
                {
                    Text = oneLine,
                    Foreground = isCopied ? copiedFg : normalFg,
                    FontSize = 10,
                    FontWeight = isCopied ? FontWeights.SemiBold : FontWeights.Normal,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center
                },
                Style = (Style)System.Windows.Application.Current.Resources["ClipboardRowButton"],
                Background = isCopied ? copiedBg : normalBg,
                BorderBrush = isCopied ? copiedBorder : normalBorder,
                ToolTip = "Click để copy lại vào Clipboard"
            };

            string captured = text;
            itemBtn.PreviewMouseLeftButtonDown += (_, args) =>
            {
                args.Handled = true;
                _lastCopiedClipText = captured;
                _clipboardService.CopyBackToClipboard(captured);
                RebuildClipboardUi();
                ClipHeaderTitle.Text = "ĐÃ COPY ✓";
                ClipHeaderTitle.Foreground = CreateFrozenBrush(Color.FromRgb(48, 209, 88));
                var resetT = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
                resetT.Tick += (_, _) =>
                {
                    resetT.Stop();
                    ClipHeaderTitle.Text = "LỊCH SỬ COPY";
                    ClipHeaderTitle.Foreground = CreateFrozenBrush(Color.FromArgb(146, 255, 255, 255));
                };
                resetT.Start();
            };

            ClipboardListPanel.Children.Add(itemBtn);
        }
    }

    private void ClipboardClearBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _clipboardService.Clear();
    }

    // ==================== POMODORO TIMER ====================

    private void TickPomodoro()
    {
        if (!_pomoRunning) return;
        if (_pomoRemainingSeconds > 0) _pomoRemainingSeconds--;

        if (_pomoRemainingSeconds <= 0)
        {
            _pomoRunning = false;
            _pomoFlashUntilUtc = DateTime.UtcNow.AddSeconds(4);
            try { SystemSounds.Asterisk.Play(); } catch { }

            string msg = _pomoIsBreak ? "Hết giờ nghỉ — vào học tiếp!" : "Hoàn thành phiên tập trung!";
            ShowSystemLiveHud(msg, "✓", Color.FromRgb(251, 113, 133));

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

        TabPomodoroBtn.Content = _pomoRunning ? $"Học {clock}" : "Học";
        PomoPlayIcon.Visibility = _pomoRunning ? Visibility.Collapsed : Visibility.Visible;
        PomoPauseIcon.Visibility = _pomoRunning ? Visibility.Visible : Visibility.Collapsed;

        // Apple Timer Amber (#FF9F0A) for Focus, Apple System Green (#30D158) for Break
        Color theme = _pomoIsBreak ? Color.FromRgb(48, 209, 88) : Color.FromRgb(255, 159, 10);
        Color activePresetText = _pomoIsBreak ? Color.FromRgb(110, 240, 150) : Color.FromRgb(255, 190, 90);
        var mainBrush = CreateFrozenBrush(theme);
        var softBg = CreateFrozenBrush(Color.FromArgb(46, theme.R, theme.G, theme.B));
        var softBorder = CreateFrozenBrush(Color.FromArgb(105, theme.R, theme.G, theme.B));
        var ringBg = CreateFrozenBrush(Color.FromArgb(46, theme.R, theme.G, theme.B));
        var innerGlow = CreateFrozenBrush(Color.FromArgb(20, theme.R, theme.G, theme.B));
        var btnBg = CreateFrozenBrush(Color.FromArgb(56, theme.R, theme.G, theme.B));
        var btnBorder = CreateFrozenBrush(Color.FromArgb(145, theme.R, theme.G, theme.B));

        PomoPhaseText.Text = _pomoIsBreak ? "Nghỉ giải lao" : "Tập trung học bài";
        PomoPhaseText.Foreground = mainBrush;
        PomoPhaseBadge.Background = softBg;
        PomoRingTrack.Stroke = ringBg;
        PomoRingTrack.Fill = innerGlow;
        PomoRingArc.Stroke = mainBrush;
        PomoClockHand.Stroke = mainBrush;
        PomoStartPauseBtn.Background = btnBg;
        PomoStartPauseBtn.BorderBrush = btnBorder;
        PomoPlayPath.Fill = mainBrush;
        PomoPauseBar1.Background = mainBrush;
        PomoPauseBar2.Background = mainBrush;

        // Sync mini Focus Ring badges in Idle & Compact Pills
        IdlePomodoroBadge.Background = softBg;
        IdlePomodoroBadge.BorderBrush = softBorder;
        IdlePomodoroText.Foreground = mainBrush;
        IdlePomoRingTrack.Stroke = ringBg;
        IdlePomoRingArc.Stroke = mainBrush;

        CompactPomodoroBadge.Background = softBg;
        CompactPomodoroBadge.BorderBrush = softBorder;
        CompactPomodoroText.Foreground = mainBrush;
        CompactPomoRingTrack.Stroke = ringBg;
        CompactPomoRingArc.Stroke = mainBrush;

        double remainingFrac = _pomoTotalSeconds > 0
            ? Math.Clamp((double)_pomoRemainingSeconds / _pomoTotalSeconds, 0.0, 1.0)
            : 1.0;
        UpdateCircularArc(PomoRingArc, 72.0, 6.0, remainingFrac);
        UpdateCircularArc(IdlePomoRingArc, 10.0, 1.7, remainingFrac);
        UpdateCircularArc(CompactPomoRingArc, 10.0, 1.7, remainingFrac);

        // Highlight active preset chip in warm amber (or green for break) matching Figma v4.0
        string activeTag = $"{(_pomoIsBreak ? "break" : "focus")}:{_pomoTotalSeconds / 60}";
        var activeChipBg = CreateFrozenBrush(Color.FromArgb(56, theme.R, theme.G, theme.B));
        var activeChipBorder = CreateFrozenBrush(Color.FromArgb(120, theme.R, theme.G, theme.B));
        var activeChipFg = CreateFrozenBrush(activePresetText);
        var idleChipBg = CreateFrozenBrush(Color.FromArgb(20, 255, 255, 255));
        var idleChipBorder = CreateFrozenBrush(Color.FromArgb(34, 255, 255, 255));
        var idleChipFg = CreateFrozenBrush(Color.FromArgb(186, 255, 255, 255));

        System.Windows.Controls.Button[] presets = { PomoPreset15, PomoPreset25, PomoPreset45, PomoPresetB5, PomoPresetB10 };
        foreach (var btn in presets)
        {
            bool isSelected = string.Equals(btn.Tag?.ToString(), activeTag, StringComparison.OrdinalIgnoreCase);
            btn.Background = isSelected ? activeChipBg : idleChipBg;
            btn.BorderBrush = isSelected ? activeChipBorder : idleChipBorder;
            btn.Foreground = isSelected ? activeChipFg : idleChipFg;
        }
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

    // ==================== FILE SHELF ====================

    private void Window_PreviewDragEnter(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            e.Handled = true;
            _isExternalFileDragging = true;
            _collapseDelayTimer.Stop();
            SelectTab(1, animate: true);
            EvaluateVisualState();
            ShelfDashedBorder.Stroke = CreateFrozenBrush(Color.FromRgb(10, 132, 255));
            ShelfDropZone.Background = CreateFrozenBrush(Color.FromArgb(28, 10, 132, 255));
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
        ShelfDashedBorder.Stroke = CreateFrozenBrush(Color.FromArgb(107, 10, 132, 255));
        ShelfDropZone.Background = CreateFrozenBrush(Color.FromArgb(13, 255, 255, 255));
        ShelfDropLabel.Text = "Kéo thả ảnh, PDF, tài liệu vào đây để giữ tạm";
    }

    private void Window_PreviewDrop(object sender, System.Windows.DragEventArgs e)
    {
        _isExternalFileDragging = false;
        ShelfDashedBorder.Stroke = CreateFrozenBrush(Color.FromArgb(107, 10, 132, 255));
        ShelfDropZone.Background = CreateFrozenBrush(Color.FromArgb(13, 255, 255, 255));
        ShelfDropLabel.Text = "Kéo thả ảnh, PDF, tài liệu vào đây để giữ tạm";

        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        e.Handled = true;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] dropped)
            AddFilesToShelf(dropped);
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
        if (_settings.ShelfFiles.Count > 20) _settings.ShelfFiles = _settings.ShelfFiles.Take(20).ToList();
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
        ShelfCountHint.Text = count > 0 ? $"{count} file đang giữ · kéo thả sang Zalo, Chrome, VS Code" : "0 file đang giữ tạm";
        ShelfEmptyHint.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShelfScrollViewer.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShelfClearBtn.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var filePath in _settings.ShelfFiles)
            ShelfItemsPanel.Children.Add(CreateShelfTile(filePath));
    }

    private UIElement CreateShelfTile(string filePath)
    {
        string name = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(name)) name = filePath;
        string ext = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();
        if (string.IsNullOrEmpty(ext)) ext = Directory.Exists(filePath) ? "DIR" : "FILE";
        if (ext.Length > 4) ext = ext[..4];

        var tile = new Border
        {
            Width = 96,
            Height = 84,
            CornerRadius = new CornerRadius(14),
            Background = CreateFrozenBrush(Color.FromArgb(20, 255, 255, 255)),
            BorderBrush = CreateFrozenBrush(Color.FromArgb(36, 255, 255, 255)),
            BorderThickness = new Thickness(0.9),
            Margin = new Thickness(0, 0, 10, 0),
            Padding = new Thickness(6),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = $"{filePath}\n(Kéo ra ngoài để thả · Double-click để mở)"
        };

        var root = new Grid();
        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };

        UIElement visualBadge;
        ImageSource? imgPreview = LoadImageThumbnailOnly(filePath);
        if (imgPreview != null)
        {
            var imgContainer = new Border
            {
                Width = 38,
                Height = 38,
                CornerRadius = new CornerRadius(10),
                BorderBrush = CreateFrozenBrush(Color.FromArgb(52, 255, 255, 255)),
                BorderThickness = new Thickness(0.8),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            };
            var innerGrid = new Grid
            {
                Clip = new RectangleGeometry(new Rect(0, 0, 36.4, 36.4), 9.2, 9.2)
            };
            var previewImg = new System.Windows.Controls.Image
            {
                Source = imgPreview,
                Stretch = Stretch.UniformToFill
            };
            RenderOptions.SetBitmapScalingMode(previewImg, BitmapScalingMode.HighQuality);
            innerGrid.Children.Add(previewImg);
            imgContainer.Child = innerGrid;
            visualBadge = imgContainer;
        }
        else
        {
            // Authentic Figma v4.0 Apple Color-Coded Extension Squircle Badge (38x38, r=10)
            Color accent = ext switch
            {
                "PDF" => Color.FromRgb(255, 55, 95),
                "PNG" or "JPG" or "JPEG" or "WEBP" or "GIF" or "SVG" or "DOC" or "DOCX" or "TXT" or "MD" => Color.FromRgb(10, 132, 255),
                "CS" or "XAML" or "PY" or "JS" or "TS" or "JSON" or "HTML" or "CSS" or "M" or "CPP" => Color.FromRgb(191, 90, 242),
                "XLS" or "XLSX" or "CSV" => Color.FromRgb(48, 209, 88),
                "ZIP" or "RAR" or "7Z" or "MP4" or "MOV" or "DIR" => Color.FromRgb(255, 159, 10),
                _ => Color.FromRgb(100, 210, 255)
            };
            visualBadge = new Border
            {
                Width = 38,
                Height = 38,
                CornerRadius = new CornerRadius(10),
                Background = CreateFrozenBrush(Color.FromArgb(56, accent.R, accent.G, accent.B)),
                BorderBrush = CreateFrozenBrush(Color.FromArgb(130, accent.R, accent.G, accent.B)),
                BorderThickness = new Thickness(0.9),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Child = new TextBlock
                {
                    Text = ext,
                    Foreground = CreateFrozenBrush(Color.FromRgb(
                        (byte)Math.Min(255, accent.R + 55),
                        (byte)Math.Min(255, accent.G + 55),
                        (byte)Math.Min(255, accent.B + 55))),
                    FontSize = ext.Length >= 4 ? 9.5 : 10.5,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        var label = new TextBlock
        {
            Text = name,
            Foreground = CreateFrozenBrush(Color.FromArgb(230, 255, 255, 255)),
            FontSize = 9.5,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 84,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0)
        };

        stack.Children.Add(visualBadge);
        stack.Children.Add(label);
        root.Children.Add(stack);

        var removeBtn = new System.Windows.Controls.Button
        {
            Content = "×",
            Width = 16,
            Height = 16,
            FontSize = 10.5,
            FontWeight = FontWeights.Bold,
            Opacity = 0.65,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -3, -3, 0),
            Style = (Style)System.Windows.Application.Current.Resources["IslandIconButton"],
            Background = CreateFrozenBrush(Color.FromArgb(140, 18, 18, 24)),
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

    private static ImageSource? LoadImageThumbnailOnly(string filePath)
    {
        try
        {
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (File.Exists(filePath) && ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp")
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 76;
                bmp.UriSource = new Uri(filePath, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
        }
        catch { }
        return null;
    }

    private void ShelfAddBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Chọn file muốn giữ tạm", Multiselect = true };
        if (dlg.ShowDialog() == true) AddFilesToShelf(dlg.FileNames);
    }

    private void ShelfClearBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _settings.ShelfFiles.Clear();
        SettingsService.Save(_settings);
        RebuildShelfUi();
    }

    // ==================== SYSTEM MONITOR (ASYNC) ====================

    private async void UpdateSystemMonitorUiAsync()
    {
        if (_isSamplingSystem) return;
        _isSamplingSystem = true;
        try
        {
            var stats = await Task.Run(() => _systemMonitor.Sample());
            SysCpuText.Text = $"{stats.CpuPercent:F0}%";
            SysCpuSubText.Text = $"{Environment.ProcessorCount} luồng · {(stats.CpuPercent < 40 ? "Mát" : stats.CpuPercent < 75 ? "Ổn định" : "Tải cao")}";
            SysRamText.Text = $"{stats.RamUsedGb:F1} GB";
            SysRamSubText.Text = $"{stats.RamPercent:F0}% / {stats.RamTotalGb:F0} GB";
            SysNetDownText.Text = $"↓ {SystemMonitorService.FormatSpeed(stats.DownloadBytesPerSec)}";
            SysNetUpText.Text = $"↑ {SystemMonitorService.FormatSpeed(stats.UploadBytesPerSec)}";

            UpdateCircularArc(SysCpuRingArc, 44.0, 4.8, stats.CpuPercent / 100.0);
            UpdateCircularArc(SysRamRingArc, 44.0, 4.8, stats.RamPercent / 100.0);

            try
            {
                var power = Forms.SystemInformation.PowerStatus;
                if (power.BatteryChargeStatus != Forms.BatteryChargeStatus.NoSystemBattery)
                {
                    double frac = Math.Clamp(power.BatteryLifePercent, 0.0, 1.0);
                    int pct = (int)Math.Round(frac * 100);
                    bool charging = power.PowerLineStatus == Forms.PowerLineStatus.Online;
                    string status = charging ? "Đang sạc" : "Dùng pin";
                    SysPowerText.Text = $"{pct}% · {status}";
                    SysBatteryIconPanel.Visibility = Visibility.Visible;
                    ApplyIosBatteryPill(SysBatteryBody, SysBatteryFill, SysBatteryNub, 16.5, frac, charging, pct <= 20);
                }
                else
                {
                    SysPowerText.Text = "Nguồn AC (Desktop)";
                    SysBatteryIconPanel.Visibility = Visibility.Collapsed;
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

    private void UpdateClockAndBattery(bool triggerHud)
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

        ExpandedIdleSubtitle.Text = (_idleWallpaperIsVideo && _settings.ShowIdleWallpaper)
            ? "Nền động Furina · Sẵn sàng phát nhạc"
            : "Sẵn sàng phát nhạc";

        try
        {
            var power = Forms.SystemInformation.PowerStatus;
            if (power.BatteryChargeStatus != Forms.BatteryChargeStatus.NoSystemBattery)
            {
                double frac = Math.Clamp(power.BatteryLifePercent, 0.0, 1.0);
                int pct = (int)Math.Round(frac * 100);
                bool charging = power.PowerLineStatus == Forms.PowerLineStatus.Online;

                if (_lastPowerOnline.HasValue && _lastPowerOnline.Value != charging && triggerHud)
                {
                    if (charging)
                        ShowSystemLiveHud("Đang sạc pin", $"{pct}%", Color.FromRgb(48, 209, 88), isChargingBolt: true, ringFraction: frac);
                    else
                        ShowSystemLiveHud("Đã rút sạc", $"{pct}%", Color.FromRgb(255, 159, 10), isChargingBolt: false, ringFraction: frac);
                }
                _lastPowerOnline = charging;

                if (charging) _lowBatteryAlertShown = false;
                else if (pct <= 20 && !_lowBatteryAlertShown && triggerHud)
                {
                    _lowBatteryAlertShown = true;
                    ShowSystemLiveHud("Pin yếu · Hãy cắm sạc", $"{pct}%", Color.FromRgb(255, 69, 58), isChargingBolt: false, ringFraction: frac);
                }

                IdleBatteryIconPanel.Visibility = Visibility.Visible;
                ExpandedBatteryIconPanel.Visibility = Visibility.Visible;
                SysBatteryIconPanel.Visibility = Visibility.Visible;
                IdleBatteryText.Text = $"{pct}%";
                ExpandedBatteryText.Text = charging ? $"Đang sạc {pct}%" : $"{pct}%";
                ExpandedBatteryText.Foreground = CreateFrozenBrush(
                    charging ? Color.FromArgb(242, 48, 209, 88)
                    : pct <= 20 ? Color.FromRgb(255, 69, 58)
                    : Color.FromArgb(232, 255, 255, 255));
                SysPowerText.Text = $"{pct}% · {(charging ? "Đang sạc" : "Dùng pin")}";

                bool isLow = pct <= 20;
                ApplyIosBatteryPill(IdleBatteryBody, IdleBatteryFill, IdleBatteryNub, 18.4, frac, charging, isLow);
                ApplyIosBatteryPill(ExpandedBatteryBody, ExpandedBatteryFill, ExpandedBatteryNub, 18.4, frac, charging, isLow);
                ApplyIosBatteryPill(SysBatteryBody, SysBatteryFill, SysBatteryNub, 16.5, frac, charging, isLow);
            }
            else
            {
                IdleBatteryIconPanel.Visibility = Visibility.Collapsed;
                ExpandedBatteryIconPanel.Visibility = Visibility.Collapsed;
                SysBatteryIconPanel.Visibility = Visibility.Collapsed;
                IdleBatteryText.Text = now.ToString("dd/MM");
                ExpandedBatteryText.Text = "Desktop";
                ExpandedBatteryText.Foreground = CreateFrozenBrush(Color.FromArgb(232, 255, 255, 255));
            }
        }
        catch { }
    }

    private static void ApplyIosBatteryPill(Border body, Border fill, Border nub, double maxFillWidth, double fraction, bool charging, bool isLow)
    {
        Color fillColor, borderColor, bgColor;
        if (charging)
        {
            fillColor = Color.FromRgb(48, 209, 88);
            borderColor = Color.FromArgb(184, 48, 209, 88);
            bgColor = Color.FromArgb(40, 48, 209, 88);
        }
        else if (isLow)
        {
            fillColor = Color.FromRgb(255, 69, 58);
            borderColor = Color.FromArgb(184, 255, 69, 58);
            bgColor = Color.FromArgb(40, 255, 69, 58);
        }
        else
        {
            fillColor = Color.FromArgb(235, 255, 255, 255);
            borderColor = Color.FromArgb(140, 255, 255, 255);
            bgColor = Color.FromArgb(22, 255, 255, 255);
        }

        body.Background = CreateFrozenBrush(bgColor);
        body.BorderBrush = CreateFrozenBrush(borderColor);
        nub.Background = CreateFrozenBrush(borderColor);
        fill.Background = CreateFrozenBrush(fillColor);
        fill.Width = Math.Max(2.5, maxFillWidth * Math.Clamp(fraction, 0.0, 1.0));
    }

    private void UpdateVolumeDisplay(bool triggerHud = false)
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

        double idleTrackW = IdleVolTrack.ActualWidth > 0 ? IdleVolTrack.ActualWidth : 300;
        IdleVolFill.Width = muted ? 0 : idleTrackW * vol;

        VolumeHudPercent.Text = muted ? "0%" : $"{pct}%";
        double hudMaxW = VolumeHudTrack.ActualWidth > 10 ? VolumeHudTrack.ActualWidth : Math.Max(40, IslandShell.ActualWidth - 96);
        VolumeHudFill.Width = muted ? 0 : hudMaxW * vol;

        if (triggerHud) ShowVolumeHudBriefly();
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
        UpdateVolumeDisplay(triggerHud: false);
        if (_currentState is IslandVisualState.Tucked or IslandVisualState.IdlePill or IslandVisualState.CompactAudio)
        {
            _isVolumeHudVisible = true;
            RootShellHost.Margin = new Thickness(0, 3, 0, 0);
            SetTimerHighFreq(true);
            ApplyActiveViewVisibility();
            double s = _settings.GetScaleFactor();
            IslandShell.BeginAnimation(WidthProperty, new DoubleAnimation(252 * s, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
            IslandShell.BeginAnimation(HeightProperty, new DoubleAnimation(36 * s, TimeSpan.FromMilliseconds(200)));
            _volumeHudTimer.Stop();
            _volumeHudTimer.Start();
        }
    }

    // ==================== APP NOTIFICATIONS LIVE BANNER & CENTER ====================

    private void OnAppNotificationReceived(AppNotificationItem item)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_settings.ShowAppNotifications || _isManuallyHidden) return;

            if (_currentState != IslandVisualState.Expanded || _activeTab != 5)
            {
                _unreadNotifCount++;
                NotifUnreadDot.Visibility = Visibility.Visible;
            }

            if (_currentState != IslandVisualState.Expanded)
            {
                ShowNotificationBanner(item);
            }
            else if (_activeTab == 5)
            {
                RebuildNotificationsUi();
            }
        });
    }

    private void ShowNotificationBanner(AppNotificationItem item)
    {
        var accent = item.AccentColor;
        var (realIcon, shellName, needsLightBacking) = item.AppIcon != null
            ? (item.AppIcon, (string?)null, false)
            : AppIconResolver.Resolve(item.AppId, item.ToastImagePath);

        if (realIcon != null)
        {
            NotifAppIconImage.Source = realIcon;
            NotifAppIconImage.Visibility = Visibility.Visible;
            NotifBadgeText.Visibility = Visibility.Collapsed;
            // Give dark monochrome logos (e.g. ChatGPT black swirl, GitHub) a crisp white Apple squircle backing
            NotifBadgeBorder.Background = needsLightBacking
                ? CreateFrozenBrush(Color.FromArgb(242, 255, 255, 255))
                : CreateFrozenBrush(Color.FromArgb(26, accent.R, accent.G, accent.B));
            NotifBadgeBorder.BorderBrush = needsLightBacking
                ? CreateFrozenBrush(Color.FromArgb(140, accent.R, accent.G, accent.B))
                : CreateFrozenBrush(Color.FromArgb(92, accent.R, accent.G, accent.B));
        }
        else
        {
            NotifAppIconImage.Source = null;
            NotifAppIconImage.Visibility = Visibility.Collapsed;
            NotifBadgeText.Visibility = Visibility.Visible;
            NotifBadgeText.Text = item.BadgeText;
            NotifBadgeText.Foreground = CreateFrozenBrush(Color.FromRgb(
                (byte)Math.Min(255, accent.R + 65),
                (byte)Math.Min(255, accent.G + 65),
                (byte)Math.Min(255, accent.B + 65)));
            NotifBadgeBorder.Background = CreateFrozenBrush(Color.FromArgb(56, accent.R, accent.G, accent.B));
            NotifBadgeBorder.BorderBrush = CreateFrozenBrush(Color.FromArgb(145, accent.R, accent.G, accent.B));
        }

        string displayApp = ResolveDisplayAppName(item.AppName, shellName);
        NotifAppNameText.Text = displayApp;
        NotifAppNameText.Foreground = CreateFrozenBrush(accent);
        NotifTitleText.Text = string.IsNullOrWhiteSpace(item.Title) ? displayApp : item.Title;
        NotifBodyText.Text = item.Body;
        NotifBodyText.Visibility = string.IsNullOrWhiteSpace(item.Body) ? Visibility.Collapsed : Visibility.Visible;
        NotifTimeText.Text = "Vừa xong";

        _notifBorderColor = accent;
        _isNotifHudVisible = true;
        _isSystemHudVisible = false;
        _isVolumeHudVisible = false;
        RootShellHost.Margin = new Thickness(0, 3, 0, 0);
        SetTimerHighFreq(true);
        ApplyActiveViewVisibility();

        double s = _settings.GetScaleFactor();
        double targetW = 368 * s;
        double targetH = (string.IsNullOrWhiteSpace(item.Body) ? 48 : 58) * s;
        IslandShell.BeginAnimation(WidthProperty, new DoubleAnimation(targetW, TimeSpan.FromMilliseconds(280))
        {
            EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.20 }
        });
        IslandShell.BeginAnimation(HeightProperty, new DoubleAnimation(targetH, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.16 }
        });

        _notifHudTimer.Stop();
        _notifHudTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(_settings.NotificationDurationSeconds, 3.0, 10.0));
        _notifHudTimer.Start();
    }

    private void DismissNotificationHud()
    {
        if (!_isNotifHudVisible) return;
        _notifHudTimer.Stop();
        _isNotifHudVisible = false;
        ApplyActiveViewVisibility();
        if (_currentState != IslandVisualState.Expanded)
            AnimateToCurrentStateSize(isExpanding: false);
    }

    private static string ResolveDisplayAppName(string classifiedName, string? shellDisplayName)
    {
        // Keep friendly website/service names (e.g. ChatGPT, DeepSeek, Zalo Web, github.com),
        // otherwise prefer official Windows Shell display name when clean.
        if (string.IsNullOrWhiteSpace(shellDisplayName)) return classifiedName;
        if (classifiedName is "Thông báo" or "App" or "Application") return shellDisplayName.Trim();
        return classifiedName;
    }

    public void ShowSampleNotification()
    {
        // Uses REAL installed AUMIDs so AppIconResolver loads each app's authentic Windows Shell icon!
        var samples = new (string AppId, string AppName, string Badge, Color Accent, string Title, string Body)[]
        {
            ("electron.app.Antigravity", "Antigravity", "AG", Color.FromRgb(56, 189, 248),
             "Agent finished task", "Đã hoàn thành tích hợp icon thật của từng app cho Dynamic Island!"),
            ("OpenAI.Codex_2p2nqsd0c76g0!App", "ChatGPT", "AI", Color.FromRgb(16, 163, 127),
             "Đã trả lời xong", "Bản tóm tắt giải thuật điều chế AM và code MATLAB của bạn đã sẵn sàng."),
            ("com.deepseek.dsh", "DeepSeek", "DS", Color.FromRgb(77, 107, 254),
             "DeepSeek-R1 hoàn tất", "Đã phân tích xong bài toán và tối ưu độ phức tạp xuống O(n log n)."),
            ("com.vng.zalo", "Zalo", "ZL", Color.FromRgb(0, 104, 255),
             "Tin nhắn mới", "Nhớ gửi file báo cáo MATLAB trước 5h chiều nay nha!"),
            ("com.squirrel.Discord.Discord", "Discord", "DC", Color.FromRgb(88, 101, 242),
             "Kênh #general", "Có người vừa nhắc tên bạn trong server.")
        };

        var pick = samples[_sampleNotifIndex % samples.Length];
        _sampleNotifIndex++;

        var item = new AppNotificationItem(
            Id: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            AppId: pick.AppId,
            AppName: pick.AppName,
            BadgeText: pick.Badge,
            AccentColor: pick.Accent,
            Title: pick.Title,
            Body: pick.Body,
            ReceivedAtLocal: DateTime.Now,
            IsSystemNoise: false);

        // Collapse briefly if not actively hovering on the island so the user immediately sees the live pill pop
        if (_currentState == IslandVisualState.Expanded && !_isHovered)
        {
            _isPinnedOpen = false;
            _currentState = HasActiveAudioOrMedia() ? IslandVisualState.CompactAudio : IslandVisualState.IdlePill;
        }

        _notificationService.AddSyntheticNotification(item);
    }

    private void RebuildNotificationsUi()
    {
        NotifHistoryPanel.Children.Clear();
        var items = _notificationService.History;
        NotifCountLabel.Text = $"· {items.Count} tin";
        NotifEmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var item in items)
        {
            var accent = item.AccentColor;
            var card = new Border
            {
                Background = CreateFrozenBrush(Color.FromArgb(18, 255, 255, 255)),
                BorderBrush = CreateFrozenBrush(Color.FromArgb(30, 255, 255, 255)),
                BorderThickness = new Thickness(0.8),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(9, 7, 9, 7),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var (realIcon, shellName, needsLightBacking) = item.AppIcon != null
                ? (item.AppIcon, (string?)null, false)
                : AppIconResolver.Resolve(item.AppId, item.ToastImagePath);
            string displayApp = ResolveDisplayAppName(item.AppName, shellName);

            UIElement badgeChild;
            if (realIcon != null)
            {
                var imgHost = new Grid
                {
                    Width = 22,
                    Height = 22,
                    Clip = new RectangleGeometry(new Rect(0, 0, 22, 22), 5.5, 5.5),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var img = new System.Windows.Controls.Image
                {
                    Source = realIcon,
                    Width = 22,
                    Height = 22,
                    Stretch = Stretch.Uniform
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                imgHost.Children.Add(img);
                badgeChild = imgHost;
            }
            else
            {
                badgeChild = new TextBlock
                {
                    Text = item.BadgeText,
                    Foreground = CreateFrozenBrush(Color.FromRgb(
                        (byte)Math.Min(255, accent.R + 65),
                        (byte)Math.Min(255, accent.G + 65),
                        (byte)Math.Min(255, accent.B + 65))),
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            var badge = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(8.5),
                Background = realIcon != null && needsLightBacking
                    ? CreateFrozenBrush(Color.FromArgb(242, 255, 255, 255))
                    : CreateFrozenBrush(Color.FromArgb(realIcon != null ? (byte)24 : (byte)52, accent.R, accent.G, accent.B)),
                BorderBrush = CreateFrozenBrush(Color.FromArgb(realIcon != null ? (byte)95 : (byte)130, accent.R, accent.G, accent.B)),
                BorderThickness = new Thickness(0.85),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 9, 0),
                Child = badgeChild
            };
            Grid.SetColumn(badge, 0);

            var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(content, 1);

            var topRow = new Grid();
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleStack = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            titleStack.Children.Add(new TextBlock
            {
                Text = displayApp,
                Foreground = CreateFrozenBrush(accent),
                FontSize = 9.8,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center
            });
            titleStack.Children.Add(new TextBlock
            {
                Text = " · ",
                Foreground = CreateFrozenBrush(Color.FromArgb(95, 255, 255, 255)),
                FontSize = 9.8,
                VerticalAlignment = VerticalAlignment.Center
            });
            titleStack.Children.Add(new TextBlock
            {
                Text = item.Title,
                Foreground = CreateFrozenBrush(Color.FromArgb(245, 255, 255, 255)),
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 215,
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetColumn(titleStack, 0);

            var timeBlock = new TextBlock
            {
                Text = FormatRelativeTime(item.ReceivedAtLocal),
                Foreground = CreateFrozenBrush(Color.FromArgb(115, 255, 255, 255)),
                FontSize = 9.2,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            };
            Grid.SetColumn(timeBlock, 1);

            topRow.Children.Add(titleStack);
            topRow.Children.Add(timeBlock);
            content.Children.Add(topRow);

            if (!string.IsNullOrWhiteSpace(item.Body))
            {
                content.Children.Add(new TextBlock
                {
                    Text = item.Body,
                    Foreground = CreateFrozenBrush(Color.FromArgb(178, 255, 255, 255)),
                    FontSize = 10,
                    TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 29,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 2, 0, 0)
                });
            }

            grid.Children.Add(badge);
            grid.Children.Add(content);
            card.Child = grid;
            NotifHistoryPanel.Children.Add(card);
        }
    }

    private static string FormatRelativeTime(DateTime localTime)
    {
        var diff = DateTime.Now - localTime;
        if (diff.TotalSeconds < 45) return "Vừa xong";
        if (diff.TotalMinutes < 60) return $"{(int)Math.Max(1, diff.TotalMinutes)}p trước";
        if (diff.TotalHours < 24) return localTime.ToString("HH:mm");
        return localTime.ToString("dd/MM HH:mm");
    }

    private void NotificationBellBtn_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_activeTab == 5)
            SelectTab(_lastTabBeforeNotif, animate: true);
        else
            SelectTab(5, animate: true);
    }

    private void NotificationHudView_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && FindParent<System.Windows.Controls.Button>(dep) != null)
            return;
        e.Handled = true;
        _notifHudTimer.Stop();
        _isNotifHudVisible = false;
        _isPinnedOpen = false;
        _isHovered = true;
        SelectTab(5, animate: true);
        EvaluateVisualState();
    }

    private void NotifDismissBtn_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        DismissNotificationHud();
    }

    private void NotifTestBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        // Collapse cleanly so the user immediately sees the live notification pill pop!
        _isHovered = false;
        _isPinnedOpen = false;
        _currentState = HasActiveAudioOrMedia() ? IslandVisualState.CompactAudio : IslandVisualState.IdlePill;
        ShowSampleNotification();
    }

    private void NotifClearAllBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _unreadNotifCount = 0;
        NotifUnreadDot.Visibility = Visibility.Collapsed;
        _notificationService.ClearHistory();
    }

    // ==================== INTERACTION & WIN32 1:1 DRAG ====================

    private void IslandShell_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isHovered = true;
        SetTimerHighFreq(true);
        _collapseDelayTimer.Stop();
        _noteIdleCollapseTimer.Stop();

        // While a live notification banner is displayed, hovering pauses auto-dismiss so user can read or click it!
        if (_isNotifHudVisible && _currentState != IslandVisualState.Expanded)
        {
            _notifHudTimer.Stop();
            return;
        }

        _isVolumeHudVisible = false;
        _isSystemHudVisible = false;
        EvaluateVisualState();
    }

    private void IslandShell_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isDragging) return;
        _isHovered = false;

        if (_isNotifHudVisible && _currentState != IslandVisualState.Expanded)
        {
            _notifHudTimer.Stop();
            _notifHudTimer.Interval = TimeSpan.FromMilliseconds(1300);
            _notifHudTimer.Start();
            return;
        }

        if (_isEditingNote)
        {
            // If user clicked Quick Note without typing, release focus & collapse quickly (650ms).
            // If they were actively typing, give a 2s grace window after last keystroke before collapsing.
            _noteIdleCollapseTimer.Stop();
            _noteIdleCollapseTimer.Interval = TimeSpan.FromMilliseconds(_noteTypedSinceFocus ? 2000 : 650);
            _noteIdleCollapseTimer.Start();
            return;
        }

        _collapseDelayTimer.Stop();
        _collapseDelayTimer.Start();
    }

    private void IslandShell_MouseDown(object sender, MouseButtonEventArgs e)
    {
        // Middle-Click anywhere on Dynamic Island toggles manual Tuck (8px top handle) / Untuck instantly!
        if (e.ChangedButton == MouseButton.Middle)
        {
            e.Handled = true;
            _isManuallyTucked = !_isManuallyTucked;
            if (_isManuallyTucked)
            {
                _isHovered = false;
                _isPinnedOpen = false;
            }
            EvaluateVisualState();
        }
    }

    private void IslandShell_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep)
        {
            if (FindParent<System.Windows.Controls.Button>(dep) != null) return;
            if (IsInsideElement(dep, TabNavCapsule)
                || IsInsideElement(dep, LiveLyricBar)
                || IsInsideElement(dep, SeekBarContainer)
                || IsInsideElement(dep, IdleVolTrack)
                || IsInsideElement(dep, ShelfItemsPanel)
                || IsInsideElement(dep, QuickNoteBox)
                || IsInsideElement(dep, ClipboardListPanel)
                || IsInsideElement(dep, ExpandedScheduleContent)
                || IsInsideElement(dep, ExpandedAiContent)
                || IsInsideElement(dep, NotifHistoryPanel)
                || IsInsideElement(dep, NotificationHudView))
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

        if (_currentState is IslandVisualState.Tucked or IslandVisualState.IdlePill or IslandVisualState.CompactAudio)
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
        if (_currentState == IslandVisualState.Expanded && (_activeTab == 1 || _activeTab == 3 || _activeTab == 5 || _activeTab == 6 || _activeTab == 7))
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
            SelectTab(idx, animate: true);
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
        UpdateVolumeDisplay(triggerHud: false);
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

    /// <summary>
    /// Computes a crisp Apple Watch / Activity-style clockwise circular progress arc starting at 12 o'clock.
    /// </summary>
    private static void UpdateCircularArc(System.Windows.Shapes.Path arcPath, double size, double strokeThickness, double fraction)
    {
        double f = Math.Clamp(fraction, 0.0, 0.9995);
        if (f < 0.015) f = 0.015; // subtle visible dot even at 0%

        double cx = size / 2.0;
        double cy = size / 2.0;
        double r = (size - strokeThickness) / 2.0;

        double angleRad = (f * 360.0 - 90.0) * Math.PI / 180.0;
        var startPt = new System.Windows.Point(cx, cy - r);
        var endPt = new System.Windows.Point(cx + r * Math.Cos(angleRad), cy + r * Math.Sin(angleRad));

        var fig = new PathFigure { StartPoint = startPt, IsClosed = false, IsFilled = false };
        fig.Segments.Add(new ArcSegment
        {
            Point = endPt,
            Size = new System.Windows.Size(r, r),
            IsLargeArc = f > 0.5,
            SweepDirection = SweepDirection.Clockwise,
            IsStroked = true
        });

        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        geo.Freeze();
        arcPath.Data = geo;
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
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _animTimer.Stop();
        _collapseDelayTimer.Stop();
        _volumeHudTimer.Stop();
        _systemHudTimer.Stop();
        _notifHudTimer.Stop();
        _noteSaveTimer.Stop();
        _noteIdleCollapseTimer.Stop();
        _trackLookupTimer.Stop();
        _slowTimer.Stop();
        StopBackdropVideo();
        _youtubeThumb.ThumbnailReady -= OnYouTubeThumbnailReady;
        _notificationService.NotificationReceived -= OnAppNotificationReceived;
        _notificationService.Dispose();
        _aiCts?.Cancel();
        _bluetoothService.Dispose();
        _downloadService.Dispose();
        _scheduleService.Dispose();
        _geminiService.Dispose();
        _clipboardService.Dispose();
        _youtubeThumb.Dispose();
        _mediaService.Dispose();
        _spectrumService.Dispose();
        _audioService.Dispose();
        _lyricsService.Dispose();
        _weatherService.Dispose();
        base.OnClosed(e);
    }
}
