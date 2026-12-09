using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace WindowsDynamicIsland.Services;

public sealed class SystemStatsSnapshot
{
    public double CpuPercent { get; init; }
    public double RamUsedGb { get; init; }
    public double RamTotalGb { get; init; }
    public double RamPercent { get; init; }
    public double DownloadBytesPerSec { get; init; }
    public double UploadBytesPerSec { get; init; }
}

/// <summary>
/// Ultra-lightweight native Win32 CPU, RAM & Network monitor (zero WMI / PerformanceCounter overhead).
/// </summary>
public sealed class SystemMonitorService
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasCpuBaseline;

    private long _prevRxBytes;
    private long _prevTxBytes;
    private DateTime _prevNetUtc = DateTime.MinValue;

    public SystemStatsSnapshot Sample()
    {
        double cpuPct = SampleCpuPercent();
        var (ramUsed, ramTotal, ramPct) = SampleMemory();
        var (downBps, upBps) = SampleNetwork();

        return new SystemStatsSnapshot
        {
            CpuPercent = cpuPct,
            RamUsedGb = ramUsed,
            RamTotalGb = ramTotal,
            RamPercent = ramPct,
            DownloadBytesPerSec = downBps,
            UploadBytesPerSec = upBps
        };
    }

    private double SampleCpuPercent()
    {
        if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            return 0;

        ulong idle = idleFt.ToUInt64();
        ulong kernel = kernelFt.ToUInt64();
        ulong user = userFt.ToUInt64();

        if (!_hasCpuBaseline)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasCpuBaseline = true;
            return 0;
        }

        ulong idleDiff = idle - _prevIdle;
        ulong totalDiff = (kernel - _prevKernel) + (user - _prevUser);

        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        if (totalDiff == 0) return 0;
        double busy = (double)(totalDiff - idleDiff) / totalDiff * 100.0;
        return Math.Clamp(busy, 0.0, 100.0);
    }

    private static (double UsedGb, double TotalGb, double Percent) SampleMemory()
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref mem) || mem.ullTotalPhys == 0)
            return (0, 0, 0);

        double totalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
        double usedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0);
        double pct = mem.dwMemoryLoad;
        return (usedGb, totalGb, pct);
    }

    private (double DownBps, double UpBps) SampleNetwork()
    {
        long totalRx = 0;
        long totalTx = 0;

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var stats = ni.GetIPStatistics();
                totalRx += stats.BytesReceived;
                totalTx += stats.BytesSent;
            }
        }
        catch { }

        var now = DateTime.UtcNow;
        if (_prevNetUtc == DateTime.MinValue)
        {
            _prevRxBytes = totalRx;
            _prevTxBytes = totalTx;
            _prevNetUtc = now;
            return (0, 0);
        }

        double dt = (now - _prevNetUtc).TotalSeconds;
        _prevNetUtc = now;

        long dRx = Math.Max(0, totalRx - _prevRxBytes);
        long dTx = Math.Max(0, totalTx - _prevTxBytes);
        _prevRxBytes = totalRx;
        _prevTxBytes = totalTx;

        if (dt <= 0.05) return (0, 0);
        return (dRx / dt, dTx / dt);
    }

    public static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec >= 1024 * 1024)
            return $"{bytesPerSec / (1024.0 * 1024.0):F1} MB/s";
        if (bytesPerSec >= 1024)
            return $"{bytesPerSec / 1024.0:F0} KB/s";
        return $"{bytesPerSec:F0} B/s";
    }
}
