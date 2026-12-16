using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WindowsDynamicIsland.Services;

public static class NativeWindowHelper
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int VK_MENU = 0x12; // Alt key
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    private static IntPtr _cachedFgHandle;
    private static bool _cachedFgIsBrowser;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    public static bool IsAltKeyPressed() => (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    /// <summary>
    /// Compacts managed heap and returns cold pages to Windows while the island sits idle.
    /// </summary>
    public static void TrimWorkingSet()
    {
        try
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
            EmptyWorkingSet(GetCurrentProcess());
        }
        catch { }
    }

    /// <summary>
    /// Toggles Win32 WS_EX_TRANSPARENT so mouse clicks pass straight through Dynamic Island to tabs underneath.
    /// </summary>
    public static void SetClickThrough(IntPtr handle, bool clickThrough)
    {
        if (handle == IntPtr.Zero) return;
        int exStyle = GetWindowLong(handle, GWL_EXSTYLE);
        int next = clickThrough ? (exStyle | WS_EX_TRANSPARENT) : (exStyle & ~WS_EX_TRANSPARENT);
        if (next != exStyle)
            SetWindowLong(handle, GWL_EXSTYLE, next);
    }

    /// <summary>
    /// Returns true when the active foreground window is a tabbed browser (Chrome, Edge, Brave, Firefox, Opera, Vivaldi, Cốc Cốc, Arc)
    /// touching the top edge of the primary screen (where tabs sit under Dynamic Island).
    /// Zero allocations in steady state (process name cached per HWND).
    /// </summary>
    public static bool IsForegroundTopTabbedBrowser(Window ownWindow)
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;

        var ownHandle = new WindowInteropHelper(ownWindow).Handle;
        if (fg == ownHandle) return false;

        if (fg != _cachedFgHandle)
        {
            _cachedFgHandle = fg;
            _cachedFgIsBrowser = false;
            try
            {
                GetWindowThreadProcessId(fg, out uint pid);
                if (pid > 4)
                {
                    using var p = Process.GetProcessById((int)pid);
                    string name = p.ProcessName.ToLowerInvariant();
                    _cachedFgIsBrowser = name is "chrome" or "msedge" or "brave" or "firefox"
                        or "opera" or "vivaldi" or "browser" or "arc" or "zen" or "waterfox" or "floorp";
                }
            }
            catch { }
        }

        if (!_cachedFgIsBrowser) return false;
        if (!GetWindowRect(fg, out RECT rect)) return false;

        var screen = System.Windows.Forms.Screen.PrimaryScreen;
        if (screen == null) return false;

        // Browser window spans top edge (maximized or snapped top) so its tab strip occupies Y = 0..40px
        bool touchesTop = rect.Top <= screen.Bounds.Top + 12;
        bool wideEnough = (rect.Right - rect.Left) >= screen.Bounds.Width * 0.55;
        return touchesTop && (IsZoomed(fg) || wideEnough);
    }

    public static void ConfigureOverlayStyle(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;

        int exStyle = GetWindowLong(handle, GWL_EXSTYLE);
        exStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        SetWindowLong(handle, GWL_EXSTYLE, exStyle);
    }

    public static void ConfigureHiddenHostStyle(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;

        int exStyle = GetWindowLong(handle, GWL_EXSTYLE);
        exStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT;
        SetWindowLong(handle, GWL_EXSTYLE, exStyle);
    }

    /// <summary>
    /// Temporarily allows keyboard focus when typing inside Quick Notes, then restores WS_EX_NOACTIVATE.
    /// </summary>
    public static void SetAllowKeyboardFocus(Window window, bool allowFocus)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;

        int exStyle = GetWindowLong(handle, GWL_EXSTYLE);
        exStyle = allowFocus ? (exStyle & ~WS_EX_NOACTIVATE) : (exStyle | WS_EX_NOACTIVATE);
        SetWindowLong(handle, GWL_EXSTYLE, exStyle);
        if (allowFocus)
        {
            SetForegroundWindow(handle);
        }
    }

    public static void EnforceTopmost(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        SetWindowPos(handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>
    /// Moves the overlay directly via Win32 SetWindowPos in physical pixels (zero WPF layout pass -> 120fps silky drag).
    /// </summary>
    public static void MoveWindowDirect(IntPtr handle, int xPx, int yPx)
    {
        if (handle == IntPtr.Zero) return;
        SetWindowPos(handle, IntPtr.Zero, xPx, yPx, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOZORDER);
    }

    public static bool IsForegroundFullscreen(Window ownWindow)
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;

        var ownHandle = new WindowInteropHelper(ownWindow).Handle;
        if (fg == ownHandle) return false;

        var sb = new System.Text.StringBuilder(64);
        GetClassName(fg, sb, sb.Capacity);
        string cls = sb.ToString();
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            return false;

        if (!GetWindowRect(fg, out RECT rect)) return false;

        var screen = System.Windows.Forms.Screen.PrimaryScreen;
        if (screen == null) return false;

        var b = screen.Bounds;
        return rect.Left <= b.Left && rect.Top <= b.Top && rect.Right >= b.Right && rect.Bottom >= b.Bottom;
    }
}
