using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WindowsDynamicIsland.Services;

/// <summary>
/// Ultra-lightweight Windows Shell App Icon &amp; Display Name resolver.
/// Extracts the real transparent 64x64 app icon directly from:
///   1) Notification's own &lt;image placement="appLogoOverride"/&gt; local file (e.g. Chrome web push / chat avatar)
///   2) Windows Shell AppsFolder (shell:AppsFolder\&lt;AUMID&gt;) via IShellItemImageFactory (works for ALL Win32, Electron, MSIX, UWP, PWA apps!)
///   3) Direct .exe path fallback via SHCreateItemFromParsingName
/// Caches up to 24 frozen 64x64 BitmapSources (~384 KB max total RAM) with zero GDI handle leaks.
/// </summary>
public static class AppIconResolver
{
    private const int MaxCacheEntries = 24;
    private const int IconSize = 64;

    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, (ImageSource? Icon, string? DisplayName, bool NeedsLightBacking)> AppCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves the best available real icon (and official Windows display name) for a notification.
    /// Safe to call from STA UI thread; returned ImageSource is Frozen for instant WPF UI binding.
    /// </summary>
    public static (ImageSource? Icon, string? ShellDisplayName, bool NeedsLightBacking) Resolve(string primaryId, string? toastImagePath)
    {
        // 1. Prefer the notification's own embedded local image (e.g., Chrome web push site logo / Discord / Zalo avatar)
        ImageSource? toastImg = TryLoadLocalImageFile(toastImagePath);

        // 2. Resolve & cache the app's official Windows Shell icon + display name from shell:AppsFolder\<PrimaryId>
        ImageSource? appIcon = null;
        string? displayName = null;
        bool needsLightBacking = false;

        if (!string.IsNullOrWhiteSpace(primaryId))
        {
            bool cached;
            lock (CacheLock)
            {
                cached = AppCache.TryGetValue(primaryId, out var entry);
                if (cached)
                {
                    appIcon = entry.Icon;
                    displayName = entry.DisplayName;
                    needsLightBacking = entry.NeedsLightBacking;
                }
            }

            if (!cached)
            {
                (appIcon, displayName, needsLightBacking) = ExtractFromShellAppsFolder(primaryId);

                lock (CacheLock)
                {
                    if (AppCache.Count >= MaxCacheEntries)
                    {
                        // Evict oldest entry to keep total icon RAM strictly bounded under ~400 KB
                        string firstKey = AppCache.Keys.First();
                        AppCache.Remove(firstKey);
                    }
                    AppCache[primaryId] = (appIcon, displayName, needsLightBacking);
                }
            }
        }

        if (toastImg != null)
            return (toastImg, displayName, false);
        return (appIcon, displayName, needsLightBacking);
    }

    private static ImageSource? TryLoadLocalImageFile(string? rawSrc)
    {
        if (string.IsNullOrWhiteSpace(rawSrc)) return null;
        try
        {
            string path = rawSrc.Trim();
            if (path.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
            {
                path = Uri.UnescapeDataString(path["file:///".Length..]).Replace('/', '\\');
            }
            else if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                path = Uri.UnescapeDataString(path["file://".Length..]).Replace('/', '\\');
            }

            if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("ms-", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (!File.Exists(path)) return null;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = IconSize;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static (ImageSource? Icon, string? DisplayName, bool NeedsLightBacking) ExtractFromShellAppsFolder(string primaryId)
    {
        // Try primary parsing names:
        //  1) shell:AppsFolder\<PrimaryId> (matches Antigravity, ChatGPT/Codex, DeepSeek, Chrome, Edge, Discord, Zalo, Teams, Telegram, VS Code, etc.)
        //  2) Direct file path if PrimaryId itself is a full .exe path (e.g. C:\...\Gemini.exe)
        string[] candidates = Path.IsPathRooted(primaryId)
            ? new[] { primaryId, $@"shell:AppsFolder\{primaryId}" }
            : new[] { $@"shell:AppsFolder\{primaryId}" };

        foreach (string parsingName in candidates)
        {
            try
            {
                Guid shellItemGuid = typeof(IShellItem).GUID;
                int hr = SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref shellItemGuid, out IShellItem? item);
                if (hr != 0 || item == null) continue;

                try
                {
                    string? name = null;
                    try
                    {
                        if (item.GetDisplayName(SIGDN.SIGDN_NORMALDISPLAY, out IntPtr pName) == 0 && pName != IntPtr.Zero)
                        {
                            name = Marshal.PtrToStringUni(pName);
                            Marshal.FreeCoTaskMem(pName);
                        }
                    }
                    catch { }

                    ImageSource? icon = null;
                    bool needsLightBacking = false;
                    if (item is IShellItemImageFactory factory)
                    {
                        var size = new SIZE(IconSize, IconSize);
                        int hrImg = factory.GetImage(size, SIIGBF.SIIGBF_ICONONLY | SIIGBF.SIIGBF_BIGGERSIZEOK, out IntPtr hBitmap);
                        if (hrImg != 0 || hBitmap == IntPtr.Zero)
                            hrImg = factory.GetImage(size, SIIGBF.SIIGBF_BIGGERSIZEOK, out hBitmap);

                        if (hrImg == 0 && hBitmap != IntPtr.Zero)
                        {
                            try
                            {
                                (icon, needsLightBacking) = ConvertHBitmapToTransparentBitmapSource(hBitmap);
                            }
                            finally
                            {
                                DeleteObject(hBitmap);
                            }
                        }
                    }

                    if (icon != null || !string.IsNullOrWhiteSpace(name))
                        return (icon, name, needsLightBacking);
                }
                finally
                {
                    Marshal.ReleaseComObject(item);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AppIconResolver] Failed for {parsingName}: {ex.Message}");
            }
        }

        return (null, null, false);
    }

    /// <summary>
    /// Converts a 32-bit Win32 HBITMAP (from IShellItemImageFactory) into a crisp alpha-preserving
    /// WPF Bgra32 BitmapSource via GetDIBits, and auto-detects dark monochrome logos (e.g. ChatGPT, GitHub)
    /// that need a clean light squircle backing to pop cleanly on OLED dark glass.
    /// </summary>
    private static (BitmapSource? Bitmap, bool NeedsLightBacking) ConvertHBitmapToTransparentBitmapSource(IntPtr hBitmap)
    {
        if (GetObject(hBitmap, Marshal.SizeOf<BITMAP>(), out BITMAP bm) == 0)
            return (null, false);

        int w = bm.bmWidth;
        int h = Math.Abs(bm.bmHeight);
        if (w <= 0 || h <= 0 || w > 512 || h > 512) return (null, false);

        int stride = w * 4;
        byte[] pixels = new byte[stride * h];

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            }
        };

        IntPtr hdc = GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero) return (null, false);
        try
        {
            int lines = GetDIBits(hdc, hBitmap, 0, (uint)h, pixels, ref bmi, 0);
            if (lines == 0) return (null, false);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, hdc);
        }

        bool anyAlpha = false;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0) { anyAlpha = true; break; }
        }
        if (!anyAlpha)
        {
            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i] != 0 || pixels[i + 1] != 0 || pixels[i + 2] != 0)
                    pixels[i + 3] = 255;
            }
        }

        // Measure luminance & saturation of opaque pixels to detect dark monochrome icons (e.g. ChatGPT black swirl)
        long lumSum = 0;
        long satSum = 0;
        int opaqueCount = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte a = pixels[i + 3];
            if (a < 120) continue;
            byte b = pixels[i];
            byte g = pixels[i + 1];
            byte r = pixels[i + 2];
            lumSum += (r * 299 + g * 587 + b * 114) / 1000;
            int max = Math.Max(r, Math.Max(g, b));
            int min = Math.Min(r, Math.Min(g, b));
            satSum += (max - min);
            opaqueCount++;
        }

        bool needsLightBacking = opaqueCount > 32
                                 && (lumSum / opaqueCount) < 68
                                 && (satSum / opaqueCount) < 42;

        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        return (bmp, needsLightBacking);
    }

    // ==================== WIN32 SHELL & GDI INTEROP ====================

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr hgdiobj, int cbBuffer, out BITMAP lpvObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hbmp,
        uint uStartScan,
        uint cScanLines,
        [Out] byte[] lpvBits,
        ref BITMAPINFO lpbi,
        uint uUsage);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
        public SIZE(int cx, int cy) { this.cx = cx; this.cy = cy; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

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
        public uint bmiColors;
    }

    private enum SIGDN : uint
    {
        SIGDN_NORMALDISPLAY = 0x00000000
    }

    [Flags]
    private enum SIIGBF : uint
    {
        SIIGBF_RESIZETOFIT = 0x00,
        SIIGBF_BIGGERSIZEOK = 0x01,
        SIIGBF_MEMORYONLY = 0x02,
        SIIGBF_ICONONLY = 0x04,
        SIIGBF_THUMBNAILONLY = 0x08
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid bhid, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        [PreserveSig]
        int GetDisplayName(SIGDN sigdnName, out IntPtr ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, SIIGBF flags, out IntPtr phbm);
    }
}
