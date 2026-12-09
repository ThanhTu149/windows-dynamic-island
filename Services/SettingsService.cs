using System.IO;
using System.Text.Json;
using WindowsDynamicIsland.Models;

namespace WindowsDynamicIsland.Services;

public static class SettingsService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string AppDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WindowsDynamicIsland");

    public static string SettingsPath => Path.Combine(AppDataDir, "settings.json");
    private static string LegacyPositionPath => Path.Combine(AppDataDir, "position.json");

    public static AppSettings Load()
    {
        AppSettings settings = new();
        bool existed = false;

        try
        {
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath));
                if (loaded != null)
                {
                    settings = loaded;
                    existed = true;
                }
            }
        }
        catch { }

        // Migrate legacy v1 position.json if needed
        if (settings.SavedLeft == null && File.Exists(LegacyPositionPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(LegacyPositionPath));
                if (doc.RootElement.TryGetProperty("Left", out var l) && doc.RootElement.TryGetProperty("Top", out var t))
                {
                    settings.SavedLeft = l.GetDouble();
                    settings.SavedTop = t.GetDouble();
                }
            }
            catch { }
        }

        // Auto-upgrade local Furina wallpaper to animated MP4 if present on user's machine
        string localMp4 = Path.Combine(AppDataDir, "furina_idle.mp4");
        string localPng = Path.Combine(AppDataDir, "furina_idle.png");
        if (!existed && string.IsNullOrWhiteSpace(settings.IdleWallpaperPath))
        {
            if (File.Exists(localMp4))
            {
                settings.IdleWallpaperPath = localMp4;
                settings.IdleGreeting = "Chào DuDu ✨";
                Save(settings);
            }
            else if (File.Exists(localPng))
            {
                settings.IdleWallpaperPath = localPng;
                settings.IdleGreeting = "Chào DuDu ✨";
                Save(settings);
            }
        }
        else if (existed && string.Equals(settings.IdleWallpaperPath, localPng, StringComparison.OrdinalIgnoreCase) && File.Exists(localMp4))
        {
            settings.IdleWallpaperPath = localMp4;
            Save(settings);
        }

        // Prune non-existent shelf files
        settings.ShelfFiles = settings.ShelfFiles
            .Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();

        return settings;
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, JsonOpts));
        }
        catch { }
    }
}
