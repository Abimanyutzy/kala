# Kala — Living Notch & Dynamic Island for Windows

![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%7C%2011-0078D4?logo=windows&logoColor=white)
![Framework](https://img.shields.io/badge/.NET-8.0%20WPF%20%2B%20WinRT-512BD4?logo=dotnet&logoColor=white)
![Version](https://img.shields.io/badge/Version-0.4.0-10B981)

**Kala** is an interactive desktop companion that transforms the top-center area of your Windows screen into a fluid, 90 FPS **Dynamic Island / Living Notch**. Built with **.NET 8 (WPF, Windows Forms & WinRT SMTC)**, it combines universal media controls, real-time synced lyrics, a drag-and-drop file shelf, system HUD overlays, an expressive cursor-tracking mascot, productivity widgets, a weekly agenda, and an unlimited clipboard manager in one lightweight overlay.

---

## ✨ Key Features

### 1. 🎵 Interactive Notch & Universal Media Control (`♪ Music` Tab)
- **90 FPS Spring Morphing Physics**: Smoothly expands when hovered and collapses when the cursor moves away.
- **Universal Media Integration**: Connects to any active media session on Windows (Spotify, YouTube on Chrome/Edge/Firefox, Apple Music, VLC, etc.) via **Windows Runtime System Media Transport Controls (WinRT SMTC)**.
- **Dynamic Album Art Accent & Equalizer**: Extracts the dominant color palette from the current track's album cover to dynamically theme progress bars, lyrics buttons, and animated equalizer bars.
- **Real-Time Synced Lyrics**: Fetches time-synced lyrics automatically via **LRCLIB** (with multi-stage fallback and Romanized/Latin script preference for non-Latin songs). Splits the notch into a dual-pane view with glowing active lines, click-to-seek support, and live mini-lyrics on the collapsed notch.

### 2. 📁 Drag & Drop File Shelf (`📁 Shelf` Tab)
- **Auto-Expand on File Drag**: Drag any file or folder toward the top of the screen and the notch automatically opens to the **File Shelf**.
- **Temporary Holding Rack**: Displays native Windows file icons, file extensions, and sizes for quick staging.
- **Drag-Out to Any App**: Drag individual file cards—or click **`⇪ Drag All`**—straight out of the notch into WhatsApp, Discord, web browsers, email clients, or File Explorer windows.
- **Quick Actions**: Open files directly (`↗`), reveal them in File Explorer (`📂`), or add files via the picker (`+ Pick File`).

### 3. 🎛️ System HUD Overlay (`Volume`, `Brightness`, `Caps Lock`, `Num Lock`)
- **Live Hardware HUD in Notch**: Adjusting system **Volume (Up/Down/Mute)**, **Screen Brightness**, or toggling **Caps Lock** and **Num Lock** triggers a sleek 2-second HUD bar and status badge directly inside the collapsed notch.
- **Mouse Wheel Volume Control**: Scroll the mouse wheel over the collapsed notch to adjust system volume on the fly, or **middle-click** to toggle **Mute / Unmute**.

### 4. 👀 Interactive Mascot ("Kala Eyes")
- **Real-Time Cursor Tracking**: When the notch is collapsed and idle (no album art active), a pair of expressive eyes on the left side of the notch tracks your mouse cursor across the screen in real time.
- **Natural Blinking & Sleep Mode**: Blinks naturally every few seconds, squints happily when clicked, and drifts into sleep mode (`︶ ︶`) after 25 seconds of cursor inactivity.
- **Idle Dashboard Companion**: Appears alongside the clock on the Music tab when no media is playing—click the mascot for interactive greetings and quick tips.

### 5. ⊞ Customizable Dual-Slot Widgets (`⊞ Widgets` Tab)
Display any **2 widgets side-by-side** from **8 built-in modules**:
1. **This Week (`Week`)**: 7-day calendar strip with daily task progress and upcoming agenda highlights.
2. **Prayer Times (`Prayer`)**: Offline 5-time Islamic prayer schedule (Fajr, Dhuhr, Asr, Maghrib, Isha) with live countdowns across 10 major Indonesian cities.
3. **Hydration Tracker (`Water`)**: Daily water intake tracker (liters & percentage) with quick `+ 250 ml` and `Reset` buttons.
4. **Pomodoro Focus (`Focus`)**: 25-minute focus timer that also displays live progress on the collapsed notch.
5. **World Clock (`WorldClock`)**: International time zones (Tokyo, London, New York, Makkah, Sydney, Seoul).
6. **Battery Status (`Battery`)**: Real-time laptop/PC battery percentage and charging status indicator.
7. **Moon Phase (`Moon`)**: Astronomical calculation of tonight's lunar phase and illumination percentage.
8. **Event Countdown (`Countdown`)**: Remaining days until your custom milestone or event date.

### 6. ✓ Weekly To-Do Calendar & Due Warnings (`✓ Agenda` Tab)
- **7-Day Calendar Strip (Mon–Sun)**: Visual dot indicators (`•`) for active tasks and red exclamation badges (`!`) for overdue items.
- **Due Time Alerts**: Automatic warning banners, `⚠️ OVERDUE` / `⏳ DUE SOON` badges, and system tray notifications with audio alerts when a scheduled task reaches its due time.

### 7. ⎘ Unlimited Clipboard History (`⎘ Clips` Tab)
- Automatically captures every text snippet you copy (`Ctrl+C`) with unlimited history. Click any entry to copy it back to your clipboard instantly.

### 8. ⚙ Built-In Settings & Appearance Customization (`⚙` Panel)
Click the **`⚙`** gear button in the top-right corner of the notch to customize:
- **6 Color Themes**: *Kala Blue*, *Cosmic Purple*, *Emerald Green*, *Sakura Red*, *Sunset Gold*, and *Monochrome*.
- **Multi-Monitor & Horizontal Offset**: Move the notch across Monitor 1, Monitor 2, etc., and fine-tune horizontal alignment (`◀` / `▶`).
- **Notch UI Scale**: Resize the entire interface (`90%`, `100%`, `110%`, `120%`).
- **Feature Toggles**: Enable or disable *Mascot Eyes*, *System HUD*, *Scroll Volume*, *Minimal Notch*, *Floating Style*, *Glass Finish*, and *Status Ring*.
- **Run on Windows Startup**: Toggle automatic launch at login from the System Tray menu.

---

## 🗂️ Project Architecture

```text
Kala/
├── App.xaml / App.xaml.cs         # Application lifecycle, single-instance mutex, System Tray menu & icon
├── AppSettings.cs                 # JSON persistence for user preferences, tasks, widgets, and theme settings
├── Kala.csproj                    # .NET 8 WPF + WinForms + WinRT project configuration
├── Native.cs                      # Win32 P/Invoke APIs (window styles, hit-testing, top-most overlay, hooks)
├── NotchWindow.xaml               # Main Dynamic Island UI layout, tabs, HUD bars, and settings drawer
├── NotchWindow.xaml.cs            # 90 FPS spring physics engine, UI state machine, mascot & widget controllers
├── StartupManager.cs              # Windows Registry startup registration helper
├── Theme.cs                       # Dynamic color palettes and glass/floating visual presets
├── Services/
│   ├── ClipboardService.cs        # Win32 clipboard listener for unlimited text history
│   ├── ColorUtil.cs               # Dominant color extraction from album art bitmaps
│   ├── FileShelfService.cs        # Drag-and-drop file staging & native shell icon extraction
│   ├── LyricsService.cs           # LRCLIB synced lyrics fetcher, LRC parser & script analyzer
│   ├── MediaService.cs            # WinRT GlobalSystemMediaTransportControlsSessionManager integration
│   ├── SoundEffectsService.cs     # Synthesized UI feedback & notification sound generator
│   ├── SystemHudService.cs        # CoreAudio volume, WMI brightness, and keyboard lock state monitor
│   └── SystemInfoService.cs       # System power/battery and hardware status provider
└── publish/
    └── Kala.exe                   # Pre-built standalone Windows x64 executable
```

---

## 🚀 Getting Started

### Option 1: Run the Pre-Built Executable
A ready-to-run build is included in the [`publish/`](./publish) folder (requires [.NET 8 Desktop Runtime x64](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)):

```powershell
.\publish\Kala.exe
```

### Option 2: Run from Source (Development Mode)
Ensure you have the **.NET 8.0 SDK** installed on Windows 10 (build 19041+) or Windows 11:

```powershell
dotnet run
```

### Option 3: Build a Single-File Release Executable
*(Close any running instance of Kala from the System Tray before publishing)*

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

---

## 🗺️ Roadmap Status

- [x] **Phase 1 — Core Dynamic Island**: 90 FPS spring morphing notch, clock, WinRT SMTC media controls, LRCLIB synced lyrics, dynamic album art accent colors.
- [x] **Phase 2 — Pro Productivity Suite**: Floating & Glass styles, Status Ring, Minimal Notch mode, 8 customizable widgets (dual-slot), Weekly To-Do Calendar with due alerts, Unlimited Clipboard history.
- [x] **Phase 3 — Living Companion & System Utilities**: Drag-and-Drop File Shelf, System HUD Overlay (Volume, Brightness, Caps/Num Lock + Mouse Wheel Volume), Interactive Cursor-Tracking Mascot Eyes, and In-Notch Settings Panel (6 Themes, Multi-Monitor, UI Scaling).

---

## 📄 License

This project is open source and available for personal and educational use.
