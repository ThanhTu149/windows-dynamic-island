using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace WindowsDynamicIsland.Services;

/// <summary>
/// AirPods-style "headphones connected" Live Activity.
/// Listens (event-driven, zero polling) for the default audio output switching to a Bluetooth headset,
/// then reads its battery % from the Bluetooth Hands-Free devnode via SetupAPI
/// (DEVPKEY_Bluetooth_Battery {104EA319-6EE2-4701-BD47-8DDBF425BBE5},2).
/// </summary>
public sealed class BluetoothAudioService : IMMNotificationClient, IDisposable
{
    public sealed record HeadsetInfo(string Name, int? BatteryPercent);

    private readonly MMDeviceEnumerator _enumerator = new();
    private string _lastDefaultId = "";
    private bool _registered;
    private bool _disposed;

    /// <summary>Raised on a thread-pool thread when the default output becomes a Bluetooth headset.</summary>
    public event Action<HeadsetInfo>? HeadsetConnected;

    public void Start()
    {
        try
        {
            using var dev = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            _lastDefaultId = dev.ID; // don't announce the device that was already active at startup
        }
        catch { }

        try
        {
            _enumerator.RegisterEndpointNotificationCallback(this);
            _registered = true;
        }
        catch { }
    }

    /// <summary>Returns the currently active Bluetooth headset (if the default output is one).</summary>
    public HeadsetInfo? GetActiveHeadset()
    {
        try
        {
            using var dev = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return MatchHeadset(dev.FriendlyName);
        }
        catch { return null; }
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (_disposed || flow != DataFlow.Render || role != Role.Multimedia) return;
        if (string.IsNullOrEmpty(defaultDeviceId) || defaultDeviceId == _lastDefaultId) return;
        _lastDefaultId = defaultDeviceId;

        string id = defaultDeviceId;
        Task.Run(async () =>
        {
            // Give the BT stack a moment to publish the battery level of the freshly connected headset
            await Task.Delay(1200);
            try
            {
                using var en = new MMDeviceEnumerator();
                using var dev = en.GetDevice(id);
                var info = MatchHeadset(dev.FriendlyName);
                if (info != null) HeadsetConnected?.Invoke(info);
            }
            catch { }
        });
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
    public void OnDeviceAdded(string pwstrDeviceId) { }
    public void OnDeviceRemoved(string deviceId) { }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    /// <summary>
    /// Matches an audio endpoint name like "Headphones (soundcore Liberty 4 NC)" against present Bluetooth devnodes.
    /// Returns null when the endpoint is not a Bluetooth device.
    /// </summary>
    private static HeadsetInfo? MatchHeadset(string endpointFriendlyName)
    {
        string inner = endpointFriendlyName;
        var m = Regex.Match(endpointFriendlyName, @"\((.+)\)\s*$");
        if (m.Success) inner = m.Groups[1].Value;
        string baseName = CleanName(inner);
        if (baseName.Length < 2) return null;

        HeadsetInfo? best = null;
        foreach (var (name, battery) in EnumerateBluetoothDevices())
        {
            string clean = CleanName(name);
            if (clean.Length < 2) continue;
            bool match = clean.Equals(baseName, StringComparison.OrdinalIgnoreCase)
                         || clean.Contains(baseName, StringComparison.OrdinalIgnoreCase)
                         || baseName.Contains(clean, StringComparison.OrdinalIgnoreCase);
            if (!match) continue;
            if (best == null || (best.BatteryPercent == null && battery != null))
                best = new HeadsetInfo(clean, battery);
        }
        return best;
    }

    private static string CleanName(string s) =>
        Regex.Replace(s, @"\s*(Hands-Free( AG)?( Audio)?|Stereo|Avrcp Transport|A2DP|\(.*\))\s*$", "", RegexOptions.IgnoreCase).Trim();

    // ==================== SetupAPI interop ====================

    private const int DIGCF_PRESENT = 0x02;
    private const int DIGCF_ALLCLASSES = 0x04;
    private static readonly IntPtr InvalidHandle = new(-1);

    private static DEVPROPKEY BatteryKey = new() { fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), pid = 2 };
    private static DEVPROPKEY FriendlyNameKey = new() { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };

    private static IEnumerable<(string Name, int? Battery)> EnumerateBluetoothDevices()
    {
        var list = new List<(string, int?)>();
        foreach (string enumerator in new[] { "BTHENUM", "BTHLE" })
        {
            IntPtr set = SetupDiGetClassDevsW(IntPtr.Zero, enumerator, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (set == InvalidHandle || set == IntPtr.Zero) continue;
            try
            {
                var info = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                byte[] buf = new byte[512];
                for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref info); i++)
                {
                    string? name = null;
                    if (SetupDiGetDevicePropertyW(set, ref info, ref FriendlyNameKey, out _, buf, (uint)buf.Length, out uint req, 0) && req > 2)
                        name = System.Text.Encoding.Unicode.GetString(buf, 0, (int)req).TrimEnd('\0');
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    int? battery = null;
                    if (SetupDiGetDevicePropertyW(set, ref info, ref BatteryKey, out _, buf, (uint)buf.Length, out uint breq, 0) && breq >= 1)
                        battery = buf[0];

                    list.Add((name, battery));
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
        }
        return list;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string enumerator, IntPtr hwndParent, int flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiGetDevicePropertyW(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        ref DEVPROPKEY propertyKey, out uint propertyType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { if (_registered) _enumerator.UnregisterEndpointNotificationCallback(this); } catch { }
        _enumerator.Dispose();
    }
}
