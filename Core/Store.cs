using System.Text.Json;
using System.Text.Json.Serialization;

namespace Isle.Core;

public class Settings
{
    public int Version { get; set; }                       // for one-off migrations

    // ---- General ----
    public bool StartWithWindows { get; set; } = false;
    public bool HideOnFullscreen { get; set; } = true;
    public double Scale { get; set; } = 1.0;               // 0.8 – 1.5
    public double CollapsedTransparency { get; set; } = 0; // 0 – 0.8
    public double ExpandedTransparency { get; set; } = 0;  // 0 – 0.5
    public int MonitorIndex { get; set; } = -1;            // -1 = primary
    public int Offset { get; set; } = 0;                   // -100 … 100 (% of half the free space)
    public bool ClickThrough { get; set; } = false;
    public double ClickThroughTransparency { get; set; } = 0.55;
    public string MusicPill { get; set; } = "TitleTime";   // TitleTime (song · clock) | Normal (clock · weather) | Title
    public List<string> HiddenPlayers { get; set; } = new();
    public bool ShowClock { get; set; } = true;
    public string PillDate { get; set; } = "off";
    public string ChristmasLights { get; set; } = "auto";    // lights under the island: auto (1 Dec – 6 Jan), on, off           // next to the clock: off, day (Sat), date (5 Dec), both (Sat 5 Dec)
    public bool ShowSeconds { get; set; } = false;
    public string TimeFormat { get; set; } = "Auto";       // Auto | 24 | 12
    public bool ShowBattery { get; set; } = true;
    public int OpenDelayMs { get; set; } = 150;
    public int CloseDelayMs { get; set; } = 350;

    // ---- Hotkeys ("Ctrl+Alt+I" style, empty = none) ----
    public Dictionary<string, string> Hotkeys { get; set; } = new()
    {
        ["ToggleIsland"] = "Ctrl+Alt+I",
        ["CommandBar"] = "Alt+Space",
        ["Clipboard"] = "Ctrl+Alt+V",
        ["PastePlain"] = "Ctrl+Alt+Shift+V",
        ["MicMute"] = "Ctrl+Alt+M",
        ["ClickThrough"] = "",
        ["NextPillStyle"] = "",
        ["ScreenshotArea"] = "Ctrl+Alt+S",
        ["ScreenshotFull"] = "Ctrl+Alt+Shift+S",
        ["ScreenText"] = "Ctrl+Alt+O",
        ["QrCode"] = "Ctrl+Alt+Q",
        ["ColorPicker"] = "Ctrl+Alt+C",
        ["DrawOnScreen"] = "Ctrl+Alt+D",
        ["RecordScreen"] = "Ctrl+Alt+R",
        ["Dictate"] = "Ctrl+Alt+H",
        ["VoiceCommand"] = "Ctrl+Alt+K",
        ["WhatSong"] = "Ctrl+Alt+N",
    };

    // ---- Voice ----
    public string VoiceModel { get; set; } = "base";        // base (fast) / small (more accurate)
    public string VoiceLanguage { get; set; } = "auto";     // auto, en, uk, ru, fr…
    public string VoiceMic { get; set; } = "";              // "" = Windows' default microphone
    public string AudDToken { get; set; } = "";             // song recognition (dashboard.audd.io)
    public string SongSource { get; set; } = "pc";          // pc (what the PC plays) / mic (the room)
    public bool MicActivity { get; set; } = true;           // the mic dot follows your voice in calls

    // ---- Weather ----
    public string City { get; set; } = "Geneva";
    public bool UseFahrenheit { get; set; } = false;       // °F·mph vs °C·m/s
    public bool TempInPill { get; set; } = true;
    public bool RainWarning { get; set; } = true;

    // ---- Sound ----
    public string VolumeDevice { get; set; } = "";         // "" = as in Windows
    public string MicDevice { get; set; } = "";            // "" = all microphones
    public string RecordMic { get; set; } = "";            // microphones for screen recordings, ids joined by "|"; "" = Windows' default
    public bool VolumeControlsPlayer { get; set; } = false;

    // ---- Live events ----
    public string CardDuration { get; set; } = "Normal";   // Short | Normal | Long
    public bool VolumeOsd { get; set; } = true;
    public bool MicCamDots { get; set; } = true;
    public bool Downloads { get; set; } = true;
    public string DownloadStyle { get; set; } = "Pill";    // Pill | Icon
    public string IgnoreFiles { get; set; } = "*.crdownload";
    public string BatteryCards { get; set; } = "Low";      // Never | Low | Always
    public int LowBattery { get; set; } = 20;
    public bool LayoutChange { get; set; } = true;
    public bool LayoutInPill { get; set; } = false;
    public bool CapsLock { get; set; } = true;
    public string DownloadsFolder { get; set; } = "";

    // ---- Clipboard ----
    public bool ClickPastes { get; set; } = true;
    public int ClipboardLimit { get; set; } = 200;
    public string ClipboardIgnoreApps { get; set; } = "KeePass.exe\nKeePassXC.exe\n1Password.exe\nBitwarden.exe";

    // ---- Modules ----
    public bool TabClipboard { get; set; } = true;
    public bool TabShelf { get; set; } = true;
    public bool TabNotes { get; set; } = true;
    public bool TabText { get; set; } = true;
    public bool TabWeather { get; set; } = true;
    public bool TabControl { get; set; } = true;
    public string HomePlayer { get; set; } = "Compact";    // Mirror (cover centred, soft reflection) | Fill (cover colours) | Compact (cover left)
    public string IslandShape { get; set; } = "Notch";      // Notch | Capsule
    public string IslandTheme { get; set; } = "Dark";       // Dark | Light | System
    public string IslandColor { get; set; } = "";           // "" = theme colour, otherwise #RRGGBB or "Rainbow"
    public bool LiquidEdge { get; set; }                    // bottom edge dances with the music
    public bool BelowTopTaskbar { get; set; }
    public bool MonitorSwitcher { get; set; } = true;       // small second island that switches monitor inputs
    public string SwitcherMonitor { get; set; } = "";       // DISPLAYn it sits on; "" = the monitor without the main island
    public Dictionary<string, int> MonitorPcInput { get; set; } = new();     // monitor name → the input the PC is on
    public Dictionary<string, string> InputLabels { get; set; } = new();     // "VG27A|11" → "PS5"
    public string Ps5Ip { get; set; } = "";
    public List<string> ColorHistory { get; set; } = new();
    public bool ShortcutsMade { get; set; }
    public bool Lyrics { get; set; } = true;                    // song lyrics on Home (LRCLIB)
    public bool PillSongTime { get; set; } = true;             // music pill shows the song's time instead of the clock
    public bool HideFromCapture { get; set; } = true;          // Isle is invisible in screenshots and recordings
    public string Language { get; set; } = "";              // "" = Windows language, en | ru | uk | fr
    public string ScreenshotFolder { get; set; } = "";
    public bool AnnotateScreenshots { get; set; } = true;
    public bool RecentShots { get; set; } = true;
    public int ShotPeekSeconds { get; set; } = 8;
    public string ShotPeekSide { get; set; } = "right";        // right, left, below the island
    public string ShotPeekSize { get; set; } = "M";            // S, M, L
    public bool PeekWindowsShots { get; set; } = true;         // also for Print Screen / Win+Shift+S / Snipping Tool
    public bool PillGpu { get; set; }
    public bool SmoothMouse { get; set; }
    public string MonitorDevice { get; set; } = "";           // DISPLAY2 — which screen the island is on ("" = main)                     // proportional pointer crossing between screens of different sizes
    public string PhoneKey { get; set; } = "";               // the phone link's key (kept, so the phone's home-screen icon keeps working)                         // only the island window on the graphics card (test)            // little island after a screenshot: 0 off, -1 until closed
    public int RecordFps { get; set; } = 30;
    public bool RecordCursor { get; set; } = true;
    public bool RecordWithSnippingTool { get; set; }
    public string RecordAudio { get; set; } = "pc";          // none, pc (what the PC plays), mic, pcmic
    public bool Notifications { get; set; } = true;
    public bool CallCards { get; set; } = true;               // incoming calls as a card that waits          // Windows notifications as island cards
    public bool NotifyHideText { get; set; }                  // only "Telegram · new notification", no message text
    public int NotifySeconds { get; set; } = 5;
    public List<string> NotifyMuted { get; set; } = new();
    public bool InstallDeclined { get; set; }                  // "just run it from here" was chosen once            // recent screenshots strip on the Shelf tab
    public bool ElsewhereBadge { get; set; } = true;         // "playing on another device" badge     // arrow / box / pen inside the selection before saving
    public bool MediaPlayer { get; set; } = true;
    public bool ShelfModule { get; set; } = true;
    public bool Launcher { get; set; } = true;
    public bool FileSearch { get; set; } = true;
    public string SearchFolders { get; set; } = "";
    public string SearchEngine { get; set; } = "Auto";     // Auto (like the default browser) | Google | Bing | DuckDuckGo
    public List<string> LauncherItems { get; set; } = new();

    // ---- Calendar (read from iCal links: Google, Outlook, iCloud …) ----
    public List<CalendarSource> Calendars { get; set; } = new();
    public int CalendarLead { get; set; } = 10;              // card this many minutes before; 0 = no card
    public bool NextEventInPill { get; set; } = true;
    public bool TodayOnHome { get; set; } = true;            // the rest of today's plans as a strip on Home        // "Standup · 12 min" in the pill shortly before
    public bool TabCalendar { get; set; } = true;

    // ---- Devices ----
    public bool DeviceBatteries { get; set; } = true;        // controllers, headphones … in Control and cards
    public bool ControllerInPill { get; set; } = true;       // (old) gamepad % next to the clock
    public string BatteryPillStyle { get; set; } = "icon";    // icon + %, battery + %, icon + battery, icon only (coloured by charge)
    public string BatteryInPill { get; set; } = "gamepad";   // whose charge sits next to the clock: off, gamepad, mouse, keyboard, headset, any

    // ---- Focus (Pomodoro) ----
    public int FocusMinutes { get; set; } = 25;
    public int BreakMinutes { get; set; } = 5;
    public bool FocusSilence { get; set; } = true;           // no small cards while focusing

    // ---- Look ----
    public bool AlbumColors { get; set; } = true;            // pill glow and accents take the album cover's colour

    // ---- Panel (the opened island) ----
    public int PanelWidth { get; set; } = 688;
    public double PanelRadius { get; set; } = 26;
    public double CardRoundness { get; set; } = 1.0;       // × the built-in corner radii
    public double CardContrast { get; set; } = 1.0;        // how much cards stand out from the panel
    public string TabLabels { get; set; } = "Active";      // Active | All | None
    public string PanelAnimation { get; set; } = "Smooth"; // Smooth | Springy | Fast | Off
    public bool HeaderClock { get; set; } = true;
    public bool HeaderPrivacy { get; set; } = true;          // (old, both buttons)
    public bool HeaderMic { get; set; } = true;
    public bool HeaderCam { get; set; } = true;
    public bool MicDot { get; set; } = true;                 // dot in the pill while an app listens
    public bool CamDot { get; set; } = true;                 // dot in the pill while an app films
    public bool GpuDrawing { get; set; }                     // off: drawn without the graphics card (NVIDIA overlay leaves Isle alone)

    // ---- Home layout ----
    public List<string> HomeTiles { get; set; } = new() { "area", "full", "ocr", "qr", "color", "plain", "record", "command" };
    public bool HomeVolume { get; set; } = true;

    // ---- Downloads ----
    public bool SteamDownloads { get; set; } = true;
    public string ExtraDownloadFolders { get; set; } = "";   // torrent and other folders, one per line

    // ---- Window layouts ----
    public bool AutoArrange { get; set; } = true;
    public List<WindowRule> WindowRules { get; set; } = new();

    // ---- Updates ----
    public bool AutoUpdate { get; set; } = true;
    public string UpdateRepo { get; set; } = "";             // owner/repo on GitHub; "" = the built-in one
    public string SkippedVersion { get; set; } = "";
}

/// <summary>A plan made in Isle itself (no account needed).</summary>
public class LocalEvent
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public bool AllDay { get; set; }
    public string Color { get; set; } = "#FF9F0A";
    public string Repeat { get; set; } = "";               // "" | daily | weekdays | weekly | monthly | yearly
    public DateTime? RepeatUntil { get; set; }
    public List<DateTime> Skip { get; set; } = new();       // single occurrences deleted from a series
    public int? Reminder { get; set; }                      // minutes before; null = as in settings, -1 = none
    public string Location { get; set; } = "";
    public string Notes { get; set; } = "";
}

/// <summary>Where an app's window goes: a monitor and a part of it (fractions of its work area).</summary>
public class WindowRule
{
    public string Process { get; set; } = "";       // "Discord", "Spotify"
    public string Title { get; set; } = "";         // friendly name shown in settings
    public string Monitor { get; set; } = "";       // DISPLAY1 …
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; } = 1;
    public double H { get; set; } = 1;
    public string Layout { get; set; } = "";        // layout key, when placed in a zone
    public int Zone { get; set; } = -1;
}

public class CalendarSource
{
    public string Name { get; set; } = "Calendar";
    public string Url { get; set; } = "";
    public string Color { get; set; } = "#BF5AF2";
    public bool Enabled { get; set; } = true;
}

public class Note
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Text { get; set; } = "";
    public string Xaml { get; set; }              // formatted content (bold, lists…)
    public DateTime Updated { get; set; } = DateTime.Now;

    [JsonIgnore]
    public string When => Updated.Date == DateTime.Today ? Updated.ToString("HH:mm") : Updated.ToString("d MMM");

    [JsonIgnore]
    public string Title
    {
        get
        {
            var first = (Text ?? "").Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
            if (first.Length == 0) return Isle.Core.Loc.T("Note");
            return first.Length > 18 ? first[..18] + "…" : first;
        }
    }
}

public class ClipItem
{
    public string Text { get; set; } = "";
    public string Source { get; set; } = "";

    // pictures (Lightshot, Snipping Tool, "Copy image" in a browser …) are kept as PNG files
    public string ImagePath { get; set; }
    public int ImgW { get; set; }
    public int ImgH { get; set; }
    public string Hash { get; set; }

    [JsonIgnore] public bool IsImage => !string.IsNullOrEmpty(ImagePath);
    [JsonIgnore] public System.Windows.Visibility ImageVis => IsImage ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    [JsonIgnore] public System.Windows.Visibility TextVis => IsImage ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

    private System.Windows.Media.ImageSource _thumb;
    [JsonIgnore]
    public System.Windows.Media.ImageSource Thumb
    {
        get
        {
            if (_thumb != null || !IsImage || !File.Exists(ImagePath)) return _thumb;
            try
            {
                var bi = new System.Windows.Media.Imaging.BitmapImage();
                bi.BeginInit();
                bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;   // don't keep the file locked
                bi.DecodePixelWidth = 120;                                               // small: cheap on memory
                bi.UriSource = new Uri(ImagePath);
                bi.EndInit();
                bi.Freeze();
                _thumb = bi;
            }
            catch { }
            return _thumb;
        }
    }

    [JsonIgnore]
    public string Meta
    {
        get
        {
            var age = DateTime.Now - Copied;
            string a = age.TotalMinutes < 1 ? "now" : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} min"
                     : age.TotalDays < 1 ? $"{(int)age.TotalHours} h" : $"{(int)age.TotalDays} d";
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(Source)) parts.Add(Source);
            parts.Add(a);
            if ((Text?.Length ?? 0) > 300) parts.Add($"{Text.Length} chars");
            return string.Join(" · ", parts);
        }
    }
    public DateTime Copied { get; set; } = DateTime.Now;
    public bool Pinned { get; set; }

    [JsonIgnore]
    public string PinGlyph => Pinned ? "★" : "☆";

    [JsonIgnore]
    public string PinnedMark => Pinned ? "  ★" : "";

    [JsonIgnore]
    public string Preview
    {
        get
        {
            if (IsImage) return $"{Loc.T("Image")} {ImgW}×{ImgH}";
            var t = (Text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            return t.Length > 220 ? t[..220] + "…" : t;
        }
    }
}

public class ShelfEntry
{
    public string Path { get; set; }
    public DateTime Added { get; set; } = DateTime.Now;
    public bool FromPhone { get; set; }
}

/// <summary>Tiny JSON persistence in %AppData%\Isle. Everything stays on this computer.</summary>
public static class Store
{
    public static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Isle");

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static T Load<T>(string name) where T : new()
    {
        try
        {
            var p = Path.Combine(Dir, name);
            if (File.Exists(p))
                return JsonSerializer.Deserialize<T>(File.ReadAllText(p)) ?? new T();
        }
        catch { /* corrupted file: start fresh */ }
        return new T();
    }

    /// <summary>Set while importing settings: the running Isle must not save its old state over the new files.</summary>
    public static bool Frozen;

    public static void Save<T>(string name, T value)
    {
        if (Frozen) return;
        try
        {
            Directory.CreateDirectory(Dir);
            var p = Path.Combine(Dir, name);
            var tmp = p + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, Opts));
            File.Move(tmp, p, true);
        }
        catch { }
    }
}
