<p align="center">
  <img src="docs/hero-banner.png" alt="Windows Dynamic Island v3.0 Hero Banner" width="100%" />
</p>

<h1 align="center">Windows Dynamic Island v3.2</h1>

<p align="center">
  A lightweight, deeply customizable native <strong>macOS / iOS-inspired Dynamic Island</strong> for Windows 10 &amp; Windows 11 — built with <strong>C# WPF (.NET 10)</strong>, <strong>Windows SMTC</strong>, <strong>WebView2 YouTube Backdrop</strong>, and <strong>WASAPI Loopback FFT</strong>.
</p>

<p align="center">
  <a href="https://github.com/ThanhTu149/windows-dynamic-island/releases/latest"><strong>Download v3.2.0 (.exe)</strong></a> ·
  <a href="https://www.figma.com/design/4NAO7AMX9pm3Idjx1Yr60Q"><strong>Figma Design System</strong></a>
</p>

---

## What's New in v3.2

- **Pure YouTube Video Backdrop (Zero Browser UI):** Automatically matches the playing track's exact YouTube video (by title, artist, and duration) and streams clean, muted video directly behind the glass scrim via an offscreen Microsoft Edge WebView2 IFrame host — zero browser chrome, zero search bars, works even when Chrome is minimized or on another tab!
- **Duration-Strict Synced Lyrics + Inline Sync Nudge (`−0.5s` / `+0.5s`):** Matches LRCLIB synced timestamps strictly within `±5s` of the actual playing track duration (distinguishing Official MV vs Studio edits, rejecting out-of-sync remix mismatches), fixes SMTC timeline bursts/playback-rate drift, clears stale lines on instrumental breaks, and lets you fine-tune sync right on the lyric pill or in Settings.
- **Swaying Bass-Reactive Album Art & MV Bokeh:** Album cover gently tilts and pulses with real sub-bass FFT energy alongside luminous floating bokeh particles.
- **Rotating Apple Intelligence Aurora Glow Border:** Choose between swirling multi-color **Aurora AI**, reactive **Bass Glow**, or **Minimal** border modes.
- **Animated Video MP4 / GIF Idle Wallpapers:** Play smooth looping `.mp4` / `.gif` (or static `.png`/`.jpg`/`.webp`) wallpapers behind dark glass when idle — automatically paused when hidden or playing music to save battery.
- **System Live Activities HUD, Quick Notes + Clipboard History & Mini Weather:** Smooth pill alerts for charger/low-battery/volume keys, event-driven 12-item clipboard history (`Ghi chú` tab), and live local weather beside the clock.

## Core Features

- **Universal 2-Layer Audio Engine:**
  - **Windows SMTC:** Catches **Spotify, Chrome / Edge / Firefox / Brave / Cốc Cốc (YouTube, SoundCloud, etc.), Folia, Apple Music, VLC** with artwork hash caching, seek bar, and multi-session switching (`1/2 ⇄`).
  - **WASAPI Core Audio Fallback:** Detects any other app or game producing audio even without SMTC metadata.
- **Real-Time Multi-Band FFT Visualizer:** 1024-point Hann-windowed Radix-2 FFT across **5-Bar**, **7-Bar Symmetric Mirror**, or **9-Bar** layouts with **Artwork / Rainbow RGB / Custom** color modes and adjustable sensitivity.
- **NotchNook-Style File Shelf (`File` Tab):** Drag any file over the collapsed pill to auto-open and drop it for temporary staging, then drag straight out into Zalo, Chrome, VS Code, or Word.
- **Pomodoro Study Timer (`Học` Tab):** Focus/break presets (`15m / 25m / 45m / Break`) with compact pill countdown badge and completion chime.
- **Lightweight System Monitor (`Máy` Tab):** Real-time CPU %, RAM, Network Download/Upload, and Battery status via native Win32 APIs.
- **Crisp Typography & Silky Win32 Dragging:** Bundled **Be Vietnam Pro** font, native 1:1 `SetWindowPos` dragging, `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE` (never steals game focus or clutters `Alt + Tab`), and a live dark **Settings Control Center (`⚙`)**.

<p align="center">
  <img src="docs/views-preview.png" alt="Windows Dynamic Island Multi-Tab Views" width="92%" />
</p>

## Controls

| Action | Behavior |
| --- | --- |
| **Hover / Click** | Expand to 5-tab Dynamic Island (`Nhạc` / `File` / `Học` / `Ghi chú` / `Máy`) |
| **Drag Any File Over Island** | Auto-opens **File Shelf** drop zone |
| **Hold Left-Click & Drag** | Move anywhere on screen (1:1 smooth Win32 tracking, auto-saved) |
| **Mouse Wheel / Volume Keys** | Adjust Windows master volume with live Apple-style HUD |
| **Click `⚙` or Right-Click Tray** | Open Live Settings / Toggle Start with Windows / Reset position |

## Download (No .NET Required)

1. Open [**Releases**](https://github.com/ThanhTu149/windows-dynamic-island/releases/latest) and download **`DynamicIsland-v3.2.0-win-x64.exe`**.
2. Double-click to run directly — 100% standalone portable `.exe`, no runtime installation required.
3. Click **`⚙`** inside the Island (or right-click the taskbar tray icon) to customize everything and enable **Start with Windows**.

> **Note:** Because the release binary is unsigned, Windows SmartScreen may show a prompt on first launch — click **More info → Run anyway** (or build from source below).

## Build from Source

Requires Windows 10 (build 19041+) or Windows 11 and [.NET 10 SDK](https://dotnet.microsoft.com/).

```powershell
git clone https://github.com/ThanhTu149/windows-dynamic-island.git
cd windows-dynamic-island
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=none -p:DebugSymbols=false -o publish
.\publish\DynamicIsland.exe
```

## License

MIT License — see [LICENSE](LICENSE) for details.
