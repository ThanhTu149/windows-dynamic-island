namespace WindowsDynamicIsland.Models;

public sealed class AppSettings
{
    // Appearance & layout
    public string ScalePreset { get; set; } = "Standard"; // Compact, Standard, Large
    public double CornerRadiusMax { get; set; } = 30.0;
    public double BackdropBlurRadius { get; set; } = 18.0;
    public double BackdropOpacity { get; set; } = 0.88;
    public double BackdropDarkness { get; set; } = 0.58;
    public bool LockPosition { get; set; } = false;
    public bool AutoHideOnFullscreen { get; set; } = false;
    public double? SavedLeft { get; set; }
    public double? SavedTop { get; set; }

    // FFT Audio Visualizer
    public string VisualizerStyle { get; set; } = "Mirror7"; // Bars5, Mirror7, Wave9
    public string VisualizerColorMode { get; set; } = "Artwork"; // Artwork, Custom, Rainbow
    public string CustomAccentHex { get; set; } = "#60A5FA";
    public double VisualizerSensitivity { get; set; } = 1.15;
    public bool BassGlowBorder { get; set; } = true;

    // Idle Personalization
    public bool ShowIdleWallpaper { get; set; } = true;
    public string IdleWallpaperPath { get; set; } = "";
    public string IdleGreeting { get; set; } = "Dynamic Island";

    // Pomodoro defaults
    public int PomodoroFocusMinutes { get; set; } = 25;
    public int PomodoroBreakMinutes { get; set; } = 5;

    // File Shelf persisted paths
    public List<string> ShelfFiles { get; set; } = new();

    public double GetScaleFactor() => ScalePreset switch
    {
        "Compact" => 0.90,
        "Large" => 1.12,
        _ => 1.0
    };
}
