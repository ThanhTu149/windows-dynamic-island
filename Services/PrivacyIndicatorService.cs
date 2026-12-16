using System.IO;
using Microsoft.Win32;

namespace WindowsDynamicIsland.Services;

/// <summary>
/// iPhone-style privacy indicator: detects which apps are using the microphone or camera right now.
/// Reads Windows' own CapabilityAccessManager consent store (an app is "in use" while
/// LastUsedTimeStop == 0). Polled once per second from the existing slow timer: ~0.2 ms, no threads.
/// </summary>
public sealed class PrivacyIndicatorService
{
    private const string BaseKey = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore";
    private static readonly string OwnExe = (Environment.ProcessPath ?? "").Replace('\\', '#');

    public IReadOnlyList<string> MicApps { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<string> CameraApps { get; private set; } = Array.Empty<string>();

    public bool MicInUse => MicApps.Count > 0;
    public bool CameraInUse => CameraApps.Count > 0;

    /// <summary>Raised with (isCamera, appName) when a new app starts using the mic or camera.</summary>
    public event Action<bool, string>? UsageStarted;

    public void Poll()
    {
        var mic = Scan("microphone");
        var cam = Scan("webcam");

        foreach (var app in cam)
            if (!CameraApps.Contains(app)) UsageStarted?.Invoke(true, app);
        foreach (var app in mic)
            if (!MicApps.Contains(app) && !cam.Contains(app)) UsageStarted?.Invoke(false, app);

        MicApps = mic;
        CameraApps = cam;
    }

    private static List<string> Scan(string capability)
    {
        var result = new List<string>(2);
        try
        {
            using var capKey = Registry.CurrentUser.OpenSubKey($@"{BaseKey}\{capability}");
            if (capKey == null) return result;

            foreach (string sub in capKey.GetSubKeyNames())
            {
                if (sub == "NonPackaged")
                {
                    using var np = capKey.OpenSubKey(sub);
                    if (np == null) continue;
                    foreach (string exe in np.GetSubKeyNames())
                    {
                        if (exe.Equals(OwnExe, StringComparison.OrdinalIgnoreCase)) continue;
                        using var k = np.OpenSubKey(exe);
                        if (IsActive(k)) AddUnique(result, FriendlyFromExePath(exe));
                    }
                }
                else
                {
                    using var k = capKey.OpenSubKey(sub);
                    if (IsActive(k)) AddUnique(result, FriendlyFromPackage(sub));
                }
            }
        }
        catch { }
        return result;
    }

    private static bool IsActive(RegistryKey? k)
    {
        if (k == null) return false;
        long start = ToLong(k.GetValue("LastUsedTimeStart"));
        long stop = ToLong(k.GetValue("LastUsedTimeStop"));
        return start > 0 && stop == 0;
    }

    private static long ToLong(object? v) => v switch
    {
        long l => l,
        int i => i,
        byte[] b when b.Length >= 8 => BitConverter.ToInt64(b, 0),
        _ => 0
    };

    private static void AddUnique(List<string> list, string name)
    {
        if (!string.IsNullOrWhiteSpace(name) && !list.Contains(name)) list.Add(name);
    }

    private static string FriendlyFromExePath(string regName)
    {
        string file = regName.Split('#').LastOrDefault() ?? regName;
        string stem = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
        return stem switch
        {
            "msedge" => "Edge",
            "chrome" => "Chrome",
            "firefox" => "Firefox",
            "brave" => "Brave",
            "discord" => "Discord",
            "zalocall" or "zalo" => "Zalo",
            "zoom" => "Zoom",
            "ms-teams" or "teams" => "Teams",
            "obs64" or "obs32" => "OBS",
            "telegram" => "Telegram",
            "messenger" => "Messenger",
            _ => stem.Length > 0 ? char.ToUpperInvariant(stem[0]) + stem[1..] : stem
        };
    }

    private static string FriendlyFromPackage(string pkg)
    {
        string name = pkg.Split('_')[0];
        string last = name.Split('.').LastOrDefault() ?? name;
        return last switch
        {
            "WindowsCamera" => "Camera",
            "WindowsSoundRecorder" => "Ghi âm",
            "MSTeams" => "Teams",
            _ => last
        };
    }
}
