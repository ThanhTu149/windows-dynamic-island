using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace WindowsDynamicIsland.Services;

public sealed class ActiveAudioAppInfo
{
    public string AppName { get; init; } = "";
    public string WindowTitle { get; init; } = "";
    public float PeakLevel { get; init; }
    public int ProcessId { get; init; }
}

public sealed class CoreAudioService : IDisposable
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private MMDevice? _device;
    private DateTime _lastDeviceCheck = DateTime.MinValue;
    private DateTime _lastSessionScan = DateTime.MinValue;
    private ActiveAudioAppInfo? _cachedTopApp;
    private readonly object _lock = new();

    private MMDevice? EnsureDevice()
    {
        if (_device == null || (DateTime.UtcNow - _lastDeviceCheck).TotalSeconds > 4)
        {
            _lastDeviceCheck = DateTime.UtcNow;
            try
            {
                var fresh = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                if (_device == null || _device.ID != fresh.ID)
                {
                    _device?.Dispose();
                    _device = fresh;
                }
                else
                {
                    fresh.Dispose();
                }
            }
            catch
            {
                _device = null;
            }
        }
        return _device;
    }

    public float GetMasterPeak()
    {
        lock (_lock)
        {
            try
            {
                var dev = EnsureDevice();
                if (dev == null) return 0f;
                return Math.Clamp(dev.AudioMeterInformation.MasterPeakValue, 0f, 1f);
            }
            catch
            {
                _device = null;
                return 0f;
            }
        }
    }

    public (float Volume, bool Muted) GetMasterVolume()
    {
        lock (_lock)
        {
            try
            {
                var dev = EnsureDevice();
                if (dev == null) return (0.5f, false);
                return (dev.AudioEndpointVolume.MasterVolumeLevelScalar, dev.AudioEndpointVolume.Mute);
            }
            catch
            {
                return (0.5f, false);
            }
        }
    }

    public float AdjustMasterVolume(float delta)
    {
        lock (_lock)
        {
            try
            {
                var dev = EnsureDevice();
                if (dev == null) return 0.5f;
                float next = Math.Clamp(dev.AudioEndpointVolume.MasterVolumeLevelScalar + delta, 0f, 1f);
                dev.AudioEndpointVolume.MasterVolumeLevelScalar = next;
                if (next > 0.01f && dev.AudioEndpointVolume.Mute)
                {
                    dev.AudioEndpointVolume.Mute = false;
                }
                return next;
            }
            catch
            {
                return 0.5f;
            }
        }
    }

    public bool ToggleMute()
    {
        lock (_lock)
        {
            try
            {
                var dev = EnsureDevice();
                if (dev == null) return false;
                dev.AudioEndpointVolume.Mute = !dev.AudioEndpointVolume.Mute;
                return dev.AudioEndpointVolume.Mute;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Finds the loudest currently active audio-producing application (works for ANY app:
    /// Folia, games, Discord, browsers without MediaSession metadata, etc.).
    /// </summary>
    public ActiveAudioAppInfo? GetLoudestActiveAudioApp()
    {
        lock (_lock)
        {
            if ((DateTime.UtcNow - _lastSessionScan).TotalMilliseconds < 450)
                return _cachedTopApp;

            _lastSessionScan = DateTime.UtcNow;

            try
            {
                var dev = EnsureDevice();
                if (dev == null)
                {
                    _cachedTopApp = null;
                    return null;
                }

                var mgr = dev.AudioSessionManager;
                mgr.RefreshSessions();
                var sessions = mgr.Sessions;
                ActiveAudioAppInfo? best = null;

                for (int i = 0; i < sessions.Count; i++)
                {
                    var s = sessions[i];
                    if (s.State != AudioSessionState.AudioSessionStateActive) continue;
                    if (s.SimpleAudioVolume.Mute) continue;

                    float peak = 0f;
                    try { peak = s.AudioMeterInformation.MasterPeakValue; } catch { }
                    if (peak < 0.004f) continue;

                    int pid = (int)s.GetProcessID;
                    if (pid <= 4) continue;

                    if (best == null || peak > best.PeakLevel)
                    {
                        var (appName, winTitle) = ResolveProcessDisplay(pid, s.DisplayName);
                        best = new ActiveAudioAppInfo
                        {
                            AppName = appName,
                            WindowTitle = winTitle,
                            PeakLevel = peak,
                            ProcessId = pid
                        };
                    }
                }

                _cachedTopApp = best;
                return best;
            }
            catch
            {
                return _cachedTopApp;
            }
        }
    }

    private static (string AppName, string WindowTitle) ResolveProcessDisplay(int pid, string fallbackDisplay)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            string procName = proc.ProcessName;
            string winTitle = (proc.MainWindowTitle ?? "").Trim();

            string friendly = MediaSessionService.FormatFriendlyAppName(procName);
            if (friendly == procName && !string.IsNullOrWhiteSpace(procName))
            {
                friendly = char.ToUpperInvariant(procName[0]) + procName[1..];
            }

            if (string.IsNullOrWhiteSpace(winTitle) && !string.IsNullOrWhiteSpace(fallbackDisplay) && !fallbackDisplay.StartsWith("@"))
            {
                winTitle = fallbackDisplay.Trim();
            }

            return (friendly, winTitle);
        }
        catch
        {
            return (string.IsNullOrWhiteSpace(fallbackDisplay) ? "Audio" : fallbackDisplay, "");
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _device?.Dispose();
            _device = null;
            _enumerator.Dispose();
        }
    }
}
