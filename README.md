# Isle — a Dynamic Island for Windows

Your own island app, written from scratch in C# / .NET 8 (WPF).

## Run it

1. Unzip anywhere (e.g. `Documents\Isle`).
2. Double-click **build-and-run.bat**.
   - The first time, it installs the .NET 8 SDK via winget, then asks you to run it again.
   - It builds `publish\Isle.exe` and starts it.
3. If the original Island is running, quit it first: both want **Alt+Space**.
   (If Alt+Space is taken, Isle falls back to **Ctrl+Alt+Space**.)

Windows SmartScreen may warn the first time because the exe isn't signed. Click "More info" → "Run anyway".

## What's in v0.1

**The pill** (top centre; hover or click to open it, right-click for settings) shows, in priority order:
- short notifications: copied, download finished, timer done
- download in progress from Chrome, Edge, Firefox or Opera (name + size so far)
- running timer countdown
- now playing (album art + title) from any app using Windows media controls
- otherwise: clock · weather · battery
- orange dot = microphone in use, green dot = camera in use
- hides itself automatically when an app is fullscreen

**Expanded island tabs**
- **Home**: music controls, weather (now, low/high, wind, next 12 h), timers (1/5/10/25 min or custom: `7`, `1:30`, `45s`, `1h30m`), status row
- **Clipboard**: text history (60 items), search, pin ★, click to copy again. Skips content that password managers mark as secret.
- **Shelf**: drop files onto the island to park them; drag them out into any app; double-click to open
- **Notes**: multiple notes with autosave
- **Settings**: weather city, °C/°F, hide on fullscreen, start with Windows

**Command bar** (Alt+Space): apps, files (Desktop/Documents/Downloads/Pictures/Videos/Music), maths (`12*7+3`), currency (`100 usd to chf`, `50 eur uah`), web search fallback. ↑/↓ to choose, Enter to run, Esc to close.

## Data and network

Everything is saved as JSON in `%AppData%\Isle` (settings, notes, clipboard, shelf, error.log).
The only network calls are weather (Open-Meteo geocoding + MET Norway) and exchange rates (open.er-api.com). No API keys are needed.

## Code map

| File | What it does |
|---|---|
| `IslandWindow.xaml(.cs)` | The pill + expanded island UI and all its logic |
| `CommandWindow.xaml(.cs)` | Alt+Space launcher |
| `Services/MediaService.cs` | Now playing via Windows media controls |
| `Services/WeatherService.cs` | City lookup + forecast |
| `Services/SystemServices.cs` | Battery, mic/camera detection, downloads watcher, timers, autostart |
| `Services/LauncherService.cs` | App/file index, maths, currency |
| `Core/Native.cs` | Win32 calls (hotkey, clipboard listener, no-focus window, fullscreen check) |
| `Core/Store.cs` | JSON storage + data models |
