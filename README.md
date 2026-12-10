<p align="center">
  <img src="docs/hero-banner.png" alt="Windows Dynamic Island v4.0 — Apple Liquid Glass Hero Banner" width="100%" />
</p>

<h1 align="center">Windows Dynamic Island v4.0 — Apple Liquid Glass</h1>

<p align="center">
  An authentic <strong>Apple Liquid Glass Dynamic Island</strong> for Windows 10 &amp; Windows 11 — pure OLED hardware shell, directional specular glass rim, HD YouTube video backdrop, Apple Music Sing synced lyrics, circular Focus &amp; Activity rings, and 0.2s instant logon startup.
</p>

<p align="center">
  <a href="https://github.com/ThanhTu149/windows-dynamic-island/releases/latest"><strong>Download v4.0.0 (.exe)</strong></a> ·
  <a href="https://www.figma.com/design/4NAO7AMX9pm3Idjx1Yr60Q"><strong>Figma Design System (v4.0)</strong></a>
</p>

---

## What's New in v4.0 — Apple Liquid Glass Edition

- **Authentic Apple OLED & Liquid Glass Design Language:** Pure OLED `#020203` hardware shell, continuous `34px` squircle curve, top-edge directional specular glass lighting, translucent circular Play/Pause halo, glowing floating scrub thumb, and full-pill segmented navigation (`Nhạc · File · Học · Ghi chú · Máy`).
- **HD YouTube Video Backdrop (720×405, Zero Browser Chrome):** Automatically matches the playing track's exact YouTube video (by title, artist, and duration) and streams crisp muted HD video directly behind a contrast-calibrated glass vignette via an offscreen WebView2 IFrame host — zero browser UI, works even when Chrome is minimized or on another tab.
- **Apple Music Sing Synced Lyrics + Inline `±0.5s` Sync Nudge:** Strictly verifies LRCLIB timestamps within `±5s` of track duration (automatically separating Official MV vs Studio cuts and rejecting mismatched Remix copy-pastes), clears stale text during instrumentals, and includes subtle inline `− / +` sync controls.
- **Apple Watch Circular Focus Timer (`Học` Tab) & Activity Telemetry Rings (`Máy` Tab):** Real dynamic circular vector progress rings for Pomodoro Focus/Break (`#FF9F0A` / `#30D158`) and live CPU (`#64D2FF`) / RAM (`#BF5AF2`) gauges.
- **macOS Sequoia Settings Control Center:** Complete redesign with macOS traffic-light titlebar, grouped inset glass sections, hairline dividers, real iOS `#30D158` pill **Toggle Switches**, and slim Apple sliders.
- **0.2s Instant Windows Startup:** Uses a zero-delay Windows Task Scheduler `LogonTrigger` (bypassing Explorer's serialized 30s-per-app `HKCU\Run` boot queue) and deferred background audio/media initialization.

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

1. Open [**Releases**](https://github.com/ThanhTu149/windows-dynamic-island/releases/latest) and download **`DynamicIsland-v4.0.0-win-x64.exe`**.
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
