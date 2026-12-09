using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WindowsDynamicIsland.Services;

/// <summary>
/// Captures live video frames from the currently playing browser / video player window
/// (YouTube on Chrome/Edge/Firefox/Brave/Cốc Cốc, VLC, PotPlayer, Folia) using PrintWindow
/// with PW_RENDERFULLCONTENT so it works even when the browser sits behind other windows.
/// Downscales natively via GDI StretchBlt to a tiny 280x158 WriteableBitmap for ultra-low CPU.
/// </summary>
public sealed class LiveVideoBackdropService : IDisposable
{
    private const int CaptureWidth = 280;
    private const int CaptureHeight = 158;
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const int HALFTONE = 4;
    private const uint SRCCOPY = 0x00CC0020;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(
        IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hdc, IntPtr hbm, uint start, uint cLines,
        [Out] byte[] lpvBits, ref BITMAPINFO lpbmi, uint usage);

    private readonly byte[] _pixelBuffer = new byte[CaptureWidth * CaptureHeight * 4];
    private readonly object _captureLock = new();
    private WriteableBitmap? _bitmap;
    private IntPtr _cachedTargetHwnd;
    private bool _cachedTargetIsBrowser;
    private string _cachedMatchKey = "";
    private DateTime _lastWindowSearchUtc = DateTime.MinValue;
    private bool _isCapturing;
    private bool _disposed;

    public WriteableBitmap? FrameBitmap => _bitmap;
    public bool HasLiveFrame { get; private set; }

    public void Reset()
    {
        HasLiveFrame = false;
        _cachedTargetHwnd = IntPtr.Zero;
        _cachedMatchKey = "";
    }

    /// <summary>
    /// Asynchronously captures a cropped live video frame from the active YouTube / video window
    /// and writes it into the reusable WriteableBitmap on the UI thread.
    /// </summary>
    public async Task<bool> TryCaptureFrameAsync(string sourceApp, string trackTitle, IntPtr ownWindowHandle)
    {
        if (_disposed || _isCapturing) return HasLiveFrame;
        if (!IsVideoCapableApp(sourceApp))
        {
            HasLiveFrame = false;
            return false;
        }

        _isCapturing = true;
        try
        {
            bool captured = await Task.Run(() => CapturePixelsBackground(sourceApp, trackTitle, ownWindowHandle));
            if (!captured || _disposed)
            {
                HasLiveFrame = false;
                return false;
            }

            // Copy 176KB buffer cleanly into reusable WPF WriteableBitmap (must run on UI thread)
            _bitmap ??= new WriteableBitmap(CaptureWidth, CaptureHeight, 96, 96, PixelFormats.Bgr32, null);
            lock (_captureLock)
            {
                _bitmap.WritePixels(new Int32Rect(0, 0, CaptureWidth, CaptureHeight), _pixelBuffer, CaptureWidth * 4, 0);
            }

            HasLiveFrame = true;
            return true;
        }
        catch
        {
            HasLiveFrame = false;
            return false;
        }
        finally
        {
            _isCapturing = false;
        }
    }

    private static bool IsVideoCapableApp(string sourceApp)
    {
        string low = (sourceApp ?? "").ToLowerInvariant();
        return low.Contains("chrome") || low.Contains("edge") || low.Contains("firefox")
               || low.Contains("brave") || low.Contains("opera") || low.Contains("cốc cốc")
               || low.Contains("vlc") || low.Contains("potplayer") || low.Contains("folia")
               || low.Contains("media player");
    }

    private bool CapturePixelsBackground(string sourceApp, string trackTitle, IntPtr ownHandle)
    {
        IntPtr target = ResolveTargetWindow(sourceApp, trackTitle, ownHandle, out bool isBrowser);
        if (target == IntPtr.Zero || !IsWindowVisible(target) || IsIconic(target))
            return false;

        if (!GetWindowRect(target, out RECT rect)) return false;
        int winW = rect.Right - rect.Left;
        int winH = rect.Bottom - rect.Top;
        if (winW < 240 || winH < 180) return false;

        IntPtr winDc = IntPtr.Zero;
        IntPtr fullDc = IntPtr.Zero;
        IntPtr fullBmp = IntPtr.Zero;
        IntPtr smallDc = IntPtr.Zero;
        IntPtr smallBmp = IntPtr.Zero;

        try
        {
            winDc = GetWindowDC(target);
            if (winDc == IntPtr.Zero) return false;

            fullDc = CreateCompatibleDC(winDc);
            fullBmp = CreateCompatibleBitmap(winDc, winW, winH);
            IntPtr oldFull = SelectObject(fullDc, fullBmp);

            bool ok = PrintWindow(target, fullDc, PW_RENDERFULLCONTENT);
            if (!ok)
            {
                SelectObject(fullDc, oldFull);
                return false;
            }

            // Smart crop: isolate the YouTube / web video player viewport (skipping top tabs, address bar & sidebar)
            int cropX, cropY, cropW, cropH;
            if (isBrowser)
            {
                bool isFullscreen = winW >= 1200 && winH >= 700 && rect.Top <= 2 && rect.Left <= 2
                                    && winH >= System.Windows.Forms.Screen.PrimaryScreen?.Bounds.Height - 10;
                if (isFullscreen)
                {
                    cropX = 0; cropY = 0; cropW = winW; cropH = winH;
                }
                else
                {
                    cropX = (int)(winW * 0.04);
                    cropY = (int)(winH * 0.14);
                    cropW = (int)(winW * 0.65);
                    cropH = (int)(winH * 0.66);
                }
            }
            else
            {
                cropX = (int)(winW * 0.02);
                cropY = (int)(winH * 0.08);
                cropW = (int)(winW * 0.96);
                cropH = (int)(winH * 0.84);
            }

            cropW = Math.Clamp(cropW, 64, winW - cropX);
            cropH = Math.Clamp(cropH, 64, winH - cropY);

            smallDc = CreateCompatibleDC(winDc);
            smallBmp = CreateCompatibleBitmap(winDc, CaptureWidth, CaptureHeight);
            IntPtr oldSmall = SelectObject(smallDc, smallBmp);

            SetStretchBltMode(smallDc, HALFTONE);
            StretchBlt(smallDc, 0, 0, CaptureWidth, CaptureHeight, fullDc, cropX, cropY, cropW, cropH, SRCCOPY);

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = CaptureWidth,
                    biHeight = -CaptureHeight, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            lock (_captureLock)
            {
                int lines = GetDIBits(smallDc, smallBmp, 0, CaptureHeight, _pixelBuffer, ref bmi, 0);
                if (lines <= 0)
                {
                    SelectObject(smallDc, oldSmall);
                    SelectObject(fullDc, oldFull);
                    return false;
                }

                // Guard against pure-black DRM / hardware-protected frames
                long lumSum = 0;
                int samples = 0;
                for (int i = 0; i < _pixelBuffer.Length; i += 64)
                {
                    lumSum += _pixelBuffer[i] + _pixelBuffer[i + 1] + _pixelBuffer[i + 2];
                    samples += 3;
                }
                if (samples == 0 || (lumSum / samples) < 6)
                {
                    SelectObject(smallDc, oldSmall);
                    SelectObject(fullDc, oldFull);
                    return false;
                }
            }

            SelectObject(smallDc, oldSmall);
            SelectObject(fullDc, oldFull);
            return true;
        }
        finally
        {
            if (smallBmp != IntPtr.Zero) DeleteObject(smallBmp);
            if (smallDc != IntPtr.Zero) DeleteDC(smallDc);
            if (fullBmp != IntPtr.Zero) DeleteObject(fullBmp);
            if (fullDc != IntPtr.Zero) DeleteDC(fullDc);
            if (winDc != IntPtr.Zero) ReleaseDC(target, winDc);
        }
    }

    private IntPtr ResolveTargetWindow(string sourceApp, string trackTitle, IntPtr ownHandle, out bool isBrowser)
    {
        string key = $"{sourceApp}|{trackTitle}";
        if (_cachedTargetHwnd != IntPtr.Zero
            && key == _cachedMatchKey
            && (DateTime.UtcNow - _lastWindowSearchUtc).TotalSeconds < 2.0
            && IsWindowVisible(_cachedTargetHwnd)
            && !IsIconic(_cachedTargetHwnd))
        {
            isBrowser = _cachedTargetIsBrowser;
            return _cachedTargetHwnd;
        }

        _lastWindowSearchUtc = DateTime.UtcNow;
        _cachedMatchKey = key;

        string appLow = (sourceApp ?? "").ToLowerInvariant();
        bool browserMode = appLow.Contains("chrome") || appLow.Contains("edge") || appLow.Contains("firefox")
                           || appLow.Contains("brave") || appLow.Contains("opera") || appLow.Contains("cốc cốc");
        isBrowser = browserMode;

        // Extract meaningful title tokens to verify browser is actually showing the playing video tab
        var titleTokens = (trackTitle ?? "")
            .Split(new[] { ' ', '-', '(', ')', '[', ']', '|', '•', '…', ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 3)
            .Take(4)
            .Select(t => t.ToLowerInvariant())
            .ToArray();

        IntPtr bestHwnd = IntPtr.Zero;
        int bestScore = 0;

        EnumWindows((hwnd, _) =>
        {
            if (hwnd == ownHandle || !IsWindowVisible(hwnd) || IsIconic(hwnd))
                return true;

            int len = GetWindowTextLength(hwnd);
            if (len <= 0) return true;

            var sb = new StringBuilder(len + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            string title = sb.ToString();
            string titleLow = title.ToLowerInvariant();

            string procName = "";
            try
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName.ToLowerInvariant();
            }
            catch { return true; }

            if (!ProcessMatchesSource(procName, appLow))
                return true;

            int score = 1;
            if (browserMode)
            {
                // Require the active browser tab to actually be the video / media page (not VS Code / docs / chat!)
                bool mentionsMediaSite = titleLow.Contains("youtube") || titleLow.Contains("tiktok")
                                         || titleLow.Contains("bilibili") || titleLow.Contains("soundcloud")
                                         || titleLow.Contains("twitch") || titleLow.Contains("netflix");
                int tokenHits = titleTokens.Count(tok => titleLow.Contains(tok));

                if (tokenHits == 0 && !mentionsMediaSite)
                    return true;

                score += tokenHits * 10 + (mentionsMediaSite ? 6 : 0);
            }
            else
            {
                score += 10;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestHwnd = hwnd;
            }
            return true;
        }, IntPtr.Zero);

        _cachedTargetHwnd = bestHwnd;
        _cachedTargetIsBrowser = browserMode;
        return bestHwnd;
    }

    private static bool ProcessMatchesSource(string procName, string appLow)
    {
        if (appLow.Contains("chrome")) return procName == "chrome";
        if (appLow.Contains("edge")) return procName == "msedge";
        if (appLow.Contains("firefox")) return procName == "firefox";
        if (appLow.Contains("brave")) return procName == "brave";
        if (appLow.Contains("opera")) return procName.StartsWith("opera");
        if (appLow.Contains("cốc cốc")) return procName.Contains("browser") || procName.Contains("coccoc");
        if (appLow.Contains("vlc")) return procName == "vlc";
        if (appLow.Contains("potplayer")) return procName.Contains("potplayer");
        if (appLow.Contains("folia")) return procName.Contains("folia");
        return procName.Contains(appLow);
    }

    public void Dispose()
    {
        _disposed = true;
        Reset();
    }
}
