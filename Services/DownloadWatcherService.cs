using System.IO;

namespace WindowsDynamicIsland.Services;

/// <summary>
/// Live download activity: watches the Downloads folder for browser temp files
/// (.crdownload = Chrome/Edge/Brave/Opera, .part = Firefox) and reports name, size and speed.
/// Kernel-level FileSystemWatcher + a 1 s sample from the existing slow timer (no extra threads).
/// Note: browsers don't expose the total size on disk, so progress is shown as size + speed (no %).
/// </summary>
public sealed class DownloadWatcherService : IDisposable
{
    public sealed record ActiveDownload(string Name, long Bytes, double BytesPerSec, int Count);

    private static readonly string[] TempExts = { ".crdownload", ".part", ".partial", ".opdownload" };

    private readonly string _folder;
    private readonly object _lock = new();
    private readonly Dictionary<string, (long Bytes, DateTime SeenUtc, double Speed)> _active = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private bool _disposed;

    /// <summary>Raised (thread-pool) when a temp file is renamed to its final name.</summary>
    public event Action<string>? DownloadCompleted;

    public ActiveDownload? Current { get; private set; }

    public DownloadWatcherService()
    {
        _folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    public void Start()
    {
        if (_disposed || _watcher != null || !Directory.Exists(_folder)) return;
        try
        {
            _watcher = new FileSystemWatcher(_folder)
            {
                NotifyFilter = NotifyFilters.FileName,
                IncludeSubdirectories = false,
                InternalBufferSize = 8192
            };
            _watcher.Created += (_, e) => { if (IsTemp(e.FullPath)) Track(e.FullPath); };
            _watcher.Deleted += (_, e) => Untrack(e.FullPath);
            _watcher.Renamed += OnRenamed;
            _watcher.EnableRaisingEvents = true;

            // Pick up downloads already in progress when the app starts
            foreach (var f in Directory.EnumerateFiles(_folder))
                if (IsTemp(f) && (DateTime.Now - File.GetLastWriteTime(f)).TotalSeconds < 30)
                    Track(f);
        }
        catch { }
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        bool wasTemp = IsTemp(e.OldFullPath);
        bool isTemp = IsTemp(e.FullPath);
        if (wasTemp) Untrack(e.OldFullPath);
        if (isTemp) Track(e.FullPath);
        else if (wasTemp) DownloadCompleted?.Invoke(e.FullPath);
    }

    private static bool IsTemp(string path)
    {
        string ext = Path.GetExtension(path);
        foreach (var t in TempExts)
            if (ext.Equals(t, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void Track(string path)
    {
        lock (_lock) _active[path] = (0, DateTime.UtcNow, 0);
    }

    private void Untrack(string path)
    {
        lock (_lock) _active.Remove(path);
    }

    /// <summary>Called once per second from the UI slow timer. Returns true when the snapshot changed.</summary>
    public bool Sample()
    {
        if (_disposed) return false;
        ActiveDownload? next = null;
        lock (_lock)
        {
            if (_active.Count > 0)
            {
                var now = DateTime.UtcNow;
                string? bestPath = null;
                double bestSpeed = -1;
                foreach (var path in _active.Keys.ToList())
                {
                    var prev = _active[path];
                    long size;
                    try
                    {
                        var fi = new FileInfo(path);
                        if (!fi.Exists) { _active.Remove(path); continue; }
                        size = fi.Length;
                    }
                    catch { continue; }

                    double dt = Math.Max(0.25, (now - prev.SeenUtc).TotalSeconds);
                    double inst = Math.Max(0, (size - prev.Bytes) / dt);
                    double speed = prev.Speed <= 0 ? inst : prev.Speed * 0.55 + inst * 0.45;
                    _active[path] = (size, now, speed);
                    if (speed > bestSpeed) { bestSpeed = speed; bestPath = path; }
                }

                if (bestPath != null)
                {
                    var b = _active[bestPath];
                    next = new ActiveDownload(DisplayName(bestPath), b.Bytes, b.Speed, _active.Count);
                }
            }
        }

        bool changed = !Equals(next, Current);
        Current = next;
        return changed;
    }

    private static string DisplayName(string tempPath)
    {
        string name = Path.GetFileNameWithoutExtension(tempPath); // strips .crdownload/.part
        return name.StartsWith("Unconfirmed", StringComparison.OrdinalIgnoreCase) ? "Đang chuẩn bị tải..." : name;
    }

    public static string FormatBytes(double bytes)
    {
        if (bytes >= 1024d * 1024 * 1024) return $"{bytes / (1024d * 1024 * 1024):F2} GB";
        if (bytes >= 1024d * 1024) return $"{bytes / (1024d * 1024):F1} MB";
        if (bytes >= 1024) return $"{bytes / 1024d:F0} KB";
        return $"{bytes:F0} B";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _watcher?.Dispose(); } catch { }
    }
}
