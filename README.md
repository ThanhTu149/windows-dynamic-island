# Windows Dynamic Island

A lightweight, native **macOS / iOS-inspired Dynamic Island** for Windows 10 & Windows 11, built with **C# WPF (.NET 10)**, **Windows SMTC**, and **WASAPI Loopback FFT**.

## Features

- **Universal Media Detection (2-Layer Engine):**
  - **Layer 1 — Windows SMTC (`GlobalSystemMediaTransportControls`):** Automatically catches media from **Spotify, Chrome / Edge / Firefox / Brave / Cốc Cốc (YouTube, SoundCloud, etc.), Folia, Apple Music, VLC**, and more — complete with artwork thumbnails, title, artist, source badge, interactive seek bar, and multi-session switching (`1/2 ⇄`).
  - **Layer 2 — WASAPI Core Audio Fallback:** Detects any other application or game outputting sound even when it does not publish SMTC metadata.
- **Real-Time 5-Band FFT Audio Visualizer:**
  - Captures live desktop audio via **WASAPI Loopback** and runs a **1024-point Hann-windowed Radix-2 FFT** across 5 musical frequency bands (Sub-Bass, Bass, Vocals/Mid, Upper-Mid/Snare, Treble/Hi-Hat) with automatic gain control so bars dance accurately to every beat even at low volume.
- **Dynamic Blurred Artwork Backdrop:**
  - Extracts the playing video/song artwork and uses it as a blurred glass background (`BitmapCache`-accelerated) while dynamically tinting the equalizer bars to the artwork's dominant accent color.
- **macOS-Style Vector Icons & Smooth Animations:**
  - Crisp custom vector icons inspired by Apple SF Symbols (rounded `backward.fill`, `play.fill`, `pause.fill`, `forward.fill`, dynamic speaker waves, and live battery pill), plus spring-like expand/collapse transitions.
- **Drag-to-Move & Non-Intrusive Overlay:**
  - Drag anywhere on the screen and automatically remember the saved position.
  - Uses `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE` so it stays cleanly out of `Alt + Tab` and never steals window focus from games or apps.
- **Battery & Resource Friendly:**
  - Adaptive refresh rate (40 fps when playing/hovering, drops to ~3 fps when idle), cached GPU blur backdrop, and ~0.6% steady-state CPU usage.
- **System Tray Controls:**
  - Left-click tray icon to show/hide.
  - Right-click menu for **Start with Windows**, **Auto-hide on Fullscreen (Games/Videos)**, **Reset to Top-Center**, **Switch Media Source**, and **Exit**.

## Controls

| Action | Behavior |
| --- | --- |
| **Hover / Click** | Expand to full media & status card |
| **Drag (Hold Left-Click)** | Move Dynamic Island anywhere on screen (auto-saved) |
| **Mouse Wheel** | Adjust Windows master volume |
| **Click Progress Bar** | Seek track position (for apps supporting seek) |
| **Click Speaker Icon** | Mute / Unmute Windows audio |
| **Click `1/2 ⇄` Badge** | Switch between multiple active media players |

## Requirements

- Windows 10 (build 19041+) or Windows 11
- [.NET 10 SDK / Desktop Runtime](https://dotnet.microsoft.com/) (to build from source)

## Build & Run

```powershell
git clone https://github.com/ThanhTu149/windows-dynamic-island.git
cd windows-dynamic-island
dotnet build -c Release
.\bin\Release\net10.0-windows10.0.19041.0\DynamicIsland.exe
```

## Project Structure

```text
windows-dynamic-island/
├── App.xaml / App.xaml.cs               # Single-instance guard, system tray menu & Windows Startup toggle
├── MainWindow.xaml / MainWindow.xaml.cs # Morphing Dynamic Island UI, drag-to-move & adaptive animation loop
├── Services/
│   ├── MediaSessionService.cs           # WinRT SMTC multi-session manager, artwork hash cache & accent extractor
│   ├── AudioSpectrumService.cs          # Real-time 1024-pt 5-band FFT via WASAPI Loopback Capture
│   ├── CoreAudioService.cs              # WASAPI peak meter, active audio app fallback & master volume control
│   └── NativeWindowHelper.cs            # Win32 overlay styles (no-activate/toolwindow), topmost & fullscreen check
└── WindowsDynamicIsland.csproj
```

## License

MIT License — see [LICENSE](LICENSE) for details.
