<p align="center">
  <img src="Assets/isle.png" width="96" alt="Isle">
</p>

<h1 align="center">Isle</h1>
<p align="center"><b>A Dynamic Island for Windows</b> · free and open source</p>

<p align="center">
  <a href="https://github.com/Rassoo/isle/releases/latest"><b>⬇ Download Isle.exe</b></a>
  &nbsp;·&nbsp;
  <a href="#source-code">Source code</a>
</p>

---

Isle sits at the top of your screen like the iPhone's Dynamic Island. It stays small, shows what's happening right now, and opens into a full panel when you hover it.

### In the pill
- **Music** — cover, song and artist, song time, a progress line and a liquid edge that moves with the beat
- **Lyrics** — the line being sung, in time with the song
- **Meetings** — "Standup · 12 min" before your next event, with a Join button for Meet, Zoom and Teams
- **Focus** — a Pomodoro countdown that keeps small notifications quiet
- **Notifications and calls** — Telegram, Discord, WhatsApp, Outlook… as island cards with the sender's picture
- **Live cards** — screenshots, recordings, downloads, timers, reminders, colour picker, low battery, keyboard layout, Caps Lock
- **Weather**, clock, laptop battery and the charge of your mouse or controller

### In the panel
- **Home** — player with lyrics, volume per app and output, app launcher, today's plans
- **Clipboard** — text and image history, pinned items, paste without formatting
- **Shelf** — drop files on the island to keep them handy; your recent screenshots, ready to drag into a chat
- **Notes**, a big timer and reminders
- **Weather** — hourly and weekly forecast
- **Calendar** — your own plans ("Gym tomorrow 18:00"), drag to move them, plus Google, Outlook or iCloud
- **Control** — Wi-Fi, Bluetooth, dark theme, monitor brightness, focus, device batteries, power

### Also
- Command bar (Alt+Space): apps, files, calculator, currency
- Screenshots with mark-up right on the selection: arrows, boxes, blur, text, numbered steps
- Screen recording to MP4 with PC sound and microphone, text from the screen (OCR), QR codes
- Monitor arrangement and input switcher (PC ⇄ console) for DDC/CI monitors
- Your phone as a remote: open `isle.local` on the same Wi-Fi
- Notch or capsule shape, any colour, light / dark, size and position
- English, Українська, Русский, Français
- Updates itself from this page

## Install
1. Download **Isle.exe** from [Releases](https://github.com/Rassoo/isle/releases/latest).
2. Run it. Windows may show *"Windows protected your PC"* — click **More info → Run anyway** (the app isn't code-signed).
3. Click **Yes** to install: Isle goes to the Start menu, starts with Windows and updates itself. Remove it any time in Windows Settings → Apps. Settings: hover the island → ⚙.
4. Moving to a new PC? Settings → Updates & about → **Export settings**, then **Import** on the new one.

Windows 10 (2004+) or Windows 11, 64-bit. Nothing else to install.

## Privacy
Everything stays on your PC: settings, notes, clipboard and plans are plain files in `%AppData%\Isle`. There are no accounts, no analytics and no API keys. Isle only goes online for the weather (MET Norway, Open-Meteo), song lyrics (LRCLIB), exchange rates (open.er-api.com), calendars you add yourself and update checks on this page — you can check every one of these in the code below.

---

## Source code

Isle is written from scratch in **C# / .NET 8 (WPF)**. All of it is in this repository, and every release on the [Releases](https://github.com/Rassoo/isle/releases) page is built from it.

### Build it yourself
1. Windows 10/11, 64-bit. Download this repository (**Code → Download ZIP**, or `git clone https://github.com/Rassoo/isle`).
2. Double-click **`build-and-run.bat`**. The first time it installs the .NET 8 SDK with winget and asks you to run it again; then it builds `publish\Isle.exe` and starts it.
3. **`make-release.bat`** builds the single-file `release\Isle.exe` — the same kind of file as on the Releases page — that runs without .NET installed.

Or with the .NET 8 SDK: `dotnet run -c Release`.

### Where things are
| | |
|---|---|
| `IslandWindow.*` | The island: the pill, the open panel and its tabs, cards, music, calendar |
| `SettingsWindow.*` | Settings |
| `CaptureOverlay.cs`, `ShotPeek.cs`, `DrawOverlay.cs` | Screenshots, mark-up, the little screenshot island, drawing on screen |
| `CommandWindow.*` | The command bar (Alt+Space) |
| `SwitcherWindow.cs` | The monitor input switcher |
| `Services/` | Music, sound, notifications, weather, lyrics, calendar, batteries, recording, phone remote, updates… |
| `Core/` | Settings storage, translations, theme, Windows API calls, installer, monitor layout |

### Contributing
Found a bug or have an idea? Open an [issue](https://github.com/Rassoo/isle/issues). Pull requests are welcome.

## License
[MIT](LICENSE) — free to use, change and share, as long as the copyright notice stays.
