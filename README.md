# Windows Dynamic Island v2.0

A highly customizable, lightweight native **macOS / iOS-inspired Dynamic Island** for Windows 10 & Windows 11, built with **C# WPF (.NET 10)**, **Windows SMTC**, and **WASAPI Loopback FFT**.

## Features

- **Universal Media Detection (2-Layer Engine):**
  - **Layer 1 — Windows SMTC (`GlobalSystemMediaTransportControls`):** Automatically catches **Spotify, Chrome / Edge / Firefox / Brave / Cốc Cốc (YouTube, SoundCloud, etc.), Folia, Apple Music, VLC**, and more — with album/video artwork, title, artist, source badge, interactive seek bar, and multi-session switching (`1/2 ⇄`).
  - **Layer 2 — WASAPI Core Audio Fallback:** Detects any other application or game playing audio even without SMTC metadata.
- **Customizable Multi-Band FFT Audio Visualizer & Bass Glow:**
  - Captures live desktop audio via **WASAPI Loopback** + **1024-point Hann-windowed Radix-2 FFT**.
  - Choose between **5-Bar**, **7-Bar Symmetric Mirror**, and **9-Bar Spectrum** layouts, **Artwork / Rainbow RGB / Custom Accent** color modes, adjustable beat sensitivity (`0.5x–2.0x`), and optional **Bass Glow Border** that pulses in sync with real sub-bass kicks.
- **NotchNook-Style File Shelf (Drag-In & Drag-Out):**
  - Drag any image, PDF, or document over the Dynamic Island (even while collapsed!) to auto-expand and drop it into the temporary shelf.
  - Drag files straight out of the shelf into Zalo, Chrome, Messenger, Discord, VS Code, Word, or Desktop.
- **Pomodoro Study Timer:**
  - Built-in focus/break countdown (`15m / 25m / 45m / Break`) with live mini-badge on the collapsed pill and sound chime + pulse alert when time is up.
- **Lightweight System Monitor:**
  - Real-time **CPU %**, **RAM (GB / %)**, **Network Download/Upload speed**, and **Battery / Power status** using native Win32 APIs (polled only when open to preserve battery).
- **Idle Personalization & Live Settings Panel:**
  - Set your own custom **Idle Wallpaper** (anime / aesthetic image) and **Personal Greeting** when no music is playing.
  - Open the built-in dark macOS-style **Settings Window (`⚙`)** to live-tune size preset (`Compact / Standard / Large`), corner radius, blur radius, backdrop opacity, glass scrim darkness, lock position, fullscreen auto-hide, and Windows startup.

## Controls

| Action | Behavior |
| --- | --- |
| **Hover / Click** | Expand to multi-tab Dynamic Island (`Nhạc` / `File` / `Học bài` / `Hệ thống`) |
| **Drag Any File Over Island** | Auto-opens **File Shelf** drop zone |
| **Hold Left-Click & Drag** | Move Dynamic Island anywhere on screen (auto-saved; lockable in Settings) |
| **Mouse Wheel** | Adjust Windows master volume |
| **Click `⚙` or Right-Click Tray** | Open Live Settings / Toggle Start with Windows / Reset position |

## Download (No .NET Required)

1. Go to [**Releases**](https://github.com/ThanhTu149/windows-dynamic-island/releases/latest) and download **`DynamicIsland-v*-win-x64.exe`**.
2. Double-click to run directly — standalone portable `.exe`, no installation needed.
3. Click **`⚙`** inside the Island (or right-click the taskbar tray icon) to customize appearance and enable **Start with Windows**.

> **Note:** Because the binary is not code-signed with a paid certificate, Windows SmartScreen may show a warning on first run — click **More info → Run anyway** (or build from source below).

## Build from Source

- Requires Windows 10 (build 19041+) or Windows 11 and [.NET 10 SDK](https://dotnet.microsoft.com/).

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
