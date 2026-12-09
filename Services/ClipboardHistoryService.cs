using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WindowsDynamicIsland.Services;

/// <summary>
/// Event-driven Windows Clipboard History watcher (uses AddClipboardFormatListener -> 0% polling CPU).
/// Keeps the latest 12 copied text snippets in memory for instant one-click reuse.
/// </summary>
public sealed class ClipboardHistoryService : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private const int MaxEntries = 12;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private string? _suppressNextText;
    private readonly List<string> _entries = new();

    public IReadOnlyList<string> Entries => _entries;
    public event Action? HistoryChanged;

    public void Attach(Window window)
    {
        _hwnd = new WindowInteropHelper(window).Handle;
        if (_hwnd == IntPtr.Zero) return;

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);
        AddClipboardFormatListener(_hwnd);

        // Seed with current clipboard text if available
        CaptureCurrentClipboard();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            CaptureCurrentClipboard();
        }
        return IntPtr.Zero;
    }

    private void CaptureCurrentClipboard()
    {
        try
        {
            if (!System.Windows.Clipboard.ContainsText()) return;
            string text = System.Windows.Clipboard.GetText()?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(text)) return;
            if (text.Length > 4000) text = text[..4000];

            if (_suppressNextText != null && text == _suppressNextText)
            {
                _suppressNextText = null;
                return;
            }

            _entries.RemoveAll(e => e == text);
            _entries.Insert(0, text);
            if (_entries.Count > MaxEntries)
                _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);

            HistoryChanged?.Invoke();
        }
        catch { }
    }

    public void CopyBackToClipboard(string text)
    {
        try
        {
            _suppressNextText = text;
            System.Windows.Clipboard.SetText(text);
        }
        catch { }
    }

    public void Clear()
    {
        _entries.Clear();
        HistoryChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero)
        {
            try { RemoveClipboardFormatListener(_hwnd); } catch { }
            _hwnd = IntPtr.Zero;
        }
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
    }
}
