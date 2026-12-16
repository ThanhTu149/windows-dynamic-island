namespace WindowsDynamicIsland.Models;

public sealed class AppSettings
{
    // Appearance & layout
    public string ScalePreset { get; set; } = "Standard"; // Compact, Standard, Large
    public double CornerRadiusMax { get; set; } = 34.0;
    public double BackdropBlurRadius { get; set; } = 4.0;
    public double BackdropOpacity { get; set; } = 0.88;
    public double BackdropDarkness { get; set; } = 0.46;
    public bool LockPosition { get; set; } = false;
    public bool AutoHideOnFullscreen { get; set; } = false;
    public string TopTabDodgeMode { get; set; } = "AutoTuck"; // AutoTuck, AltOnly, Off
    public double? SavedLeft { get; set; }
    public double? SavedTop { get; set; }

    // FFT Audio Visualizer & Border Style (v4.0 Apple Liquid Glass & Aurora AI)
    public string VisualizerStyle { get; set; } = "Mirror7"; // Bars5, Mirror7, Wave9
    public string VisualizerColorMode { get; set; } = "Rainbow"; // Artwork, Custom, Rainbow (Aurora Spectrum)
    public string CustomAccentHex { get; set; } = "#0A84FF";
    public double VisualizerSensitivity { get; set; } = 1.15;
    public string BorderStyle { get; set; } = "Aurora"; // Aurora, BassGlow, Minimal
    public bool BassGlowBorder { get; set; } = true;

    // v3.0 / v3.2 / v4.1 Live Lyrics, System HUD, App Notifications & Dynamic Motion
    public bool ShowLiveLyrics { get; set; } = true;
    public double LyricsOffsetSeconds { get; set; } = 0.0;
    public bool ShowSystemLiveHud { get; set; } = true;
    public bool ShowAppNotifications { get; set; } = true;
    public bool FilterSystemNotifications { get; set; } = true;
    public double NotificationDurationSeconds { get; set; } = 5.5;
    public bool ShowWeather { get; set; } = true;
    public string WeatherCity { get; set; } = ""; // Empty = auto-detect by IP
    public bool AnimateAlbumArt { get; set; } = true;
    public bool LiveVideoBackdrop { get; set; } = true;

    // Idle Personalization (supports PNG/JPG/WEBP/GIF & MP4 video!)
    public bool ShowIdleWallpaper { get; set; } = true;
    public string IdleWallpaperPath { get; set; } = "";
    public string IdleGreeting { get; set; } = "Dynamic Island";

    // Pomodoro defaults
    public int PomodoroFocusMinutes { get; set; } = 25;
    public int PomodoroBreakMinutes { get; set; } = 5;

    // Quick Note & File Shelf persisted state
    public string QuickNoteText { get; set; } = "";
    public List<string> ShelfFiles { get; set; } = new();

    // v4.4 Live Activities: privacy dot, downloads, Bluetooth headphones
    public bool ShowPrivacyIndicator { get; set; } = true;
    public bool ShowDownloadActivity { get; set; } = true;
    public bool ShowBluetoothHud { get; set; } = true;

    // v4.4 Schedule / deadlines
    public bool ScheduleReminders { get; set; } = true;
    public int ScheduleReminderMinutes { get; set; } = 10;
    public string ScheduleIcsUrl { get; set; } = "";
    public List<ScheduleItem> ScheduleItems { get; set; } = new();

    // v4.4 Quick AI (Gemini). API key is stored DPAPI-encrypted (current Windows user only).
    public string GeminiApiKeyProtected { get; set; } = "";
    public string GeminiModel { get; set; } = "gemini-flash-lite-latest";

    public double GetScaleFactor() => ScalePreset switch
    {
        "Compact" => 0.90,
        "Large" => 1.12,
        _ => 1.0
    };
}
