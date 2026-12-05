using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Media;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Isle.Core;
using Isle.Services;

namespace Isle;

public record HourVm(string TimeText, string Icon, string TempText);

public class ShelfItem : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
    private ImageSource _icon, _big;
    private bool _thumbLoading;
    public string FullPath { get; set; }
    public DateTime Added { get; set; } = DateTime.Now;
    public bool FromPhone { get; set; }
    public ImageSource IconImage => _icon ??= ShellIcons.Get(FullPath);
    public ImageSource BigIcon => _big ??= ShellIcons.GetLarge(FullPath, 96);
    /// <summary>Photos and videos show as a rounded picture; other files as their icon.</summary>
    public bool IsPicture => System.IO.Path.GetExtension(FullPath).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".heic" or ".webp" or ".gif" or ".bmp" or ".mp4" or ".mov";
    private ImageSource _thumb;
    /// <summary>
    /// The file's picture. Made in the background (a 12-megapixel phone photo takes a while): until it's ready the
    /// tile stays plain instead of the whole island waiting for it.
    /// </summary>
    public ImageSource Thumb
    {
        get
        {
            if (_thumb != null || _thumbLoading) return _thumb;
            _thumbLoading = true;
            var path = FullPath;
            Isle.Core.ShellThumbnail.GetAsync(path, 192, src =>
            {
                _thumb = src ?? (ImageSource)BigIcon;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Thumb)));
            });
            return null;
        }
    }
    public Visibility PictureVis => IsPicture ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IconVis => IsPicture ? Visibility.Collapsed : Visibility.Visible;
    public string SourceGlyph => FromPhone ? "\uE8EA" : "\uE7F4";
    public Brush SourceBrush => FromPhone ? new SolidColorBrush(Color.FromRgb(0x64, 0xA8, 0xFF)) : new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93));
    public string AddedText => Added.Date == DateTime.Today ? Added.ToString("HH:mm")
                             : Added.Date == DateTime.Today.AddDays(-1) ? Isle.Core.Loc.T("yesterday") : Added.ToString("d MMM", Isle.Core.Loc.Culture);
    public string Name => System.IO.Path.GetFileName(FullPath.TrimEnd('\\', '/')) is { Length: > 0 } n ? n : FullPath;
    public string Folder => System.IO.Path.GetDirectoryName(FullPath.TrimEnd('\\', '/')) ?? "";
}

public partial class IslandWindow : Window
{
    private const double CollapsedWindowH = 124;   // enough for the tallest card + shadow; the full height only while open
    private const double CompactH = 30, Ear = 10, ExpandedH = 334;
    private double ExpandedW => Math.Clamp(_settings?.PanelWidth ?? 688, 600, 840);
    private static readonly string[] HotkeyActions =
        { "ToggleIsland", "CommandBar", "Clipboard", "PastePlain", "MicMute", "ClickThrough", "NextPillStyle",
          "ScreenshotArea", "ScreenshotFull", "ScreenText", "QrCode", "ColorPicker", "DrawOnScreen", "RecordScreen",
          "Dictate", "VoiceCommand", "WhatSong" };

    // data
    private readonly Settings _settings;
    private List<Note> _notes;
    private readonly ObservableCollection<ClipItem> _clips;
    private readonly ObservableCollection<ShelfItem> _shelf;
    private readonly ObservableCollection<IsleTimer> _timers = new();
    private ICollectionView _clipView;

    // services
    private readonly MediaService _media = new();
    private readonly WeatherService _weather = new();
    private readonly LauncherService _launcher = new();
    private DownloadsService _downloads;
    private CommandWindow _cmd;
    private readonly AudioService _audio = new();
    private SettingsWindow _settingsWin;
    private readonly ObservableCollection<ShelfItem> _launcherItems = new();

    // state
    private IntPtr _hwnd;
    private bool _expanded;
    private double _compactW = 220;
    private DispatcherTimer _eq;
    private readonly Random _rnd = new();
    private Color _accent = Color.FromRgb(0xFF, 0x37, 0x5F);
    private long _dlLastBytes;
    private DateTime _dlLastAt;
    private double _dlSpeed;
    private DispatcherTimer _tick, _hover, _collapse, _noteSave;
    private int _secs;
    private string _flashIcon, _flashText;
    private AlertData _alert;                                  // short card (screenshot, copied, not found …)
    private readonly List<AlertData> _sticky = new();          // reminders / timers: stay until you answer
    private AlertData _renderedAlert;
    private DateTime _alertUntil => _alert?.Until ?? default;

    /// <summary>What a card shows. Island-style: icon or preview, title, second line, buttons on the right.</summary>
    public sealed class AlertData
    {
        public string Kind = "info", Title = "", Sub, OpenPath, DragPath;
        public ImageSource Thumb;            // screenshot preview or file icon
        public bool ThumbIsIcon;
        public Color? Swatch;
        public List<Color> History;
        public List<(string Label, string Glyph, bool Primary, Action Act)> Actions = new();
        public bool Sticky;
        public bool RoundThumb;              // a person's picture (notifications)
        public Action OnClick;               // clicking the card (opens the app that sent the notification)
        public DateTime Until;
        public int Rings;
    }

    private AlertData CurrentAlert => _alert != null && DateTime.Now < _alert.Until ? _alert : _sticky.FirstOrDefault();
    private double _compactH = 30;
    private DateTime _flashUntil;
    private string _selfCopy;
    private bool _micOn, _camOn;
    private string _privacyWho, _micApps = "", _camApps = "";
    private readonly Dictionary<string, bool> _hotkeyOk = new();
    private DispatcherTimer _fast;
    private TrayIcon _tray;
    private SwitcherWindow _switcher;

    /// <summary>Shows or hides the monitor-input switcher island on the other screen.</summary>
    public void ApplySwitcher()
    {
        if (!IsLoaded) return;
        if (_settings.MonitorSwitcher && Native.Monitors().Count > 1)
        {
            if (_switcher == null) { _switcher = new SwitcherWindow(this, _settings); _switcher.Show(); }
            else { _switcher.ApplyLook(); _switcher.Place(); }
        }
        else if (_switcher != null) { _switcher.Close(); _switcher = null; }
    }

    /// <summary>Left edges of monitors that are showing another device right now (e.g. a console on HDMI).</summary>
    private readonly HashSet<int> _awayMonitors = new();

    /// <summary>Called by the switcher: while a monitor shows the PS5, the island moves to a screen you can see.</summary>
    public void SetMonitorAway(int left, bool away)
    {
        bool changed = away ? _awayMonitors.Add(left) : _awayMonitors.Remove(left);
        if (!changed) return;
        PlaceWindow();
        Dispatcher.InvokeAsync(PlaceWindowAfterLayout, DispatcherPriority.Loaded);
        if (away) Alert("info", L("Isle moved to this screen"), L("It goes back when the monitor returns to the PC"), 4);
    }

    /// <summary>The monitor the island should be on: the chosen one, unless it is showing another device.</summary>
    private Native.MonitorInfo IslandMonitor()
    {
        var mons = Native.Monitors();
        if (mons.Count == 0) return null;
        // by the monitor's device name (stable when screens are added or removed), the older index, or the main screen
        var m = (!string.IsNullOrEmpty(_settings.MonitorDevice) ? mons.FirstOrDefault(x => x.Name == _settings.MonitorDevice) : null)
                ?? (_settings.MonitorIndex >= 0 && _settings.MonitorIndex < mons.Count ? mons[_settings.MonitorIndex] : null)
                ?? mons.FirstOrDefault(x => x.Primary) ?? mons[0];
        if (_awayMonitors.Contains(m.Left))
            m = mons.Where(x => !_awayMonitors.Contains(x.Left)).OrderByDescending(x => x.Primary).FirstOrDefault() ?? m;
        return m;
    }

    /// <summary>Left edge of the island's pill on screen (physical px), so the switcher can sit right next to it.</summary>
    public int PillLeftPx()
    {
        try { return (int)Math.Round(Pill.PointToScreen(new Point(Ear, 0)).X); } catch { return 0; }
    }

    /// <summary>Left edge (physical px) of the monitor the main island is on.</summary>
    public int IslandMonitorLeft() => IslandMonitor()?.Left ?? int.MinValue;
    private bool _hiddenForFullscreen;
    private IntPtr _lastFg;

    private static int _logWrites = 199;      // the first write checks the size
    private static readonly object LogLock = new();

    public static void DebugLog(string msg)
    {
        try
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, "debug.log");
            // kept small: past 1 MB the log becomes debug.old.log and starts again
            if (++_logWrites % 200 == 0 && new FileInfo(path) is { Exists: true, Length: > 1_000_000 })
                File.Move(path, System.IO.Path.ChangeExtension(path, ".old.log"), true);
            lock (LogLock) File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss}] {msg}\n");
        }
        catch { }
    }
    private DateTime _volUntil;
    private bool _updatingVolume;
    private IntPtr _prevForeground;
    private string _lastLayout;
    private bool? _lastCaps;
    private bool? _lastCharging;
    private bool _lowBatteryWarned;
    private string _rainWarnedFor;
    private byte[] _artShown;
    private ImageBrush _artBrush;
    private Note _currentNote;
    private bool _loadingNote, _deleteArmed;
    private Point _dragStart;
    private ShelfItem _dragItem;
    private ListBox _dragList;
    private bool _draggingOut;

    public IslandWindow()
    {
        InitializeComponent();

        _settings = Store.Load<Settings>("settings.json");
        Loc.Set(_settings.Language);
        Loc.Apply(this);
        foreach (var kv in new Settings().Hotkeys)               // add hotkeys introduced in newer versions
            if (!_settings.Hotkeys.ContainsKey(kv.Key)) _settings.Hotkeys[kv.Key] = kv.Value;
        if (_settings.Version < 3)
        {
            _settings.MusicPill = "TitleTime";   // song name + clock while music plays
            _settings.Version = 3;
            Store.Save("settings.json", _settings);
        }
        if (_settings.Version < 4)
        {
            _settings.HomePlayer = "Compact";    // Island's default, the smallest Home
            _settings.Version = 4;
            Store.Save("settings.json", _settings);
        }
        if (_settings.Version < 6)
        {
            _settings.LiquidEdge = true;
            _settings.Version = Math.Max(_settings.Version, 6);
            Store.Save("settings.json", _settings);
        }
        if (_settings.Version < 7)
        {
            _settings.MicDot = _settings.CamDot = _settings.MicCamDots;
            _settings.HeaderMic = _settings.HeaderCam = _settings.HeaderPrivacy;
            _settings.Version = 7;
            Store.Save("settings.json", _settings);
        }
        if (_settings.Version < 8)
        {
            if (!_settings.Hotkeys.ContainsKey("DrawOnScreen")) _settings.Hotkeys["DrawOnScreen"] = "Ctrl+Alt+D";
            _settings.Version = 8;
            Store.Save("settings.json", _settings);
        }
        if (_settings.Version < 9)
        {
            if (!_settings.Hotkeys.ContainsKey("RecordScreen")) _settings.Hotkeys["RecordScreen"] = "Ctrl+Alt+R";
            _settings.Version = 9;
            Store.Save("settings.json", _settings);
        }
        if (_settings.Version < 10)
        {
            if (!_settings.ControllerInPill) _settings.BatteryInPill = "off";
            _settings.Version = 10;
            Store.Save("settings.json", _settings);
        }
        if (_settings.Version < 5)
        {
            _settings.Version = 5;
            Store.Save("settings.json", _settings);
        }
        _notes = Store.Load<List<Note>>("notes.json");
        _clips = new ObservableCollection<ClipItem>(Store.Load<List<ClipItem>>("clipboard.json"));
        // what came from the phone has its own list now; older versions kept it on the Shelf
        var shelfAll = LoadShelf().ToList();
        _shelf = new ObservableCollection<ShelfItem>(shelfAll.Where(x => !x.FromPhone));
        _phoneFiles = new ObservableCollection<ShelfItem>(shelfAll.Where(x => x.FromPhone).OrderByDescending(x => x.Added));

        ClipList.ItemsSource = _clips;
        _clipView = CollectionViewSource.GetDefaultView(_clips);
        _clipView.SortDescriptions.Add(new SortDescription(nameof(ClipItem.Pinned), ListSortDirection.Descending));
        _clipView.SortDescriptions.Add(new SortDescription(nameof(ClipItem.Copied), ListSortDirection.Descending));
        _clipView.Filter = o =>
        {
            var q = ClipSearch.Text;
            var c = (ClipItem)o;
            return string.IsNullOrWhiteSpace(q) || c.Text.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || c.Preview.Contains(q, StringComparison.OrdinalIgnoreCase) || (c.Source ?? "").Contains(q, StringComparison.OrdinalIgnoreCase);
        };

        ShelfList.ItemsSource = _shelf;
        UpdatePhoneArea();
        LauncherList.ItemsSource = _launcherItems;
        foreach (var l in _settings.LauncherItems.Where(p => File.Exists(p) || Directory.Exists(p)))
            _launcherItems.Add(new ShelfItem { FullPath = l });
        Pill.SizeChanged += (_, _) => { UpdateNotchGeometry(); if (_awayMonitors.Count > 0) _switcher?.Place(); GarlandSizeChanged(); };
        MusicCard.SizeChanged += (_, _) =>
            MusicCard.Clip = new RectangleGeometry(new Rect(MusicCard.RenderSize), 20, 20);
        InitTabs();
        UpdateEmptyStates();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closing += (_, _) => Cleanup();
    }

    // =====================================================================
    //  Startup / window plumbing
    // =====================================================================

    private void OnSourceInitialized(object sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Native.MakeToolWindow(_hwnd, noActivate: true);
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        Native.AddClipboardFormatListener(_hwnd);
        RegisterHotkeys();
    }

    /// <summary>(Re)registers every hotkey from settings. Returns which ones Windows accepted.</summary>
    public void RegisterHotkeys()
    {
        _hotkeyOk.Clear();
        for (int i = 0; i < HotkeyActions.Length; i++)
        {
            Native.UnregisterHotKey(_hwnd, 0x1A00 + i);
            var name = HotkeyActions[i];
            _settings.Hotkeys.TryGetValue(name, out var combo);
            if (Hotkey.TryParse(combo, out uint mods, out uint vk))
                _hotkeyOk[name] = Native.RegisterHotKey(_hwnd, 0x1A00 + i, mods | Native.MOD_NOREPEAT, vk);
        }
    }

    public bool HotkeyWorks(string action) => _hotkeyOk.TryGetValue(action, out var ok) && ok;

    private void RunHotkey(string action)
    {
        switch (action)
        {
            case "ToggleIsland":
                if (_expanded) Collapse(); else { Pill.Visibility = Visibility.Visible; Expand(); }
                break;
            case "CommandBar": _cmd?.Toggle(); break;
            case "Dictate": VoiceHotkey("dictate"); break;
            case "VoiceCommand": VoiceHotkey("command"); break;
            case "WhatSong": StartSongRecognition(); break;
            case "Clipboard": Expand("Clipboard"); break;
            case "PastePlain": PastePlainText(); break;
            case "MicMute":
                bool muted = _audio.ToggleMicMute(_settings.MicDevice);
                if (_expanded) RefreshPrivacyToggles();
                Alert(muted ? "warn" : "ok", muted ? L("Microphone off") : L("Microphone on"), null, 2);
                break;
            case "ClickThrough":
                _settings.ClickThrough = !_settings.ClickThrough;
                SaveSettings();
                ApplySettings();
                Flash("👆", _settings.ClickThrough ? "Click-through on" : "Click-through off", 2);
                break;
            case "ScreenshotArea": RunTool("area"); break;
            case "ScreenshotFull": RunTool("full"); break;
            case "ScreenText": RunTool("ocr"); break;
            case "QrCode": RunTool("qr"); break;
            case "ColorPicker": RunTool("color"); break;
            case "DrawOnScreen": RunTool("draw"); break;
            case "RecordScreen": RunTool("record"); break;
            case "NextPillStyle":
                _settings.MusicPill = _settings.MusicPill switch { "TitleTime" => "Normal", "Normal" => "Title", _ => "TitleTime" };
                SaveSettings();
                UpdateCompact();
                break;
        }
    }

    /// <summary>Desktop and Start menu shortcuts to Isle (made once; delete them and they stay deleted).</summary>
    private void CreateShortcuts()
    {
        if (_settings.ShortcutsMade) return;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            dynamic shell = Activator.CreateInstance(shellType);
            foreach (var dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                                        Environment.GetFolderPath(Environment.SpecialFolder.Programs) })
            {
                var lnkPath = System.IO.Path.Combine(dir, "Isle.lnk");
                dynamic lnk = shell.CreateShortcut(lnkPath);
                lnk.TargetPath = exe;
                lnk.WorkingDirectory = System.IO.Path.GetDirectoryName(exe);
                lnk.IconLocation = exe + ",0";
                lnk.Description = "Isle";
                lnk.Save();
            }
            _settings.ShortcutsMade = true;
            SaveSettings();
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>Isle's actions in the command bar (Alt+Space), like Island's: type "scr", "lock", "colour"…</summary>
    private List<CmdResult> IsleCommands(string q)
    {
        void Later(string tool) => Dispatcher.InvokeAsync(async () => { await Task.Delay(250); RunTool(tool); });
        var all = new List<(string En, string Icon, Action Run)>
        {
            ("Screenshot of an area", "📸", () => Later("area")),
            ("Screenshot of the screen", "🖥", () => Later("full")),
            ("Text from the screen", "🔤", () => Later("ocr")),
            ("QR code from the screen", "▦", () => Later("qr")),
            ("Colour picker", "🎨", () => Later("color")),
            ("Draw on the screen", "✏", () => Later("draw")),
            ("Record the screen", "⏺", () => Later("record")),
            ("Screenshots folder", "📂", OpenScreenshotsFolder),
            ("Clipboard history", "📋", () => Expand("Clipboard")),
            ("Paste without formatting", "📋", PastePlainText),
            ("Hide over full-screen programs: on / off", "⛶", () =>
            {
                _settings.HideOnFullscreen = !_settings.HideOnFullscreen; SaveSettings();
                Alert("info", L("Hide in fullscreen apps"), _settings.HideOnFullscreen ? L("On") : L("Off"), 2);
            }),
            ("Click-through mode: on / off", "👆", () => RunHotkey("ClickThrough")),
            ("Microphone: mute / unmute", "🎙", () => RunHotkey("MicMute")),
            ("Lock the computer", "🔒", SystemControl.Lock),
            ("Sleep", "🌙", SystemControl.Sleep),
            ("Isle settings", "⚙", OpenSettings),
            ("Focus: start / stop", "🍅", () => { if (_focusPhase is "focus" or "break") StopFocus(); else StartFocus(); }),
            ("Calendar", "📅", () => Expand("Calendar")),
            ("Dictation: speak, it's typed", "🎤", () => Dispatcher.InvokeAsync(async () => { await Task.Delay(300); VoiceHotkey("dictate"); })),
            ("Voice command", "🗣", () => Dispatcher.InvokeAsync(async () => { await Task.Delay(300); VoiceHotkey("command"); })),
            ("What's this song?", "🎵", StartSongRecognition),
            ("Check for updates", "⬆", () => _ = CheckUpdatesAsync(true)),
        };
        var res = new List<CmdResult>();
        foreach (var (en, icon, run) in all)
        {
            var title = L(en);
            int sc = Math.Max(LauncherService.Score(title, q), LauncherService.Score(en, q));
            if (sc > 0) res.Add(new CmdResult { Icon = icon, Title = title, Subtitle = "Isle", Score = 2500 + sc, Run = run });
        }
        return res;
    }

    private void OpenScreenshotsFolder()
    {
        var folder = string.IsNullOrWhiteSpace(_settings.ScreenshotFolder)
            ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots", "Isle")
            : _settings.ScreenshotFolder;
        Directory.CreateDirectory(folder);
        LauncherService.Open(folder);
    }

    private async void PastePlainText()
    {
        try
        {
            if (!Clipboard.ContainsText()) return;
            var t = Clipboard.GetText();
            SetClipboard(t, null);
            await Task.Delay(60);
            InputHelper.PasteToForeground();
        }
        catch { }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        PlaceWindow();
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;

        _audio.PreferredDeviceId = _settings.VolumeDevice;
        _audio.Refresh();
        _audio.Changed += () => Dispatcher.InvokeAsync(() =>
        {
            if (!_updatingVolume && _settings.VolumeOsd && !_settings.VolumeControlsPlayer) ShowVolumeOsd();
            UpdateVolumeUi();
        });

        _media.Hidden = () => _settings.HiddenPlayers;
        _media.Changed += () => Dispatcher.InvokeAsync(() => UpdateMedia());
        _media.PlayersChanged += () => Dispatcher.InvokeAsync(() =>
        {
            PlayersCount.Text = PlayersCountC.Text = _media.Players.Count.ToString();
            PlayersBadge.Visibility = _media.Players.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            // redraw the open list only when something in it changed, and never in the middle of dragging a volume
            var sig = string.Join("|", _media.Players.Select(p => p.AppId + p.Title + p.Playing + p.Selected + (p.Cover != null)));
            if (PlayersPanel.Visibility == Visibility.Visible && sig != _playersSig && Mouse.Captured == null) { _playersSig = sig; RenderPlayers(); }
        });
        _ = _media.InitAsync();

        _weather.Changed += () => Dispatcher.InvokeAsync(() => UpdateWeather());
        _ = _weather.RefreshAsync(_settings.City);

        CreateDownloadsWatcher();

        _launcher.CopyText = t => SetClipboard(t, "Copied to clipboard");
        _launcher.Settings = _settings;
        _launcher.BuildIndexInBackground();
        _cmd = new CommandWindow(_launcher);
        _launcher.ExtraCommands = IsleCommands;
        InitFeatures();

        _tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _tick.Tick += (_, _) => OnTick();
        _tick.Start();

        _hover = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _hover.Tick += (_, _) => { _hover.Stop(); if (IsCursorOverPill() && !CaptureOverlay.IsOpen) Expand(); };

        _collapse = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
        _collapse.Tick += (_, _) =>
        {
            _collapse.Stop();
            if (PinBtn.IsChecked == true || IsTyping()) return;
            if (!IsCursorOverPill()) Collapse();
            // the pointer left the island slowly and still sits on its very edge: keep checking instead of giving up,
            // otherwise no "mouse left" comes any more and the panel stays open
            else if (!Pill.IsMouseOver) _collapse.Start();
        };

        _eq = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _eq.Tick += (_, _) => AnimateEqualizer();

        _noteSave = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _noteSave.Tick += (_, _) => { _noteSave.Stop(); SaveNotes(); };

        _fast = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _fast.Tick += (_, _) => OnFastTick();
        _fast.Start();

        ApplySettings();
        UpdateVolumeUi();
        UpdateWeather();
        UpdateMedia();
        UpdateStatusRow();
        UpdateCompact();

        var cmdKey = HotkeyWorks("CommandBar") ? _settings.Hotkeys["CommandBar"] : null;
        Alert("ok", L("Isle is running"), cmdKey != null ? $"{cmdKey} — {L("command bar")}" : null, 2);
        _tray = new TrayIcon(this);
        CreateShortcuts();
        _ = Dispatcher.InvokeAsync(async () => { await Task.Delay(20000); TrimMemory(); });
        ApplySwitcher();
    }

    private void OnDisplayChanged(object sender, EventArgs e) => Dispatcher.InvokeAsync(() => { PlaceWindow(); ApplySwitcher(); ApplyMouseBridge(); });

    /// <summary>Top edge of the chosen monitor, centred (or shifted by the "position" setting).</summary>
    public void PlaceWindow()
    {
        if (_hwnd == IntPtr.Zero) return;
        var m = IslandMonitor();
        if (m == null) return;

        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int winW = (int)Math.Round(ActualWidth * dpi);
        int monW = m.Right - m.Left;
        int free = Math.Max(0, monW - winW);
        int x = m.Left + free / 2 + (int)Math.Round(_settings.Offset / 100.0 * free / 2);
        int y = _settings.BelowTopTaskbar && m.WorkTop > m.Top ? m.WorkTop : m.Top;
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, y, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        _switcher?.Place();
    }

    private void Cleanup()
    {
        try
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            for (int i = 0; i < HotkeyActions.Length; i++) Native.UnregisterHotKey(_hwnd, 0x1A00 + i);
            _audio.Dispose();
            _spectrum.Dispose();
            _tray?.Dispose();
            _switcher?.Close();
            Native.RemoveClipboardFormatListener(_hwnd);
            _downloads?.Dispose();
            SaveNotes();
        }
        catch { }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_CLIPBOARDUPDATE)
        {
            OnClipboardChanged();
        }
        else if (msg == Native.WM_HOTKEY)
        {
            int i = wParam.ToInt32() - 0x1A00;
            if (i >= 0 && i < HotkeyActions.Length) { RunHotkey(HotkeyActions[i]); handled = true; }
        }
        return IntPtr.Zero;
    }

    private bool IsCursorOverPill()
    {
        if (!Native.GetCursorPos(out var p) || !Pill.IsVisible) return false;
        try
        {
            var a = Pill.PointToScreen(new Point(0, 0));
            var b = Pill.PointToScreen(new Point(Pill.ActualWidth, Pill.ActualHeight));
            const int slack = 6;
            return p.X >= a.X - slack && p.X <= b.X + slack && p.Y >= a.Y - slack && p.Y <= b.Y + slack;
        }
        catch { return false; }
    }

    private bool IsTyping() => IsActive && Keyboard.FocusedElement is TextBox;

    /// <summary>The island never steals focus on hover; it only becomes active when you click a text field.</summary>
    private void ActivateForTyping()
    {
        var fg = Native.GetForegroundWindow();
        if (fg != _hwnd) _prevForeground = fg;
        Native.MakeToolWindow(_hwnd, noActivate: false);
        Activate();
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<TextBox>(e.OriginalSource as DependencyObject) != null) ActivateForTyping();
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        Native.MakeToolWindow(_hwnd, noActivate: true);
        if (_expanded && !IsCursorOverPill() && PinBtn.IsChecked != true) Collapse();
    }

    // =====================================================================
    //  Expand / collapse
    // =====================================================================

    /// <summary>The pointer has been on the open island (opened by a shortcut it may never come; then it stays open).</summary>
    private bool _visitedOpen;

    private void Pill_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_expanded) _visitedOpen = true;
        _collapse.Stop();
        if (!_expanded && CurrentAlert == null) _hover.Start();
    }

    private void Pill_MouseLeave(object sender, MouseEventArgs e)
    {
        _hover.Stop();
        if (_expanded) _collapse.Start();
    }

    private void Pill_LeftClick(object sender, MouseButtonEventArgs e)
    {
        if (!_expanded && CurrentAlert is { } al)
        {
            if (al.OpenPath != null && File.Exists(al.OpenPath)) LauncherService.Open(al.OpenPath);
            try { al.OnClick?.Invoke(); } catch { }
            if (!al.Sticky) DismissCard(al);       // reminders and timers are only closed with their ✓
            return;
        }
        if (!_expanded) Expand();
    }

    private void Pill_RightClick(object sender, MouseButtonEventArgs e) => OpenSettings();

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    public void OpenSettings() => OpenSettings(null);

    public void OpenSettings(string section)
    {
        DebugLog("open settings");
        Collapse();
        if (_settingsWin == null || !_settingsWin.IsLoaded)
        {
            _settingsWin = new SettingsWindow(this, section);
            _settingsWin.Show();
        }
        else if (section != null) _settingsWin.Open(section);
        if (_settingsWin.WindowState == WindowState.Minimized) _settingsWin.WindowState = WindowState.Normal;
        _settingsWin.Activate();
        DebugLog($"settings: loaded={_settingsWin.IsLoaded} visible={_settingsWin.IsVisible} state={_settingsWin.WindowState} at {_settingsWin.Left},{_settingsWin.Top} {_settingsWin.ActualWidth}x{_settingsWin.ActualHeight}");
    }

    private void Pill_DragEnter(object sender, DragEventArgs e)
    {
        if (!_draggingOut && e.Data.GetDataPresent(DataFormats.FileDrop)) Expand("Shelf");
    }

    private void Pill_DragLeave(object sender, DragEventArgs e)
    {
        if (_expanded && !_draggingOut) _collapse.Start();
    }

    private void Expand(string tab = null)
    {
        _visitedOpen = Pill.IsMouseOver;
        _collapse?.Stop();
        if (tab != null) SelectTab(tab);
        if (_expanded) return;
        _expanded = true;
        // tall enough for the tallest tab (calendar 470, Control with batteries 446) so nothing gets cut at the bottom
        Height = 540 * Math.Clamp(_settings.Scale, 0.7, 1.6);
        if (TabWeather.IsChecked == true) _wxAnim?.Start();
        Pill.Visibility = Visibility.Visible;

        Compact.Visibility = Visibility.Collapsed;
        Toast.Visibility = Visibility.Collapsed;
        CompactProgress.Visibility = Visibility.Collapsed;
        Expanded.Visibility = Visibility.Visible;
        Expanded.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { BeginTime = TimeSpan.FromMilliseconds(110) });
        AnimateSize(ExpandedW, TabHeight(), 420);

        HeaderClock.Text = HeaderTime();
        UpdateStatusRow();
        UpdateProgress();
        UpdateVolumeUi();
        RefreshPrivacyToggles();
        ApplyOpacity();
    }

    private void Collapse()
    {
        if (!_expanded) return;
        _expanded = false;
        DisarmPower();
        _wxAnim?.Stop();             // the weather particles don't need to run behind a closed island
        PlayersPanel.Visibility = Visibility.Collapsed;
        OutputPanel.Visibility = Visibility.Collapsed;
        MixerPanel.Visibility = Visibility.Collapsed;
        ApplyOpacity();
        Native.MakeToolWindow(_hwnd, noActivate: true);

        Expanded.BeginAnimation(OpacityProperty, null);
        Expanded.Opacity = 0;
        Expanded.Visibility = Visibility.Collapsed;
        Compact.Visibility = Visibility.Visible;

        UpdateCompact(animate: false);
        AnimateSize(_compactW, _compactH, 360);
        ShrinkLater();
    }

    /// <summary>After the close animation, make the (transparent) window small again — much less to redraw.</summary>
    private async void ShrinkLater()
    {
        await Task.Delay(450);
        if (!_expanded) Height = CollapsedWindowH * Math.Clamp(_settings.Scale, 0.7, 1.6);
        TrimMemory();
    }

    private DateTime _lastTrim;
    [System.Runtime.InteropServices.DllImport("psapi.dll")] private static extern bool EmptyWorkingSet(IntPtr process);

    /// <summary>Gives back memory Windows can take anyway (at most every few minutes, only while idle).</summary>
    private void TrimMemory()
    {
        if ((DateTime.Now - _lastTrim).TotalMinutes < 5) return;
        _lastTrim = DateTime.Now;
        try
        {
            GC.Collect(2, GCCollectionMode.Optimized, false);
            EmptyWorkingSet(System.Diagnostics.Process.GetCurrentProcess().Handle);
        }
        catch { }
    }

    private System.Windows.Media.Effects.Effect _restShadow;

    private static readonly Geometry MouseShape = Geometry.Parse("M5,0.6 C7.4,0.6 9.4,2.6 9.4,5 L9.4,10 C9.4,12.4 7.4,14.4 5,14.4 C2.6,14.4 0.6,12.4 0.6,10 L0.6,5 C0.6,2.6 2.6,0.6 5,0.6 Z M5,2.6 L5,5.4");

    /// <summary>The device's battery next to the clock, drawn the way chosen in Settings.</summary>
    private IEnumerable<Inline> BatteryInlines(Isle.Services.DeviceBattery pad, Brush fg)
    {
        var red = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));
        var green = new SolidColorBrush(Color.FromRgb(0x34, 0xC7, 0x59));
        bool low = pad.Percent is <= 15 && !pad.Charging;
        string style = _settings.BatteryPillStyle;
        Brush iconFg = style == "only" ? (pad.Charging ? green : low ? red : pad.Percent is <= 35 ? new SolidColorBrush(Color.FromRgb(0xFF, 0xCC, 0x00)) : fg)
                                       : low ? red : fg;
        Inline Icon()
        {
            if (pad.Kind == "mouse")       // a drawn mouse: the font's one looked like a blob at this size
                return new InlineUIContainer(new System.Windows.Shapes.Path
                {
                    Data = MouseShape, Stroke = iconFg, StrokeThickness = 1.3, Stretch = Stretch.Uniform, Height = 11.5, Width = 8,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Margin = new Thickness(0, 0, 0, -1)
                }) { BaselineAlignment = BaselineAlignment.Center };
            return new Run(pad.Glyph) { FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 12.5, BaselineAlignment = BaselineAlignment.Center, Foreground = iconFg };
        }
        Run Battery()
        {
            int lvl = Math.Clamp((int)Math.Round((pad.Percent ?? 100) / 10.0), 0, 10);
            char g = (char)((pad.Charging ? 0xEBAB : 0xE850) + lvl);
            return new Run(g.ToString()) { FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 13.5, BaselineAlignment = BaselineAlignment.Center,
                                           Foreground = low ? red : pad.Charging ? green : fg };
        }
        string pct = pad.Percent is { } p ? " " + p + "%" : "";
        switch (style)
        {
            case "battery": yield return Battery(); yield return new Run(pct); break;
            case "both": yield return Icon(); yield return new Run(" "); yield return Battery(); break;
            case "only": yield return Icon(); break;
            default: yield return Icon(); yield return new Run(" " + pad.Text); break;
        }
    }

    private void AnimateSize(double w, double h, double ms)
    {
        IEasingFunction ease = _settings.PanelAnimation == "Springy"
            ? new BackEase { Amplitude = 0.22, EasingMode = EasingMode.EaseOut }
            : new QuinticEase { EasingMode = EasingMode.EaseOut };   // smooth, no overshoot (no wobble on open)
        ms *= _settings.PanelAnimation switch { "Fast" => 0.55, "Off" => 0.01, _ => 1.0 };
        var dur = TimeSpan.FromMilliseconds(Math.Max(1, ms));
        // the soft shadow is redrawn on every frame of a size change — with the processor drawing that's most of the
        // cost of opening the island. It sits out the animation and comes back at the end.
        bool big = Math.Abs(h - Pill.ActualHeight) > 60 || Math.Abs(w - Pill.ActualWidth) > 120;
        if (big && NotchShape.Effect != null) { _restShadow = NotchShape.Effect; NotchShape.Effect = null; }
        var wa = new DoubleAnimation(w, dur) { EasingFunction = ease };
        wa.Completed += (_, _) => { if (_restShadow != null && NotchShape.Effect == null) NotchShape.Effect = _restShadow; _restShadow = null; };
        Pill.BeginAnimation(WidthProperty, wa);
        Pill.BeginAnimation(HeightProperty, new DoubleAnimation(h, dur) { EasingFunction = ease });
    }

    /// <summary>Like Island, each tab has its own height.</summary>
    private double TabHeight()
    {
        if (TabClip?.IsChecked == true) return 380;
        if (TabShelf?.IsChecked == true) return 340 + (RecentShotsBox?.Visibility == Visibility.Visible ? 118 : 0);
        if (TabText?.IsChecked == true) return 360;
        if (TabNotes?.IsChecked == true) return 390;
        if (TabWeather?.IsChecked == true) return 420;
        if (TabControl?.IsChecked == true) return 350 + (DevicesRow?.Visibility == Visibility.Visible ? 96 : 0);
        if (TabCalendar?.IsChecked == true) return 470;
        return ExpandedH + (TodayStrip?.Visibility == Visibility.Visible ? 42 : 0);
    }

    private void SelectTab(string name)
    {
        var tab = name switch
        {
            "Clipboard" => TabClip,
            "Shelf" => TabShelf,
            "Notes" => TabNotes,
            "Text" => TabText,
            "Weather" => TabWeather,
            "Control" => TabControl,
            "Calendar" => TabCalendar,
            _ => TabHome
        };
        tab.IsChecked = true;
    }

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (PageHome == null || PageControl == null) return; // still loading XAML
        PageHome.Visibility = sender == TabHome ? Visibility.Visible : Visibility.Collapsed;
        PageClip.Visibility = sender == TabClip ? Visibility.Visible : Visibility.Collapsed;
        PageShelf.Visibility = sender == TabShelf ? Visibility.Visible : Visibility.Collapsed;
        PageNotes.Visibility = sender == TabNotes ? Visibility.Visible : Visibility.Collapsed;
        PageText.Visibility = sender == TabText ? Visibility.Visible : Visibility.Collapsed;
        PageWeather.Visibility = sender == TabWeather ? Visibility.Visible : Visibility.Collapsed;
        PageControl.Visibility = sender == TabControl ? Visibility.Visible : Visibility.Collapsed;
        PageCalendar.Visibility = sender == TabCalendar ? Visibility.Visible : Visibility.Collapsed;
        OnTabShown(sender);
        Expanded.Height = TabHeight() - 24;
        if (_expanded) AnimateSize(ExpandedW, TabHeight(), 300);
    }

    // =====================================================================
    //  The 1-second heartbeat
    // =====================================================================

    private void OnTick()
    {
        _secs++;

        foreach (var t in _timers.ToList())
        {
            t.Notify();
            if (t.Left <= TimeSpan.Zero)
            {
                _timers.Remove(t);
                SystemSounds.Exclamation.Play();
                var done = t;
                var card = new AlertData
                {
                    Kind = "timer", Sticky = true,
                    Title = string.IsNullOrWhiteSpace(done.Label) ? L("Timer") : done.Label,
                    Sub = L("Time is up") + " · " + (done.Total.TotalMinutes >= 1 ? $"{Math.Round(done.Total.TotalMinutes)} {L("min")}" : $"{done.Total.TotalSeconds:0} s")
                };
                card.Actions.Add((L("Again"), null, false, () =>
                {
                    DismissCard(card);
                    _timers.Add(new IsleTimer { Label = done.Label, End = DateTime.Now + done.Total, Total = done.Total });
                    UpdateCompact();
                }));
                card.Actions.Add((null, "\uE73E", true, () => DismissCard(card)));
                ShowCard(card);
            }
        }

        if (_secs % 2 == 0 && (_settings.MicDot || _settings.CamDot) && Interlocked.Exchange(ref _privacyBusy, 1) == 0)
            _ = Task.Run(() => (Privacy.MicUsers(), Privacy.CameraUsers())).ContinueWith(t =>
            {
                Interlocked.Exchange(ref _privacyBusy, 0);
                if (t.IsCompletedSuccessfully) ApplyPrivacy(t.Result.Item1, t.Result.Item2);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        if (_secs % 1800 == 0) _ = _weather.RefreshAsync(_settings.City);
        // another app may have released a shortcut we wanted (e.g. the original Island was closed)
        if (_secs % 10 == 0 && _settings.Hotkeys.Any(kv => !string.IsNullOrEmpty(kv.Value) && !HotkeyWorks(kv.Key)))
            RegisterHotkeys();
        // while a screenshot / recording overlay is up, leave the window order alone: re-stacking every few seconds
        // made the frozen screen redraw (a short freeze each time)
        bool overlay = CaptureOverlay.IsOpen || DrawOverlay.IsOpen;
        if (_secs % 3 == 0 && !_expanded && !overlay && !_hiddenForFullscreen) Native.KeepOnTop(_hwnd);   // not over a game: no re-stacking
        if (_secs % 30 == 0 && _sticky.FirstOrDefault() is { } ring && ring.Rings < 3) { ring.Rings++; SystemSounds.Asterisk.Play(); }
        if (_secs % 3 == 0 && !overlay) _switcher?.KeepOnTop();
        _switcher?.CheckFullscreen(_settings.HideOnFullscreen);
        if (_secs % 5 == 0) Native.HideFromCapture(_hwnd, _settings.HideFromCapture || _recorder != null);
        if (_recorder != null) RecordingTick();
        if (_secs % 2 == 0) _ = _media.PollAsync();
        if (_secs % 2 == 0) { UpdateLiquid(); CheckElsewhere(); }
        if (_secs == 12) DebugLog($"notifications: {NotificationsStatus ?? "off"}");
        if (_secs % 600 == 30 && _phone?.Running == true) DebugLog($"phone: {_phone.NameStatus} url={_phone.Url}");     // every 10 min                     // play/pause noticed by polling, not only by events
        // asks Windows about sound devices: slow at times, so never on the UI thread (it made the screen freeze for a moment)
        if (_secs % 4 == 0 && _spectrum.Running && Interlocked.Exchange(ref _followBusy, 1) == 0)
            _ = Task.Run(() => { try { _spectrum.FollowDefaultDevice(); } finally { Interlocked.Exchange(ref _followBusy, 0); } });
        if (_secs % 900 == 0 && _settings.LiquidEdge && _media.HasMedia && _media.IsPlaying)
            DebugLog($"waves: playing={_media.IsPlaying} running={_spectrum.Running} dev={_spectrum.DeviceName} fmt={_spectrum.Format} start=[{_spectrum.StartInfo}] packets={_spectrum.Packets} meter={_spectrum.UsingMeter} peak={_spectrum.LastPeak:0.000} frames={_spectrum.Frames} restarts={_spectrum.Restarts} energy={_spectrum.Energy:0.00} err={_spectrum.LastError}");

        // watchdog: something (a screen recorder, a remote-control session, Explorer restarting) hid our window
        if (!IsVisible) Show();
        if (_hwnd != IntPtr.Zero && !Native.IsWindowVisible(_hwnd)) Native.ShowWindow(_hwnd, 4 /*SW_SHOWNOACTIVATE*/);

        if (!_settings.MicDot) _micOn = false;
        if (!_settings.CamDot) _camOn = false;
        bool hide = _settings.HideOnFullscreen && !_expanded && !_cmd.IsVisible && !CaptureOverlay.IsOpen
                    && Native.ForegroundIsFullscreen(_hwnd);
        if (hide != _hiddenForFullscreen)
        {
            _hiddenForFullscreen = hide;
            UpdateLiquid();
            ApplyLights();
            if (!hide) Native.KeepOnTop(_hwnd);
            DebugLog(hide ? "hidden: full-screen window " + Native.LastFullscreenWhy : "shown again");
        }
        Pill.Visibility = hide ? Visibility.Hidden : Visibility.Visible;

        UpdateCompact();
        if (_expanded)
        {
            HeaderClock.Text = HeaderTime();
            UpdateStatusRow();
            UpdateProgress();
        }
        LiveEventsTick();
        TabsTick();
        FeaturesTick(_secs);
    }

    // =====================================================================
    //  Compact pill content (what the island shows right now)
    // =====================================================================

    /// <summary>Island-style card: coloured round icon, bold title and a dim second line.</summary>
    /// <param name="kind">ok | error | info | warn</param>
    private void Alert(string kind, string title, string sub, int seconds, string openPath = null) =>
        ShowCard(new AlertData { Kind = kind, Title = L(title), Sub = L(sub), OpenPath = openPath }, seconds);

    private void ShowCard(AlertData a, int seconds = 5)
    {
        if (MutedByFocus(a.Kind)) return;
        if (a.Sticky) { _sticky.Add(a); }
        else
        {
            double k = _settings.CardDuration switch { "Short" => 0.6, "Long" => 1.8, _ => 1.0 };
            a.Until = DateTime.Now.AddSeconds(seconds * k);
            _alert = a;
        }
        _flashUntil = default;
        UpdateCompact();
    }

    private double CardHeight(AlertData a)
    {
        if (a == null) return CompactH;
        if (a.Thumb != null && !a.ThumbIsIcon) return 74;
        if (a.Swatch != null) return a.History?.Count > 0 ? 74 : 64;
        if (a.Thumb != null) return 64;
        if (a.Actions.Count > 0) return 58;
        if (string.IsNullOrEmpty(a.Sub)) return 44;
        return MeasureText(a.Sub) > 300 ? 62 : 52;
    }

    private void RenderCard(AlertData a)
    {
        if (a == null || ReferenceEquals(a, _renderedAlert)) return;
        _renderedAlert = a;
        var (glyph, col) = a.Kind switch
        {
            "error" => ("!", Color.FromRgb(0xFF, 0x45, 0x3A)),
            "warn" => ("!", Color.FromRgb(0xFF, 0x9F, 0x0A)),
            "ok" => ("\uE73E", Color.FromRgb(0x30, 0xD1, 0x58)),
            "remind" => ("\uEA8F", Color.FromRgb(0xFF, 0x9F, 0x0A)),
            "timer" => ("\uE916", Color.FromRgb(0xFF, 0x9F, 0x0A)),
            "download" => ("\uE896", Color.FromRgb(0x0A, 0x84, 0xFF)),
            "calendar" => ("\uE787", Color.FromRgb(0xBF, 0x5A, 0xF2)),
            "focus" => ("\uE823", Color.FromRgb(0xFF, 0x6B, 0x5B)),
            "device" => ("\uE7FC", Color.FromRgb(0x30, 0xD1, 0x58)),
            "update" => ("\uE898", Color.FromRgb(0x0A, 0x84, 0xFF)),
            "notify" => ("\uE8BD", Color.FromRgb(0x0A, 0x84, 0xFF)),
            "call" => ("\uE717", Color.FromRgb(0x30, 0xD1, 0x58)),
            "rec" => ("\uE7C8", Color.FromRgb(0xFF, 0x45, 0x3A)),
            "voice" => ("\uE720", Color.FromRgb(0xBF, 0x5A, 0xF2)),
            "song" => ("\uE8D6", Color.FromRgb(0xFF, 0x37, 0x5F)),
            _ => ("i", Color.FromRgb(0x0A, 0x84, 0xFF))
        };
        bool letter = glyph.Length == 1 && glyph[0] < 0x100;
        ToastGlyph.Text = glyph;
        ToastGlyph.FontFamily = letter ? new FontFamily("Segoe UI") : (FontFamily)FindResource("IconFont");
        ToastGlyph.FontSize = letter ? 14 : 12;
        ToastGlyph.Foreground = new SolidColorBrush(col);
        ToastCircle.Stroke = new SolidColorBrush(col);
        ToastCircle.Fill = new SolidColorBrush(Color.FromArgb(0x33, col.R, col.G, col.B));

        ToastIcon.Visibility = a.Thumb == null && a.Swatch == null ? Visibility.Visible : Visibility.Collapsed;
        ToastThumb.Visibility = a.Thumb != null ? Visibility.Visible : Visibility.Collapsed;
        if (a.Thumb != null)
        {
            ToastThumb.Width = a.ThumbIsIcon ? 40 : 84;
            ToastThumb.Height = a.ThumbIsIcon ? 40 : 50;
            ToastThumb.Background = new ImageBrush(a.Thumb) { Stretch = a.ThumbIsIcon && !a.RoundThumb ? Stretch.Uniform : Stretch.UniformToFill };
            ToastThumb.CornerRadius = new CornerRadius(a.RoundThumb ? 20 : 8);
            ToastThumb.Tag = a.DragPath;
        }
        ToastSwatch.Visibility = a.Swatch != null ? Visibility.Visible : Visibility.Collapsed;
        if (a.Swatch is { } sw) ToastSwatch.Background = new SolidColorBrush(sw);

        ToastTitle.Text = a.Title;
        ToastSub.Text = a.Sub ?? "";
        ToastSub.Visibility = string.IsNullOrEmpty(a.Sub) ? Visibility.Collapsed : Visibility.Visible;

        ToastHistory.Children.Clear();
        ToastHistory.Visibility = a.History?.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var c in a.History ?? new())
        {
            var dot = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 5, 0),
                                   Background = new SolidColorBrush(c), Cursor = Cursors.Hand, ToolTip = $"#{c.R:X2}{c.G:X2}{c.B:X2}" };
            var cc = c;
            dot.MouseLeftButtonUp += (_, e) => { e.Handled = true; SetClipboard($"#{cc.R:X2}{cc.G:X2}{cc.B:X2}", null); };
            ToastHistory.Children.Add(dot);
        }

        ToastActions.Children.Clear();
        foreach (var (label, g, primary, act) in a.Actions)
        {
            var b = new Button { Focusable = false, Cursor = Cursors.Hand, Margin = new Thickness(6, 0, 0, 0) };
            var bg = primary ? (Brush)FindResource("Ink") : (Brush)FindResource("Ink1A");
            var fg = primary ? (Brush)FindResource("InkInv") : (Brush)FindResource("Ink");
            object content = label != null
                ? new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = fg }
                : new TextBlock { Text = g, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 13, Foreground = fg };
            b.Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
                "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Button'>" +
                "<Border x:Name='B' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' Background='{TemplateBinding Background}' CornerRadius='16' MinWidth='32' Height='32' Padding='" + (label != null ? "12,0" : "0") + "'>" +
                "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/></Border>" +
                "<ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter TargetName='B' Property='Opacity' Value='0.8'/></Trigger></ControlTemplate.Triggers>" +
                "</ControlTemplate>");
            b.Background = bg;
            b.Content = content;
            var aa = a;
            b.Click += (_, e) => { e.Handled = true; act?.Invoke(); };
            ToastActions.Children.Add(b);
        }
    }

    // drag the screenshot preview (or the downloaded file) straight into a chat or a folder
    private Point _thumbDown;
    private void ToastThumb_Down(object sender, MouseButtonEventArgs e) { _thumbDown = e.GetPosition(this); e.Handled = true; }
    private void ToastThumb_Move(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || ToastThumb.Tag is not string path || !File.Exists(path)) return;
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _thumbDown.X) < 6 && Math.Abs(p.Y - _thumbDown.Y) < 6) return;
        _draggingOut = true;
        try { DragDrop.DoDragDrop(ToastThumb, new DataObject(DataFormats.FileDrop, new[] { path }), DragDropEffects.Copy); }
        finally { _draggingOut = false; }
    }

    private static void ShowInFolder(string path)
    {
        try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\""); } catch { }
    }

    private void DismissCard(AlertData a)
    {
        if (a == null) return;
        _sticky.Remove(a);
        if (_alert == a) _alert = null;
        UpdateCompact();
    }

    public void ShowAlert(string kind, string title, string sub) => Alert(kind, title, sub, 4);

    private void Flash(string icon, string text, int seconds)
    {
        if (MutedByFocus("flash")) return;
        text = L(text);
        _flashIcon = icon;
        _flashText = text;
        double k = _settings.CardDuration switch { "Short" => 0.6, "Long" => 1.8, _ => 1.0 };
        _flashUntil = DateTime.Now.AddSeconds(seconds * k);
        UpdateCompact();
    }

    // ---------- island shape (notch or capsule) and the liquid edge ----------
    private float[] _liquid;                 // current band heights 0..1, null when the edge is flat
    private readonly SpectrumService _spectrum = new();
    private DispatcherTimer _liquidTimer;

    private bool Capsule => _settings?.IslandShape == "Capsule";

    /// <summary>Notch fused to the top edge (concave "ears") or a floating capsule; the bottom edge may ripple with the music.</summary>
    private void UpdateNotchGeometry()
    {
        double w = Pill.ActualWidth, h = Pill.ActualHeight;
        if (w < 2 * Ear + 4 || h < 4) return;
        double l = Ear, rgt = w - Ear;
        double big = _expanded ? Math.Clamp(_settings.PanelRadius, 10, 44) : 26;
        double r = Capsule ? Math.Min(h / 2, _expanded ? big : h / 2) : Math.Min(h / 2, big);
        r = Math.Min(r, (rgt - l) / 2);

        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            if (Capsule)
            {
                c.BeginFigure(new Point(l + r, 0), true, true);
                c.LineTo(new Point(rgt - r, 0), true, false);
                c.ArcTo(new Point(rgt, r), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
                c.LineTo(new Point(rgt, h - r), true, false);
                c.ArcTo(new Point(rgt - r, h), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
                BottomEdge(c, rgt - r, l + r, h);
                c.ArcTo(new Point(l, h - r), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
                c.LineTo(new Point(l, r), true, false);
                c.ArcTo(new Point(l + r, 0), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
            }
            else
            {
                c.BeginFigure(new Point(0, 0), true, true);
                c.LineTo(new Point(w, 0), false, false);
                c.QuadraticBezierTo(new Point(rgt, 0), new Point(rgt, Ear), false, true);      // right ear
                c.LineTo(new Point(rgt, h - r), false, false);
                c.ArcTo(new Point(rgt - r, h), new Size(r, r), 0, false, SweepDirection.Clockwise, false, true);
                BottomEdge(c, rgt - r, l + r, h);
                c.ArcTo(new Point(l, h - r), new Size(r, r), 0, false, SweepDirection.Clockwise, false, true);
                c.LineTo(new Point(l, Ear), false, false);
                c.QuadraticBezierTo(new Point(l, 0), new Point(0, 0), false, true);             // left ear
            }
        }
        g.Freeze();
        NotchShape.Data = g;

        // keep content inside the body
        double cw = Math.Max(0, w - 2 * Ear);
        double cr = Math.Min(r, cw / 2);
        var clip = new StreamGeometry();
        using (var c = clip.Open())
        {
            if (Capsule)
            {
                c.BeginFigure(new Point(cr, 0), true, true);
                c.LineTo(new Point(cw - cr, 0), false, false);
                c.ArcTo(new Point(cw, cr), new Size(cr, cr), 0, false, SweepDirection.Clockwise, false, false);
            }
            else
            {
                c.BeginFigure(new Point(0, -1), true, true);
                c.LineTo(new Point(cw, -1), false, false);
            }
            c.LineTo(new Point(cw, h - cr), false, false);
            c.ArcTo(new Point(cw - cr, h), new Size(cr, cr), 0, false, SweepDirection.Clockwise, false, false);
            c.LineTo(new Point(cr, h), false, false);
            c.ArcTo(new Point(0, h - cr), new Size(cr, cr), 0, false, SweepDirection.Clockwise, false, false);
            if (Capsule)
            {
                c.LineTo(new Point(0, cr), false, false);
                c.ArcTo(new Point(cr, 0), new Size(cr, cr), 0, false, SweepDirection.Clockwise, false, false);
            }
        }
        clip.Freeze();
        PillContent.Clip = clip;
    }

    // liquid: waves that follow the music, and a bulge that reaches for the cursor (like Island's liquid island)
    private double _pull, _pullTarget, _cursorX, _phase, _energy, _beat;

    /// <summary>Bottom edge from right to left: straight, or a liquid one.</summary>
    private void BottomEdge(StreamGeometryContext c, double xRight, double xLeft, double y)
    {
        var bands = _liquid;
        double width = xRight - xLeft;
        if ((bands == null && _pull < 0.01) || width < 40) { c.LineTo(new Point(xLeft, y), true, true); return; }

        int n = Math.Max(24, (int)(width / 5));
        double waves = Math.Max(4, Math.Round(width / 36));
        double ampMusic = _expanded ? 0 : 10, ampPull = _expanded ? 0 : 11;
        for (int i = n; i >= 0; i--)
        {
            double t = i / (double)n, x = xLeft + width * t;
            double taper = Math.Pow(Math.Sin(Math.PI * t), 0.55);           // meets the rounded corners smoothly
            double level = 0;
            if (bands != null)
            {
                double f = t * (bands.Length - 1);
                int k = (int)f;
                level = k >= bands.Length - 1 ? bands[^1] : bands[k] + (bands[k + 1] - bands[k]) * (f - k);
            }
            // height follows the sound itself: the band's level, scaled by how loud the song is right now,
            // plus a punch on every bass hit (strongest on the left, where the bass is); a slight ripple keeps it liquid
            double shaped = Math.Pow(level, 1.4) * (0.35 + 0.65 * _energy);
            double kick = _beat * Math.Exp(-t * 2.2) * 0.9;
            double ripple = 0.85 + 0.15 * Math.Sin(Math.PI * waves * t + _phase);
            double music = ampMusic * Math.Min(1.25, (shaped + kick) * ripple);
            double pull = ampPull * _pull * Math.Exp(-Math.Pow(x - _cursorX, 2) / (2 * 30 * 30));
            c.LineTo(new Point(x, y + (music + pull) * taper), true, true);
        }
    }

    private int _privacyBusy;
    private void ApplyPrivacy(List<string> mic, List<string> cam)
    {
        _micOn = _settings.MicDot && mic.Count > 0;
        _camOn = _settings.CamDot && cam.Count > 0;
        UpdateMicMeter();
        _micApps = string.Join(", ", mic.Distinct());
        _camApps = string.Join(", ", cam.Distinct());
        var who = $"mic: {string.Join(", ", mic)} | camera: {string.Join(", ", cam)}";
        if (who != _privacyWho)
        {
            _privacyWho = who;
            try { File.AppendAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "privacy.log"), $"[{DateTime.Now:HH:mm:ss}] {who}\n"); } catch { }
        }
    }

    private void EnsureLiquidTimer()
    {
        if (_liquidTimer != null) return;
        _liquidTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _liquidTimer.Tick += (_, _) => LiquidFrame();
        _liquidTimer.Start();
    }

    /// <summary>Starts or stops listening to the music for the liquid edge.</summary>
    private void UpdateLiquid()
    {
        // not while a game / video is full screen: the island is hidden, nobody sees the waves — no listening, no drawing
        bool want = _settings.LiquidEdge && _media.HasMedia && _media.IsPlaying && !_hiddenForFullscreen;
        // starting / stopping the sound capture talks to Windows' audio (can take a moment): off the UI thread
        if (want != _spectrum.Running && Interlocked.Exchange(ref _followBusy, 1) == 0)
            _ = Task.Run(() =>
            {
                try { if (want) _spectrum.Start(); else _spectrum.Stop(); }
                finally { Interlocked.Exchange(ref _followBusy, 0); }
            });
        if (want) { _liquid ??= new float[SpectrumService.Bands]; EnsureLiquidTimer(); }      // the timer eases the edge back to flat, then stops
    }

    /// <summary>Cursor just under the pill → the liquid reaches for it.</summary>
    private void CheckCursorPull()
    {
        if (!_settings.LiquidEdge || _expanded || !Pill.IsVisible || !Native.GetCursorPos(out var p)) { _pullTarget = 0; return; }
        try
        {
            var a = Pill.PointToScreen(new Point(Ear, 0));
            var b = Pill.PointToScreen(new Point(Pill.ActualWidth - Ear, Pill.ActualHeight));
            double reach = 110 * VisualTreeHelper.GetDpi(this).DpiScaleY;
            double dy = p.Y - b.Y;
            bool inX = p.X >= a.X - 20 && p.X <= b.X + 20;
            _pullTarget = inX && dy > -2 && dy < reach ? 1 - Math.Max(0, dy) / reach : 0;
            if (_pullTarget > 0)
            {
                _cursorX = Ear + (p.X - a.X) / Math.Max(1, b.X - a.X) * (Pill.ActualWidth - 2 * Ear);
                EnsureLiquidTimer();
            }
        }
        catch { _pullTarget = 0; }
    }

    private void LiquidFrame()
    {
        CheckCursorPull();
        _pull += (_pullTarget - _pull) * 0.18;
        _phase += 0.09;

        float total = 0;
        if (_liquid != null)
        {
            if (_spectrum.UsingMeter) _spectrum.PollMeter();
            var target = _spectrum.Running ? _spectrum.Read() : new float[SpectrumService.Bands];
            double en = _spectrum.Running ? _spectrum.Energy : 0, bt = _spectrum.Running ? _spectrum.Beat : 0;
            _energy += (en - _energy) * (en > _energy ? 0.45 : 0.12);
            _beat += (bt - _beat) * (bt > _beat ? 0.8 : 0.22);
            for (int i = 0; i < _liquid.Length; i++)
            {
                float k = target[i] > _liquid[i] ? 0.6f : 0.2f;    // rise fast, fall slowly like a liquid
                _liquid[i] += (target[i] - _liquid[i]) * k;
                total += _liquid[i];
            }
            if (!_spectrum.Running && total < 0.02f) _liquid = null;
        }
        if (_liquid == null && _pull < 0.01 && _pullTarget == 0)
        {
            _pull = 0;
            _liquidTimer.Stop();
            _liquidTimer = null;
        }
        // silence (a pause between songs, sound on another device): the edge is flat — don't redraw the same shape 30 times a second
        bool flat = total < 0.01f && _pull < 0.005 && _beat < 0.005;
        if (flat && _wasFlat) return;
        _wasFlat = flat;
        UpdateNotchGeometry();
    }
    private bool _wasFlat;
    private int _followBusy;

    /// <summary>Theme, island colour and shape.</summary>
    private void ApplyTheme()
    {
        var fill = Theme.IslandFill(_settings.IslandTheme, _settings.IslandColor);
        Theme.Install(Resources, fill, _settings.CardContrast);
        NotchShape.Fill = (Brush)Resources["IslandFill"];
        ApplyPanelLook();
        _tinted = false;
        ApplyAlbumTint();
        Pill.Margin = new Thickness(0, Capsule ? 6 : 0, 0, 0);
        UpdateNotchGeometry();
    }

    private void UpdateCompact(bool animate = true)
    {
        string text = "", right = "", icon = "";
        bool iconIsGlyph = false, showRing = false, showEq = false, showBattery = false, toast = false, music = false, shelfBadge = false, lyricInPill = false;
        string weather = "";
        bool wxLeft = false, wxRight = false;
        DeviceBattery pad = null;
        double ring = 0;
        Brush ringBrush = Brushes.White;
        ImageBrush art = null;
        double w;

        var dl = _settings.Downloads ? _downloads?.Current() : null;
        var timer = _timers.OrderBy(t => t.End).FirstOrDefault();
        bool volumeOsd = DateTime.Now < _volUntil;
        bool iconDownload = dl != null && _settings.DownloadStyle == "Icon";
        VolBar.Visibility = Visibility.Collapsed;
        CompactText.Visibility = Visibility.Visible;

        // download speed
        if (dl != null)
        {
            var now = DateTime.Now;
            if (_dlLastAt != default && dl.Value.Bytes >= _dlLastBytes && (now - _dlLastAt).TotalSeconds >= 0.8)
            {
                double inst = (dl.Value.Bytes - _dlLastBytes) / (now - _dlLastAt).TotalSeconds;
                _dlSpeed = _dlSpeed <= 0 ? inst : _dlSpeed * 0.6 + inst * 0.4;
                _dlLastBytes = dl.Value.Bytes; _dlLastAt = now;
            }
            else if (_dlLastAt == default || dl.Value.Bytes < _dlLastBytes) { _dlLastBytes = dl.Value.Bytes; _dlLastAt = now; }
        }
        else { _dlLastAt = default; _dlSpeed = 0; }

        if (volumeOsd)
        {
            float v; bool mute;
            if (_settings.VolumeControlsPlayer && _media.HasMedia)
            {
                var key = AudioService.AppKey(_media.AppId);
                v = _audio.AppVolume(key) ?? 0; mute = _audio.AppMuted(key);
            }
            else { v = _audio.Volume; mute = _audio.Muted; }
            icon = mute ? "\uE74F" : v < 0.01 ? "\uE992" : v < 0.34 ? "\uE993" : v < 0.67 ? "\uE994" : "\uE995";
            iconIsGlyph = true;
            CompactText.Visibility = Visibility.Collapsed;
            VolBar.Visibility = Visibility.Visible;
            VolBarScale.ScaleX = mute ? 0 : v;
            right = $"{Math.Round(v * 100)}";
            w = 240;
        }
        else if (CurrentAlert is { } al)
        {
            toast = true;
            double tw = Math.Max(MeasureText(al.Title), Math.Min(MeasureText(al.Sub ?? "") * 0.92, 300));
            double lead = al.Thumb != null ? (al.ThumbIsIcon ? 50 : 92) : al.Swatch != null ? 52 : 34;
            double acts = al.Actions.Sum(x => x.Label != null ? MeasureText(x.Label) + 30 : 40);
            w = Math.Clamp(44 + lead + tw + acts, 250, 540);
        }
        else if (DateTime.Now < _flashUntil)
        {
            icon = _flashIcon; text = _flashText;
            w = Math.Clamp(80 + MeasureText(text), 220, 440);
        }
        else if (dl != null && !iconDownload)
        {
            showRing = true;
            bool known = dl.Value.Total > 0;
            ring = known ? Math.Clamp(dl.Value.Bytes / (double)dl.Value.Total, 0.02, 1) : 0.3;   // real progress, or a spinner
            ringBrush = new SolidColorBrush(dl.Value.Source == "Steam" ? Color.FromRgb(0x66, 0xC0, 0xF4) : Color.FromRgb(0x0A, 0x84, 0xFF));
            text = dl.Value.Name;
            right = (known ? $"{Math.Floor(100.0 * dl.Value.Bytes / dl.Value.Total)}%" : FormatBytes(dl.Value.Bytes))
                    + (_dlSpeed > 0 ? $" · {FormatBytes((long)_dlSpeed)}/s" : "")
                    + (dl.Value.Count > 1 ? $" · {dl.Value.Count}" : "");
            w = Math.Clamp(110 + MeasureText(text) + MeasureText(right), 300, 460);
        }
        else if (_focusPhase is "focus" or "break")
        {
            showRing = true; ring = FocusFraction;
            ringBrush = new SolidColorBrush(_focusPhase == "break" ? Color.FromRgb(0x30, 0xD1, 0x58) : Color.FromRgb(0xFF, 0x6B, 0x5B));
            text = FocusLeft(); right = L(_focusPhase == "break" ? "Break" : "Focus");
            w = 240;
        }
        else if (timer != null)
        {
            showRing = true; ring = timer.Fraction;
            ringBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A));
            text = timer.LeftText; right = timer.Label;
            w = 240;
        }
        else if (_settings.MediaPlayer && _media.HasMedia && _media.IsPlaying)
        {
            art = ArtBrush(_media.Art);
            if (art == null) { icon = "\uE8D6"; iconIsGlyph = true; }
            if (_settings.MusicPill == "Title")
            {
                text = _media.Title;
                w = Math.Clamp(110 + MeasureText(text), 260, 400);
            }
            else if (_settings.MusicPill is "TitleTime" or "Lyrics")
            {
                // like Island: cover · Song · Artist ………… weather  time, thin progress line underneath
                music = true;
                text = _media.Title;
                right = _settings.PillSongTime && _media.Duration > TimeSpan.Zero ? _media.Position.ToString(@"h\:mm\:ss") : ClockText();
                if (DateText() is { Length: > 0 } dt) right = dt + " · " + right;          // the date stays while music plays
                if (_settings.MusicPill == "Lyrics" && CurrentLyric() is { Length: > 0 } line) { text = line; lyricInPill = true; }
                if (_settings.TempInPill && _weather.Temp != null)
                    weather = WeatherService.FormatTemp(_weather.Temp.Value, _settings.UseFahrenheit);
                double titleW = Math.Min(MeasureText(text) + (string.IsNullOrEmpty(_media.Artist) ? 0 : MeasureText(" · " + _media.Artist) * 0.9), 250);
                w = Math.Clamp(120 + titleW + MeasureText(right) + (weather.Length > 0 ? MeasureText(weather) + 14 : 0), 330, 500);
            }
            else
            {
                text = ClockText();
                var dt = DateText();
                if (dt.Length > 0) text = dt + " · " + text;
                if (_settings.TempInPill && _weather.Temp != null)
                { right = WeatherService.FormatTemp(_weather.Temp.Value, _settings.UseFahrenheit); wxRight = true; }
                w = 270 + (_settings.ShowSeconds ? 20 : 0) + (dt.Length > 0 ? MeasureText(dt + " · ") : 0);
            }
            showEq = true;
        }
        else
        {
            wxLeft = _settings.TempInPill && _weather.Temp != null;
            text = _settings.ShowClock ? ClockText() : "";
            var dateText = DateText();
            if (dateText.Length > 0) text = text.Length > 0 ? dateText + " · " + text : dateText;
            var b = _settings.ShowBattery ? Battery.Read() : null;
            if (b != null)
            {
                showBattery = true;
                BatteryFill.Width = Math.Max(1.5, 14 * b.Value.Percent / 100.0);
                BatteryFill.Background = b.Value.Charging ? new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58))
                    : b.Value.Percent <= _settings.LowBattery ? new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A)) : Brushes.White;
                BatteryText.Text = $"{b.Value.Percent}%";
            }
            if (_settings.TempInPill && _weather.Temp != null) right = WeatherService.FormatTemp(_weather.Temp.Value, _settings.UseFahrenheit);
            if (_settings.LayoutInPill && !string.IsNullOrEmpty(_lastLayout)) right = (right + "  " + _lastLayout).Trim();
            if (iconDownload)
            {
                // small ring next to the clock instead of a full download pill
                showRing = true; ring = 0.3; icon = "";
                ringBrush = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF));
            }
            w = (showBattery ? 250 : 210) + (_settings.ShowSeconds ? 20 : 0) + (dateText.Length > 0 ? MeasureText(dateText + " · ") : 0);
            shelfBadge = _settings.ShelfModule && _shelf.Count > 0;
            if (shelfBadge) w += 44;
            if (CalendarHint() is { } hint && !iconDownload)
            {
                // a meeting soon: "Standup · 12 min" instead of the clock
                text = hint.Text; icon = "\uE787"; iconIsGlyph = true; wxLeft = false; shelfBadge = false;
                w = Math.Clamp(120 + MeasureText(text) + MeasureText(right) + (showBattery ? 40 : 0), 280, 460);
            }
            pad = PillController();
            if (pad != null) w += 58;
        }

        if (_micOn || _camOn) w += 18;

        // left slot
        CompactArtBox.Background = art;
        CompactArtBox.Visibility = art != null ? Visibility.Visible : Visibility.Collapsed;
        CompactIcon.Text = icon;
        CompactIcon.FontFamily = (FontFamily)FindResource(iconIsGlyph ? "IconFont" : "EmojiFont");
        CompactIcon.Visibility = string.IsNullOrEmpty(icon) || art != null || showRing ? Visibility.Collapsed : Visibility.Visible;
        CompactWx.Source = wxLeft || wxRight || weather.Length > 0 ? WeatherIcons.Get(_weather.Symbol) : null;
        CompactWx.Visibility = wxLeft && art == null && !showRing && string.IsNullOrEmpty(icon) ? Visibility.Visible : Visibility.Collapsed;
        RingHost.Visibility = showRing ? Visibility.Visible : Visibility.Collapsed;
        if (showRing)
        {
            RingArc.Stroke = ringBrush;
            RingArc.Data = ArcGeometry(9, 9, 8, ring);   // centred in the 18 px box, on the track
            if (dl != null && timer == null && dl.Value.Total == 0)
            {
                // spin the arc for downloads
                var rt = RingArc.RenderTransform as RotateTransform ?? new RotateTransform(0, 9, 9);
                rt.Angle = (rt.Angle + 45) % 360;
                RingArc.RenderTransform = rt;
            }
            else RingArc.RenderTransform = null;
        }

        // text: song + dim artist in music mode, plain otherwise
        if (music)
        {
            CompactText.Inlines.Clear();
            CompactText.Inlines.Add(new Run(text) { FontWeight = FontWeights.SemiBold });
            if (!string.IsNullOrEmpty(_media.Artist) && !lyricInPill)
                CompactText.Inlines.Add(new Run(" · " + _media.Artist) { FontWeight = FontWeights.Normal, Foreground = (Brush)FindResource("Ink80") });
            CompactText.HorizontalAlignment = HorizontalAlignment.Left;
            CompactRight.Inlines.Clear();
            if (weather.Length > 0)
            {
                CompactRight.Inlines.Add(WxInline());
                CompactRight.Inlines.Add(new Run(" " + weather + "   ") { Foreground = (Brush)FindResource("InkD9") });
            }
            CompactRight.Inlines.Add(new Run(right) { FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Ink") });
        }
        else if (shelfBadge)
        {
            // files waiting on the shelf: a small badge before the clock, like Island
            CompactText.Inlines.Clear();
            var badge = new Border { Background = (Brush)FindResource("Ink26"), CornerRadius = new CornerRadius(7), Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(0, 0, 8, 0) };
            badge.Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new TextBlock { Text = "\uE7B8", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) },
                    new TextBlock { Text = _shelf.Count.ToString(), FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }
                }
            };
            CompactText.Inlines.Add(new InlineUIContainer(badge) { BaselineAlignment = BaselineAlignment.Center });
            CompactText.Inlines.Add(new Run(text));
            CompactText.HorizontalAlignment = HorizontalAlignment.Center;
            CompactRight.Text = right;
        }
        else
        {
            CompactText.Text = text;
            CompactText.HorizontalAlignment = HorizontalAlignment.Center;
            CompactRight.Text = right;
            if (wxRight) { CompactRight.Inlines.InsertBefore(CompactRight.Inlines.FirstInline, WxInline()); CompactRight.Inlines.InsertAfter(CompactRight.Inlines.FirstInline, new Run(" ")); }
        }
        if (!music && pad != null)
        {
            CompactRight.Inlines.Add(new Run("   "));
            foreach (var inl in BatteryInlines(pad, CompactRight.Foreground)) CompactRight.Inlines.Add(inl);
        }
        CompactProgress.Visibility = music && _media.Duration > TimeSpan.Zero ? Visibility.Visible : Visibility.Collapsed;
        if (music && _media.Duration > TimeSpan.Zero)
        {
            CompactProgressScale.ScaleX = Math.Clamp(_media.Position.TotalSeconds / _media.Duration.TotalSeconds, 0, 1);
            CompactProgressFill.Background = new SolidColorBrush(art != null ? _accent : Colors.White);
        }

        // alert card
        Toast.Visibility = toast && !_expanded ? Visibility.Visible : Visibility.Collapsed;
        if (!toast) _renderedAlert = null;
        if (_expanded) CompactProgress.Visibility = Visibility.Collapsed;
        Compact.Visibility = !_expanded && !toast ? Visibility.Visible : Visibility.Collapsed;
        if (toast) RenderCard(CurrentAlert);
        double h = toast ? CardHeight(CurrentAlert) : music ? 34 : CompactH;
        BatteryBox.Visibility = showBattery ? Visibility.Visible : Visibility.Collapsed;

        // music that plays on the phone / a speaker: a device icon instead of dancing bars
        bool elsewhere = showEq && PlayingElsewhere;
        if (elsewhere) showEq = false;
        ElsewhereGlyph.Visibility = elsewhere ? Visibility.Visible : Visibility.Collapsed;
        Equalizer.Visibility = showEq ? Visibility.Visible : Visibility.Collapsed;
        bool eqOn = showEq && !_expanded && Pill.Visibility == Visibility.Visible;
        if (eqOn && !_eq.IsEnabled) _eq.Start();
        if (!eqOn && _eq.IsEnabled) _eq.Stop();

        MicDot.Visibility = _micOn ? Visibility.Visible : Visibility.Collapsed;
        CamDot.Visibility = _camOn ? Visibility.Visible : Visibility.Collapsed;

        w = Math.Round(w + 2 * Ear);
        if (!_expanded && Math.Abs(h - _compactH) > 0.5)
        {
            _compactH = h;
            Pill.BeginAnimation(HeightProperty, new DoubleAnimation(h, TimeSpan.FromMilliseconds(320))
            { EasingFunction = new BackEase { Amplitude = 0.25, EasingMode = EasingMode.EaseOut } });
        }
        else _compactH = h;
        if (!_expanded && animate && Math.Abs(w - _compactW) > 0.5)
        {
            _compactW = w;
            Pill.BeginAnimation(WidthProperty, new DoubleAnimation(w, TimeSpan.FromMilliseconds(340))
            { EasingFunction = new BackEase { Amplitude = 0.25, EasingMode = EasingMode.EaseOut } });
        }
        else _compactW = w;
        ApplyAlbumTint();
    }

    /// <summary>The weather picture, sized to sit in a line of pill text.</summary>
    private Inline WxInline() => new InlineUIContainer(new Image
    {
        Source = WeatherIcons.Get(_weather.Symbol), Width = 15, Height = 15,
        Margin = new Thickness(0, 0, 0, -2)
    }) { BaselineAlignment = BaselineAlignment.Center };

    private static Geometry ArcGeometry(double cx, double cy, double r, double fraction)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        if (fraction >= 0.999) return new EllipseGeometry(new Point(cx, cy), r, r);
        if (fraction <= 0.001) return Geometry.Empty;
        double a = fraction * 2 * Math.PI;
        var start = new Point(cx, cy - r);
        var end = new Point(cx + r * Math.Sin(a), cy - r * Math.Cos(a));
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(start, false, false);
            c.ArcTo(end, new Size(r, r), 0, fraction > 0.5, SweepDirection.Clockwise, true, false);
        }
        g.Freeze();
        return g;
    }

    private void AnimateEqualizer()
    {
        if (!_media.IsPlaying)
        {
            foreach (Rectangle bar in Equalizer.Children)
                bar.BeginAnimation(HeightProperty, new DoubleAnimation(3, TimeSpan.FromMilliseconds(200)));
            return;
        }
        var brush = new SolidColorBrush(_accent);
        brush.Freeze();
        foreach (Rectangle bar in Equalizer.Children)
        {
            bar.Fill = brush;
            bar.BeginAnimation(HeightProperty, new DoubleAnimation(3 + _rnd.NextDouble() * 13, TimeSpan.FromMilliseconds(170)));
        }
    }

    private double MeasureText(string s)
    {
        var ft = new FormattedText(s ?? "", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(CompactText.FontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
            14.5, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        return ft.WidthIncludingTrailingWhitespace;
    }

    private static string FormatBytes(long b)
    {
        if (b >= 1L << 30) return $"{b / (double)(1L << 30):0.0} GB";
        if (b >= 1L << 20) return $"{b / (double)(1L << 20):0.0} MB";
        if (b >= 1L << 10) return $"{b / 1024.0:0} KB";
        return $"{b} B";
    }

    private ImageBrush ArtBrush(byte[] bytes)
    {
        if (ReferenceEquals(bytes, _artShown)) return _artBrush;
        _artShown = bytes;
        _artBrush = null;
        if (bytes != null && bytes.Length > 0)
        {
            try
            {
                var bi = new BitmapImage();
                using (var ms = new MemoryStream(bytes))
                {
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.StreamSource = ms;
                    bi.EndInit();
                }
                bi.Freeze();
                _artBrush = new ImageBrush(bi) { Stretch = Stretch.UniformToFill };
                _artBrush.Freeze();
                _accent = AccentFrom(bytes);
            }
            catch { _artBrush = null; }
        }
        return _artBrush;
    }

    private readonly Dictionary<int, (byte[] For, Brush B)> _soft = new();

    /// <summary>A "blurred" cover: decoded at a few pixels wide and stretched smoothly — the look of a blur without its cost.</summary>
    private Brush SoftArt(byte[] bytes, int radius)
    {
        if (bytes == null) return null;
        if (_soft.TryGetValue(radius, out var c) && ReferenceEquals(c.For, bytes)) return c.B;
        Brush b = null;
        try
        {
            // decode small, blur ONCE into a still picture (a live blur was redrawn on every frame of the opening),
            // then that picture is simply stretched — smooth, unlike the blocky stretched mini-cover before
            var bi = new BitmapImage();
            using (var ms = new MemoryStream(bytes))
            {
                bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.DecodePixelWidth = 96; bi.StreamSource = ms; bi.EndInit();
            }
            bi.Freeze();
            const int S = 96;
            var img = new Image { Source = bi, Stretch = Stretch.UniformToFill, Width = S + radius * 4, Height = S + radius * 4,
                                  Effect = new System.Windows.Media.Effects.BlurEffect { Radius = radius, KernelType = System.Windows.Media.Effects.KernelType.Gaussian } };
            var host = new Canvas { Width = S, Height = S, ClipToBounds = true };
            Canvas.SetLeft(img, -radius * 2); Canvas.SetTop(img, -radius * 2);      // edges outside: no see-through rim
            host.Children.Add(img);
            host.Measure(new Size(S, S)); host.Arrange(new Rect(0, 0, S, S)); host.UpdateLayout();
            var rtb = new RenderTargetBitmap(S, S, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(host);
            rtb.Freeze();
            var ib = new ImageBrush(rtb) { Stretch = Stretch.UniformToFill };
            ib.Freeze();
            b = ib;
        }
        catch { }
        _soft[radius] = (bytes, b);
        return b;
    }

    /// <summary>Most vivid average colour of the album art (for the equalizer and glow).</summary>
    private static Color AccentFrom(byte[] bytes)
    {
        var fallback = Color.FromRgb(0xFF, 0x37, 0x5F);
        try
        {
            var bi = new BitmapImage();
            using (var ms = new MemoryStream(bytes))
            {
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.DecodePixelWidth = 24;
                bi.StreamSource = ms;
                bi.EndInit();
            }
            var src = new FormatConvertedBitmap(bi, PixelFormats.Bgra32, null, 0);
            int w = src.PixelWidth, h = src.PixelHeight, stride = w * 4;
            var px = new byte[h * stride];
            src.CopyPixels(px, stride, 0);

            double r = 0, g = 0, b = 0, wsum = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                double B = px[i], G = px[i + 1], R = px[i + 2];
                double max = Math.Max(R, Math.Max(G, B)), min = Math.Min(R, Math.Min(G, B));
                double sat = max <= 0 ? 0 : (max - min) / max;
                double weight = sat * sat * (max / 255.0) + 0.0001;
                r += R * weight; g += G * weight; b += B * weight; wsum += weight;
            }
            if (wsum <= 0.01) return fallback;
            r /= wsum; g /= wsum; b /= wsum;
            // brighten so it reads on black
            double m = Math.Max(r, Math.Max(g, b));
            if (m < 1) return fallback;
            double k = Math.Max(1, 230 / m);
            return Color.FromRgb((byte)Math.Min(255, r * k), (byte)Math.Min(255, g * k), (byte)Math.Min(255, b * k));
        }
        catch { return fallback; }
    }

    private static string Clock(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    private void UpdateProgress()
    {
        var dur = _media.Duration;
        bool has = _media.HasMedia && dur > TimeSpan.Zero;
        ProgressRow.Visibility = ProgressRowC.Visibility = has ? Visibility.Visible : Visibility.Hidden;
        TimePos.Visibility = TimeDur.Visibility = has ? Visibility.Visible : Visibility.Hidden;
        if (!has) return;
        if (_seeking) return;
        if (_lyrics != null) ShowLyrics();
        var pos = _media.Position;
        ProgressScale.ScaleX = ProgressScaleC.ScaleX = Math.Clamp(pos.TotalSeconds / dur.TotalSeconds, 0, 1);
        TimePos.Text = TimePosC.Text = Clock(pos);
        TimeDur.Text = TimeDurC.Text = "-" + Clock(dur - pos < TimeSpan.Zero ? TimeSpan.Zero : dur - pos);
    }

    // =====================================================================
    //  Home page: music, weather, status
    // =====================================================================

    private void UpdateMedia()
    {
        UpdateSourceLabel();
        PlayersCount.Text = PlayersCountC.Text = _media.Players.Count.ToString();
        PlayersBadge.Visibility = _media.Players.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        string title = _media.HasMedia ? _media.Title : L("Nothing playing");
        string artist = _media.HasMedia ? _media.Artist ?? "" : L("Spotify, YouTube, any player");
        MusicTitleC.Text = title;
        MusicArtistC.Text = artist;
        MusicTitle.Inlines.Clear();
        MusicTitle.Inlines.Add(new Run(title));
        if (artist.Length > 0) MusicTitle.Inlines.Add(new Run(" · " + artist) { FontWeight = FontWeights.Normal, Foreground = new SolidColorBrush(Color.FromArgb(0xB3, 255, 255, 255)) });
        PlayBtn.Content = PlayBtnC.Content = _media.IsPlaying ? "\uE769" : "\uE768";

        var brush = ArtBrush(_media.Art);
        var empty = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2E));
        ArtBox.Background = brush ?? (Brush)empty;
        ArtBoxC.Background = brush ?? (Brush)empty;
        ArtPlaceholder.Visibility = ArtPlaceholderC.Visibility = brush == null ? Visibility.Visible : Visibility.Collapsed;
        ApplyPlayerStyle(brush != null);
        ProgressFill.Background = ProgressFillC.Background = new SolidColorBrush(brush == null ? Colors.White : _accent);
        UpdateProgress();
        UpdateVolumeUi();
        UpdateCompact();
        UpdateLiquid();
        LoadLyrics();
    }

    /// <summary>Home player look: Mirror (cover centred, soft reflections), Fill (cover colours everywhere), Compact (plain card).</summary>
    private void ApplyPlayerStyle(bool hasArt)
    {
        string mode = _settings.HomePlayer;
        MirrorLayout.Visibility = mode == "Mirror" ? Visibility.Visible : Visibility.Collapsed;
        CompactLayout.Visibility = mode == "Mirror" ? Visibility.Collapsed : Visibility.Visible;
        MusicGlow.Visibility = hasArt && mode != "Compact" ? Visibility.Visible : Visibility.Collapsed;
        MusicGlow.Opacity = mode == "Fill" ? 1 : 0.35;
        // the blurred covers are made only for the style that shows them (each is a small blur, once per song)
        MusicGlow.Fill = hasArt && mode != "Compact" ? SoftArt(_media.Art, 14) : null;
        MirrorLeft.Fill = MirrorRight.Fill = hasArt && mode == "Mirror" ? SoftArt(_media.Art, 16) : null;
        MusicShade.Fill = new SolidColorBrush(mode == "Fill" && hasArt ? Color.FromArgb(0x70, 0, 0, 0) : Colors.Transparent);
        if (_settings.Lyrics && _lyrics == null && _media.HasMedia) { _lyricsKey = null; LoadLyrics(); }
        ShowLyrics();
    }

    // ---------- lyrics ----------
    private LyricsService _lyricsSvc;
    private List<LyricLine> _lyrics;
    private string _lyricsKey;
    private int _lyricIndex = -2;

    private async void LoadLyrics()
    {
        var key = _media.HasMedia ? $"{_media.Artist}|{_media.Title}" : null;
        if (key == _lyricsKey) return;
        _lyricsKey = key;
        _lyrics = null; _lyricIndex = -2;
        ShowLyrics();
        if (key == null || !_settings.Lyrics) return;
        _lyricsSvc ??= new LyricsService(Store.Dir);
        var found = await _lyricsSvc.GetAsync(_media.Artist, _media.Title, _media.Album, _media.Duration);
        if (_lyricsKey != key) return;          // the song changed while we were asking
        _lyrics = found?.Where(l => l.Text.Length > 0 || l.At >= TimeSpan.Zero).ToList();
        ShowLyrics();
    }

    public string CurrentLyric()
    {
        int i = LyricsService.IndexAt(_lyrics, _media.Position);
        return i >= 0 ? _lyrics[i].Text : null;
    }

    /// <summary>Lyrics column on Home: two lines before, the current one bright, two after.</summary>
    private object _lyricsBuilt;

    /// <summary>
    /// Lyrics like Apple Music: every line is laid out once, the line being sung is bright and sits a third of the way down,
    /// the list glides up as the song goes on, and the edges fade out instead of cutting words in half.
    /// </summary>
    private void ShowLyrics()
    {
        bool on = _settings.Lyrics && _lyrics?.Count > 0 && _settings.HomePlayer != "Mirror";
        LyricsPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        LyricsColumn.Width = on ? new GridLength(0.85, GridUnitType.Star) : new GridLength(0);
        if (!on) return;

        bool synced = _lyrics[0].At >= TimeSpan.Zero;
        if (!ReferenceEquals(_lyricsBuilt, _lyrics))
        {
            _lyricsBuilt = _lyrics;
            _lyricIndex = -2;
            LyricsLines.Children.Clear();
            LyricsLines.RenderTransform = new TranslateTransform();
            var dim = new SolidColorBrush(Color.FromArgb(0x66, 255, 255, 255));
            dim.Freeze();
            if (synced && _lyrics[0].At > TimeSpan.FromSeconds(2))
                LyricsLines.Children.Add(LyricLine("♪", dim));        // intro, before the first words
            foreach (var l in _lyrics)
                LyricsLines.Children.Add(LyricLine(string.IsNullOrWhiteSpace(l.Text) ? "♪" : l.Text, dim));
        }

        int cur = synced ? LyricsService.IndexAt(_lyrics, _media.Position) : -1;
        if (cur == _lyricIndex) return;
        _lyricIndex = cur;
        if (!synced) return;

        int offset = LyricsLines.Children.Count > _lyrics.Count ? 1 : 0;      // the intro "♪"
        int row = cur < 0 ? 0 : cur + offset;
        for (int i = 0; i < LyricsLines.Children.Count; i++)
        {
            var tb = (TextBlock)LyricsLines.Children[i];
            bool now = i == row;
            tb.Foreground = now ? Brushes.White : new SolidColorBrush(Color.FromArgb((byte)(Math.Abs(i - row) == 1 ? 0x80 : 0x4D), 255, 255, 255));
            tb.FontWeight = now ? FontWeights.SemiBold : FontWeights.Normal;
        }
        // glide so the current line sits about a third of the way down
        Dispatcher.InvokeAsync(() =>
        {
            if (row >= LyricsLines.Children.Count || LyricsLines.RenderTransform is not TranslateTransform tt) return;
            var line = (FrameworkElement)LyricsLines.Children[row];
            double y = line.TranslatePoint(new Point(0, 0), LyricsLines).Y;
            double anchor = Math.Max(10, LyricsPanel.ActualHeight * 0.32);
            tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(anchor - y, TimeSpan.FromMilliseconds(380))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }, DispatcherPriority.Loaded);
    }

    private static TextBlock LyricLine(string text, Brush brush) => new()
    {
        Text = text, FontSize = 12.5, Foreground = brush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 7), LineHeight = 16
    };

    private void Play_Click(object sender, RoutedEventArgs e) => _media.PlayPause();
    private void Next_Click(object sender, RoutedEventArgs e) => _media.Next();
    private void Prev_Click(object sender, RoutedEventArgs e) => _media.Previous();

    private void UpdateWeather() => UpdateCompact();

    /// <summary>Privacy details now live in the tooltips of the mic/camera dots.</summary>
    private void UpdateStatusRow()
    {
        MicDot.ToolTip = _micOn ? "Microphone in use: " + _micApps : null;
        CamDot.ToolTip = _camOn ? "Camera in use: " + _camApps : null;
    }

    // =====================================================================
    //  Timers
    // =====================================================================

    public static TimeSpan? ParseDuration(string s)
    {
        s = (s ?? "").Trim().ToLowerInvariant().Replace(" ", "");
        if (s.Length == 0) return null;

        if (s.Contains(':'))
        {
            var p = s.Split(':');
            if (p.Length == 2 && int.TryParse(p[0], out int m) && int.TryParse(p[1], out int sec))
                return new TimeSpan(0, m, sec);
            if (p.Length == 3 && int.TryParse(p[0], out int h) && int.TryParse(p[1], out m) && int.TryParse(p[2], out sec))
                return new TimeSpan(h, m, sec);
            return null;
        }

        var rx = Regex.Match(s, @"^(?:(\d+)h)?(?:(\d+)m(?:in)?)?(?:(\d+)s(?:ec)?)?$");
        if (rx.Success && (rx.Groups[1].Success || rx.Groups[2].Success || rx.Groups[3].Success))
        {
            int h = rx.Groups[1].Success ? int.Parse(rx.Groups[1].Value) : 0;
            int m = rx.Groups[2].Success ? int.Parse(rx.Groups[2].Value) : 0;
            int sec = rx.Groups[3].Success ? int.Parse(rx.Groups[3].Value) : 0;
            return new TimeSpan(h, m, sec);
        }

        if (double.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double mins))
            return TimeSpan.FromMinutes(mins);
        return null;
    }

    // =====================================================================
    //  Clipboard history
    // =====================================================================

    private async void OnClipboardChanged()
    {
        string text = null;
        for (int i = 0; i < 6; i++)
        {
            try
            {
                // Password managers mark secrets with this format: never record them.
                if (Clipboard.ContainsData("ExcludeClipboardContentFromMonitorProcessing")) return;
                var owner = InputHelper.ClipboardOwnerProcess();
                if (owner.Length > 0 && _settings.ClipboardIgnoreApps
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Any(a => string.Equals(a, owner, StringComparison.OrdinalIgnoreCase))) return;
                if (!Clipboard.ContainsText())
                {
                    if (Clipboard.ContainsImage()) { await OnClipboardImage(owner); }
                    return;
                }
                text = Clipboard.GetText();
                break;
            }
            catch { await Task.Delay(50); } // clipboard busy, retry
        }
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200_000) return;

        bool fromUs = text == _selfCopy;
        _selfCopy = null;

        var existing = _clips.FirstOrDefault(c => c.Text == text);
        bool pinned = existing?.Pinned ?? false;
        if (existing != null) _clips.Remove(existing);
        var src = InputHelper.ClipboardOwnerProcess();
        if (src.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) src = src[..^4];
        if (fromUs) src = "Isle";
        _clips.Add(new ClipItem { Text = text, Copied = DateTime.Now, Pinned = pinned, Source = src.ToLowerInvariant() == "isle" ? "Isle" : src.ToLowerInvariant() });
        OnClipboardText(text);

        TrimClips();

        SaveClips();
        UpdateEmptyStates();
        if (!fromUs) Flash("📋", "Copied", 2);
    }

    private DateTime _selfImageUntil;

    /// <summary>A picture was copied (Lightshot, Snipping Tool, a browser…): keep it in the history and show a card.</summary>
    private async Task OnClipboardImage(string owner)
    {
        BitmapSource bmp = null;
        for (int i = 0; i < 4 && bmp == null; i++)
        {
            try
            {
                if (Clipboard.ContainsData("PNG") && Clipboard.GetData("PNG") is MemoryStream ms)
                {
                    ms.Position = 0;
                    var dec = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    bmp = dec.Frames[0];
                }
                else bmp = Clipboard.GetImage();
            }
            catch { await Task.Delay(60); }
        }
        if (bmp == null || (long)bmp.PixelWidth * bmp.PixelHeight > 40_000_000) return;
        if (bmp.Format != PixelFormats.Bgr32 && bmp.Format != PixelFormats.Pbgra32 && bmp.Format != PixelFormats.Bgra32)
            bmp = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
        if (bmp.Format == PixelFormats.Bgra32 && Clipboard.ContainsData("PNG") == false)
            bmp = new FormatConvertedBitmap(bmp, PixelFormats.Bgr32, null, 0);   // DIBs often carry an empty alpha channel
        bmp.Freeze();

        bool fromUs = DateTime.Now < _selfImageUntil;
        var src = owner ?? "";
        if (src.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) src = src[..^4];
        if (fromUs) src = "Isle";

        // save as PNG off the UI thread
        var dir = System.IO.Path.Combine(Store.Dir, "clips");
        var (path, hash) = await Task.Run(() =>
        {
            Directory.CreateDirectory(dir);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var mem = new MemoryStream();
            enc.Save(mem);
            var bytes = mem.ToArray();
            var h = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes));
            var p = System.IO.Path.Combine(dir, h[..16] + ".png");
            if (!File.Exists(p)) File.WriteAllBytes(p, bytes);
            return (p, h);
        });

        var existing = _clips.FirstOrDefault(c => c.Hash == hash);
        bool pinned = existing?.Pinned ?? false;
        if (existing != null) _clips.Remove(existing);
        _clips.Add(new ClipItem { ImagePath = path, ImgW = bmp.PixelWidth, ImgH = bmp.PixelHeight, Hash = hash, Copied = DateTime.Now, Pinned = pinned, Source = src });
        TrimClips();
        SaveClips();
        UpdateEmptyStates();

        // a screenshot app (Lightshot, ShareX…) put it there: the screenshot's little island, like Isle's own
        if (!fromUs && _settings.PeekWindowsShots && IsScreenshotTool(owner)
            && PeekShot(path, bmp, L("Screenshot"), $"{bmp.PixelWidth}×{bmp.PixelHeight} · {src}")) return;
        if (!fromUs)
        {
            var card = new AlertData
            {
                Kind = "ok", Title = L("Image copied"), Sub = $"{bmp.PixelWidth}×{bmp.PixelHeight}" + (owner?.Length > 0 ? " · " + owner : ""),
                Thumb = bmp, DragPath = path, OpenPath = path
            };
            ShowCard(card, 4);
        }
    }

    /// <summary>Keeps the history at its size limit and deletes pictures nobody points to any more.</summary>
    private void TrimClips()
    {
        var unpinned = _clips.Where(c => !c.Pinned).OrderBy(c => c.Copied).ToList();
        for (int i = 0; i < unpinned.Count - _settings.ClipboardLimit; i++) RemoveClip(unpinned[i]);
    }

    private void RemoveClip(ClipItem c)
    {
        _clips.Remove(c);
        if (c.IsImage && !_clips.Any(x => x.ImagePath == c.ImagePath))
            try { File.Delete(c.ImagePath); } catch { }
    }

    private void SetClipboard(string text, string message)
    {
        if (string.IsNullOrEmpty(text)) return;
        _selfCopy = text;
        for (int i = 0; i < 5; i++)
        {
            try { Clipboard.SetText(text); break; }
            catch { Thread.Sleep(40); }
        }
        if (message != null) Flash("📋", message, 2);
    }

    private void SaveClips() => Store.Save("clipboard.json", _clips.ToList());

    private void ClipSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ClipSearchHint != null) ClipSearchHint.Visibility = ClipSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _clipView?.Refresh();
    }

    private void ClipList_Click(object sender, MouseButtonEventArgs e)
    {
        var src = e.OriginalSource as DependencyObject;
        if (FindAncestor<Button>(src) != null) return;
        if (FindAncestor<ListBoxItem>(src)?.DataContext is ClipItem item)
        {
            bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            if (_settings.ClickPastes && !shift) PasteItem(item);
            else if (item.IsImage) { CopyClipImage(item); Alert("ok", L("Image copied"), L("Paste it anywhere"), 2); }
            else SetClipboard(item.Text, "Copied — paste it anywhere");
        }
    }

    private void CopyClipImage(ClipItem item)
    {
        try
        {
            var bi = new BitmapImage();
            bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.UriSource = new Uri(item.ImagePath); bi.EndInit(); bi.Freeze();
            _selfImageUntil = DateTime.Now.AddSeconds(2);
            CopyImage(bi);
        }
        catch (Exception ex) { Alert("error", L("Couldn't copy the image"), ex.Message, 3); }
    }

    private async void PasteItem(ClipItem item)
    {
        if (item.IsImage) CopyClipImage(item); else SetClipboard(item.Text, null);
        if (IsActive && _prevForeground != IntPtr.Zero) Native.SetForegroundWindow(_prevForeground);
        Collapse();
        await Task.Delay(80);
        InputHelper.PasteToForeground();
    }

    private void ClipPin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ClipItem c })
        {
            c.Pinned = !c.Pinned;
            _clipView.Refresh();
            SaveClips();
        }
    }

    private void ClipDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ClipItem c }) RemoveClip(c);
        SaveClips();
        UpdateEmptyStates();
    }

    private void ClipClear_Click(object sender, RoutedEventArgs e)
    {
        foreach (var c in _clips.Where(c => !c.Pinned).ToList()) RemoveClip(c);
        SaveClips();
        UpdateEmptyStates();
    }

    // =====================================================================
    //  File shelf
    // =====================================================================

    private void Shelf_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = !_draggingOut && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Shelf_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_draggingOut || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            foreach (var p in paths)
                if (!_shelf.Any(s => string.Equals(s.FullPath, p, StringComparison.OrdinalIgnoreCase)))
                    _shelf.Add(new ShelfItem { FullPath = p });
            SaveShelf();
            Expand("Shelf");
            Flash("📥", paths.Length == 1 ? L("Added to shelf") : string.Format(L("{0} items added to shelf"), paths.Length), 2);
        }
    }

    private void Shelf_MouseDown(object sender, MouseButtonEventArgs e)
    {
        var src = e.OriginalSource as DependencyObject;
        _dragItem = FindAncestor<Button>(src) == null ? FindAncestor<ListBoxItem>(src)?.DataContext as ShelfItem : null;
        _dragList = sender as ListBox ?? ShelfList;
        _dragStart = e.GetPosition(_dragList);
    }

    private void Shelf_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragItem == null || e.LeftButton != MouseButtonState.Pressed) return;
        var list = _dragList ?? ShelfList;
        var pos = e.GetPosition(list);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        var items = list.SelectedItems.Cast<ShelfItem>().ToList();
        if (!items.Contains(_dragItem)) items = new List<ShelfItem> { _dragItem };
        var paths = items.Select(i => i.FullPath).Where(p => File.Exists(p) || Directory.Exists(p)).ToArray();
        _dragItem = null;
        if (paths.Length == 0) return;

        _draggingOut = true;
        try
        {
            var data = new DataObject(DataFormats.FileDrop, paths);
            var result = DragDrop.DoDragDrop(list, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
            if (result == DragDropEffects.Move)
            {
                foreach (var i in items) _shelf.Remove(i);
                SaveShelf();
            }
        }
        finally { _draggingOut = false; }
    }

    private void Shelf_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is ShelfItem item)
            LauncherService.Open(item.FullPath);
    }

    private void ShelfRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ShelfItem s }) _shelf.Remove(s);
        SaveShelf();
    }

    private void ShelfClear_Click(object sender, RoutedEventArgs e)
    {
        _shelf.Clear();
        SaveShelf();
    }

    private void SaveShelf()
    {
        Store.Save("shelf.json", _shelf.Concat(_phoneFiles ?? new()).Select(s => new ShelfEntry { Path = s.FullPath, Added = s.Added, FromPhone = s.FromPhone }).ToList());
        UpdateEmptyStates();
    }

    private static IEnumerable<ShelfItem> LoadShelf()
    {
        var list = new List<ShelfItem>();
        try
        {
            var p = System.IO.Path.Combine(Store.Dir, "shelf.json");
            if (!File.Exists(p)) return list;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(p));
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                ShelfItem it = e.ValueKind == System.Text.Json.JsonValueKind.String
                    ? new ShelfItem { FullPath = e.GetString() }
                    : new ShelfItem
                    {
                        FullPath = e.GetProperty("Path").GetString(),
                        Added = e.TryGetProperty("Added", out var a) ? a.GetDateTime() : DateTime.Now,
                        FromPhone = e.TryGetProperty("FromPhone", out var f) && f.GetBoolean()
                    };
                if (it.FullPath != null && (File.Exists(it.FullPath) || Directory.Exists(it.FullPath))) list.Add(it);
            }
        }
        catch { }
        return list;
    }

    // =====================================================================
    //  Settings (edited in SettingsWindow, applied live)
    // =====================================================================

    public Settings Settings => _settings;
    public AudioService Audio => _audio;
    public MediaService Media => _media;
    public WeatherService Weather => _weather;

    public void SaveSettings() => Store.Save("settings.json", _settings);

    private static string L(string s) => Loc.T(s);

    /// <summary>Language changed in Settings: translate everything that is on screen now.</summary>
    public void Relocalize()
    {
        Loc.Apply(this);
        _tray?.Relocalize();
        UpdateMedia();
        HeaderClock.Text = HeaderTime();
        UpdateCompact();
        // texts built in code follow the new language too
        TextToolsList.ItemsSource = TextTools.All.Select(t => Tuple.Create(t.Key, L(t.Title))).ToList();
        UpdateTextStats();
        UpdateWeatherTab();
        RefreshControl();
        RefreshFocusTile();
        RenderCalendar();
    }

    /// <summary>Applies every setting to the running island.</summary>
    public void ApplySettings()
    {
        Dispatcher.InvokeAsync(ApplyLights, System.Windows.Threading.DispatcherPriority.Background);
        // size
        double sc = Math.Clamp(_settings.Scale, 0.7, 1.6);
        Pill.LayoutTransform = Math.Abs(sc - 1) < 0.001 ? Transform.Identity : new ScaleTransform(sc, sc);
        Width = Math.Max(760, ExpandedW + 80) * sc;
        Height = (_expanded ? 480 : CollapsedWindowH) * sc;

        // timing
        _hover.Interval = TimeSpan.FromMilliseconds(Math.Clamp(_settings.OpenDelayMs, 0, 2000) + 1);
        _collapse.Interval = TimeSpan.FromMilliseconds(Math.Clamp(_settings.CloseDelayMs, 50, 3000));

        // modules
        TabClip.Visibility = _settings.TabClipboard ? Visibility.Visible : Visibility.Collapsed;
        TabShelf.Visibility = _settings.TabShelf ? Visibility.Visible : Visibility.Collapsed;
        TabNotes.Visibility = _settings.TabNotes ? Visibility.Visible : Visibility.Collapsed;
        TabText.Visibility = _settings.TabText ? Visibility.Visible : Visibility.Collapsed;
        TabWeather.Visibility = _settings.TabWeather ? Visibility.Visible : Visibility.Collapsed;
        TabControl.Visibility = _settings.TabControl ? Visibility.Visible : Visibility.Collapsed;
        TabCalendar.Visibility = _settings.TabCalendar ? Visibility.Visible : Visibility.Collapsed;
        PlayerColumn.Visibility = _settings.MediaPlayer ? Visibility.Visible : Visibility.Collapsed;
        ApplyPlayerStyle(_media.Art != null);
        LauncherRow.Visibility = _settings.Launcher ? Visibility.Visible : Visibility.Collapsed;
        PageShelf.AllowDrop = _settings.ShelfModule;
        Pill.AllowDrop = _settings.ShelfModule;

        // sound
        if (_audio.PreferredDeviceId != _settings.VolumeDevice)
        {
            _audio.PreferredDeviceId = _settings.VolumeDevice;
            _audio.Refresh();
        }
        _updatingVolume = true;
        VolTargetPlayer.IsChecked = _settings.VolumeControlsPlayer;
        VolTargetSystem.IsChecked = !_settings.VolumeControlsPlayer;
        _updatingVolume = false;

        _media.Pick();
        var aff = Native.HideFromCapture(_hwnd, _settings.HideFromCapture);
        DebugLog($"capture: hide={_settings.HideFromCapture} affinity=0x{aff:X}");
        ApplyTheme();
        UpdateLiquid();
        ApplyNotifications();
        ApplyMouseBridge();
        ApplyShotWatcher();
        ApplySwitcher();
        ApplyOpacity();
        PlaceWindow();
        Dispatcher.InvokeAsync(PlaceWindowAfterLayout, DispatcherPriority.Loaded);
        UpdateWeather();
        UpdateVolumeUi();
        UpdateCompact();
    }

    private void PlaceWindowAfterLayout() => PlaceWindow();

    private void ApplyOpacity()
    {
        bool clickThrough = _settings.ClickThrough && !_expanded;
        Native.SetClickThrough(_hwnd, clickThrough);
        _passing = clickThrough;
        Pill.Opacity = _expanded
            ? 1 - Math.Clamp(_settings.ExpandedTransparency, 0, 0.6)
            : clickThrough ? 1 - Math.Clamp(_settings.ClickThroughTransparency, 0, 0.9)
                           : 1 - Math.Clamp(_settings.CollapsedTransparency, 0, 0.9);
    }

    public void ReloadWeather() => _ = _weather.RefreshAsync(_settings.City);
    public void RebuildFileIndex() => _launcher.BuildIndexInBackground();

    public void CreateDownloadsWatcher()
    {
        _downloads?.Dispose();
        var extra = (_settings.ExtraDownloadFolders ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _downloads = new DownloadsService(string.IsNullOrWhiteSpace(_settings.DownloadsFolder) ? null : _settings.DownloadsFolder, extra, _settings.SteamDownloads)
        {
            Ignore = name => _settings.IgnoreFiles
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(mask => WildcardMatch(name, mask))
        };
        _downloads.Completed += p => Dispatcher.InvokeAsync(() =>
        {
            if (!_settings.Downloads) return;
            long size = 0; try { size = new FileInfo(p).Length; } catch { }
            var card = new AlertData
            {
                Kind = "download", Title = L("Downloaded"), Sub = System.IO.Path.GetFileName(p) + (size > 0 ? " · " + FormatBytes(size) : ""),
                Thumb = ShellIcons.GetLarge(p, 64), ThumbIsIcon = true, OpenPath = p, DragPath = p
            };
            card.Actions.Add((null, "\uE838", false, () => { ShowInFolder(p); DismissCard(card); }));
            ShowCard(card, 6);
        });
        _downloads.ActiveChanged += () => Dispatcher.InvokeAsync(() => UpdateCompact());
        _downloads.SteamFinished += game => Dispatcher.InvokeAsync(() =>
        {
            if (_settings.Downloads) Alert("ok", game, L("Steam: ready to play"), 6);
        });
    }

    private static bool WildcardMatch(string name, string mask)
    {
        var rx = "^" + Regex.Escape(mask).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return Regex.IsMatch(name, rx, RegexOptions.IgnoreCase);
    }

    public void OpenDataFolder()
    {
        Directory.CreateDirectory(Store.Dir);
        LauncherService.Open(Store.Dir);
    }

    public void Quit()
    {
        Cleanup();
        Application.Current.Shutdown();
    }

    // ---------- clock ----------
    private bool Use12h => _settings.TimeFormat == "12" ||
        (_settings.TimeFormat == "Auto" && CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains('h'));

    private string ClockText()
    {
        var fmt = Use12h ? (_settings.ShowSeconds ? "h:mm:ss tt" : "h:mm tt") : (_settings.ShowSeconds ? "HH:mm:ss" : "HH:mm");
        return DateTime.Now.ToString(fmt, CultureInfo.CurrentCulture);
    }

    /// <summary>The day and/or date shown before the clock in the quiet pill, as chosen in Settings.</summary>
    private string DateText()
    {
        var now = DateTime.Now;
        var c = Loc.Culture;
        string day = c.TextInfo.ToTitleCase(now.ToString("ddd", c).TrimEnd('.'));
        string date = now.ToString("d MMM", c).TrimEnd('.');
        return _settings.PillDate switch
        {
            "day" => day,
            "date" => date,
            "both" => day + " " + date,
            "full" => c.TextInfo.ToTitleCase(now.ToString("dddd", c)) + " " + date,
            _ => ""
        };
    }

    private string HeaderTime() =>
        DateTime.Now.ToString("ddd d MMM · ", Loc.Culture) + DateTime.Now.ToString(Use12h ? "h:mm tt" : "HH:mm", Loc.Culture);

    // =====================================================================
    //  Live events (caps lock, keyboard layout, battery, rain)
    // =====================================================================

    private void OnFastTick()
    {
        // safety net: open, the pointer far away, nothing pending to close it → close it
        if (Pill.IsMouseOver) _visitedOpen = true;
        if (_expanded && _visitedOpen && !_collapse.IsEnabled && PinBtn.IsChecked != true && !IsTyping() && !Pill.IsMouseOver && !IsCursorOverPill()
            && Mouse.LeftButton != MouseButtonState.Pressed)
            _collapse.Start();

        if (_settings.LiquidEdge && !_expanded && _liquidTimer == null) CheckCursorPull();
        if (_settings.MusicPill == "Lyrics" && _lyrics != null && !_expanded && _media.IsPlaying) UpdateCompact();
        if (_expanded && _lyrics != null && LyricsPanel.IsVisible) ShowLyrics();
        // The taskbar is also "always on top": when you click it, it jumps over the island
        // (worst with a top taskbar and a pinned island). Put the island back above it.
        var fg = Native.GetForegroundWindow();
        if (!CaptureOverlay.IsOpen && !_hiddenForFullscreen && (Native.ForegroundIsTaskbar() || (fg != _lastFg && fg != _hwnd)))
            Native.KeepOnTop(_hwnd);
        _lastFg = fg;

        if (_settings.CapsLock)
        {
            bool caps = InputHelper.CapsLockOn;
            if (_lastCaps != null && caps != _lastCaps) Flash("⇪", caps ? "Caps Lock on" : "Caps Lock off", 2);
            _lastCaps = caps;
        }
        if (_settings.LayoutChange || _settings.LayoutInPill)
        {
            var lay = InputHelper.ForegroundLayout();
            if (lay.Length > 0)
            {
                if (_lastLayout != null && lay != _lastLayout && _settings.LayoutChange) Flash("⌨", lay, 1);
                _lastLayout = lay;
            }
        }
    }

    private void LiveEventsTick()
    {
        var b = Battery.Read();
        if (b != null && _settings.BatteryCards != "Never")
        {
            if (_settings.BatteryCards == "Always" && _lastCharging != null && b.Value.Charging != _lastCharging)
                Flash(b.Value.Charging ? "⚡" : "🔋", L(b.Value.Charging ? "Charging" : "On battery") + " · " + b.Value.Percent + "%", 3);
            if (!b.Value.Charging && b.Value.Percent <= _settings.LowBattery && !_lowBatteryWarned)
            {
                _lowBatteryWarned = true;
                Flash("🪫", string.Format(L("Battery low · {0}%"), b.Value.Percent), 6);
            }
            if (b.Value.Charging || b.Value.Percent > _settings.LowBattery + 3) _lowBatteryWarned = false;
            _lastCharging = b.Value.Charging;
        }

        if (_settings.RainWarning && !string.IsNullOrEmpty(_weather.PrecipSoon))
        {
            var key = _weather.PrecipSoon + _weather.PrecipAt.ToString("yyyyMMddHH");
            if (key != _rainWarnedFor)
            {
                _rainWarnedFor = key;
                Flash(_weather.PrecipSoon == "Snow" ? "❄" : "☔",
                      string.Format(L("{0} expected around {1}"), L(_weather.PrecipSoon), _weather.PrecipAt.ToString(Use12h ? "h tt" : "HH:mm")), 8);
            }
        }
    }

    // =====================================================================
    //  Volume
    // =====================================================================

    private string PlayerKey => AudioService.AppKey(_media.AppId);

    private void UpdateVolumeUi()
    {
        _updatingVolume = true;
        try
        {
            float v; bool mute;
            if (_settings.VolumeControlsPlayer)
            {
                v = _audio.AppVolume(PlayerKey) ?? 0;
                mute = _audio.AppMuted(PlayerKey);
            }
            else { v = _audio.Volume; mute = _audio.Muted; }
            if (!VolumeSlider.IsMouseCaptureWithin) VolumeSlider.Value = Math.Round(v * 100);   // never fight a drag
            VolumeText.Text = Math.Round(v * 100).ToString(CultureInfo.InvariantCulture);
            MuteBtn.Content = mute ? "" : v < 0.01 ? "" : v < 0.34 ? "" : v < 0.67 ? "" : "";
            OutputName.Text = ShortDeviceName(_audio.DeviceName);
        }
        finally { _updatingVolume = false; }
    }

    private static string ShortDeviceName(string n)
    {
        if (string.IsNullOrEmpty(n)) return "Output";
        int i = n.IndexOf(" (", StringComparison.Ordinal);
        return i > 0 ? n[..i] : n;
    }

    private void ShowVolumeOsd()
    {
        if (!_settings.VolumeOsd || _expanded) return;
        _volUntil = DateTime.Now.AddSeconds(1.6);
        UpdateCompact();
    }

    private void SetVolume(float v)
    {
        _updatingVolume = true;
        if (_settings.VolumeControlsPlayer) _audio.SetAppVolume(PlayerKey, v);
        else { _audio.Volume = v; if (v > 0 && _audio.Muted) _audio.Muted = false; }
        _updatingVolume = false;
        UpdateVolumeUi();
        ShowVolumeOsd();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingVolume || _settings == null || !IsLoaded) return;
        // light path while dragging: set the volume, update the number, nothing else
        _updatingVolume = true;
        float v = (float)(e.NewValue / 100.0);
        if (_settings.VolumeControlsPlayer) _audio.SetAppVolume(PlayerKey, v);
        else { _audio.Volume = v; if (v > 0 && _audio.Muted) _audio.Muted = false; }
        _updatingVolume = false;
        VolumeText.Text = Math.Round(e.NewValue).ToString(CultureInfo.InvariantCulture);
    }

    // ---------- seek: click or drag on the song's progress bar ----------
    private bool _seeking;

    private void Seek_Down(object sender, MouseButtonEventArgs e)
    {
        if (!_media.HasMedia || _media.Duration <= TimeSpan.Zero) return;
        _seeking = true;
        ((UIElement)sender).CaptureMouse();
        SeekPreview(sender, e);
        e.Handled = true;
    }

    private void Seek_Move(object sender, MouseEventArgs e)
    {
        if (_seeking) SeekPreview(sender, e);
    }

    private void Seek_Up(object sender, MouseButtonEventArgs e)
    {
        if (!_seeking) return;
        _seeking = false;
        ((UIElement)sender).ReleaseMouseCapture();
        _media.Seek(TimeSpan.FromSeconds(SeekFraction(sender, e) * _media.Duration.TotalSeconds));
        e.Handled = true;
    }

    private static double SeekFraction(object sender, MouseEventArgs e)
    {
        var el = (FrameworkElement)sender;
        return Math.Clamp(e.GetPosition(el).X / Math.Max(1, el.ActualWidth), 0, 1);
    }

    private void SeekPreview(object sender, MouseEventArgs e)
    {
        double f = SeekFraction(sender, e);
        ProgressScale.ScaleX = ProgressScaleC.ScaleX = f;
        var at = TimeSpan.FromSeconds(f * _media.Duration.TotalSeconds);
        TimePos.Text = TimePosC.Text = Clock(at);
        TimeDur.Text = TimeDurC.Text = "-" + Clock(_media.Duration - at);
    }

    private void Pill_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        // the player list handles its own wheel (scrolling, or a player's own volume)
        if (PlayersPanel.IsVisible && PlayersPanel.IsMouseOver) return;
        // over any other slider (an app in the mixer, brightness…): that slider moves, not the main volume
        if (FindAncestor<Slider>(e.OriginalSource as DependencyObject) is { } other && other != VolumeSlider)
        {
            other.Value = Math.Clamp(other.Value + (e.Delta > 0 ? 1 : -1) * (other.Maximum - other.Minimum) / 25, other.Minimum, other.Maximum);
            e.Handled = true;
            return;
        }
        // don't hijack scrolling inside lists
        if (_expanded && FindAncestor<ScrollViewer>(e.OriginalSource as DependencyObject) != null &&
            FindAncestor<Slider>(e.OriginalSource as DependencyObject) == null) return;
        float cur = _settings.VolumeControlsPlayer ? (_audio.AppVolume(PlayerKey) ?? 0) : _audio.Volume;
        SetVolume(cur + (e.Delta > 0 ? 0.02f : -0.02f));
        e.Handled = true;
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        _updatingVolume = true;
        if (_settings.VolumeControlsPlayer) _audio.SetAppMuted(PlayerKey, !_audio.AppMuted(PlayerKey));
        else _audio.Muted = !_audio.Muted;
        _updatingVolume = false;
        UpdateVolumeUi();
    }

    private void VolTarget_Checked(object sender, RoutedEventArgs e)
    {
        if (_updatingVolume || _settings == null || !IsLoaded) return;
        _settings.VolumeControlsPlayer = VolTargetPlayer.IsChecked == true;
        SaveSettings();
        UpdateVolumeUi();
    }

    private void OutputBtn_Click(object sender, RoutedEventArgs e)
    {
        if (OutputPanel.Visibility == Visibility.Visible) { OutputPanel.Visibility = Visibility.Collapsed; return; }
        PlayersPanel.Visibility = Visibility.Collapsed;
        MixerPanel.Visibility = Visibility.Collapsed;
        var current = _audio.DeviceId;
        OutputList.ItemsSource = _audio.Outputs()
            .Select(d => new AudioDevice(d.Id, (d.Id == current ? "✓  " : "     ") + d.Name)).ToList();
        OutputPanel.Visibility = Visibility.Visible;
    }

    private void OutputPick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            if (string.IsNullOrEmpty(_settings.VolumeDevice)) _audio.SetDefaultOutput(id);
            else { _settings.VolumeDevice = id; SaveSettings(); _audio.PreferredDeviceId = id; _audio.Refresh(); }
            Flash("🔊", ShortDeviceName(_audio.DeviceName), 2);
        }
        OutputPanel.Visibility = Visibility.Collapsed;
        UpdateVolumeUi();
    }

    // =====================================================================
    //  Player switcher
    // =====================================================================

    private string _playersSig;

    /// <summary>Fills each player's volume from the Windows mixer and shows the list.</summary>
    private void RenderPlayers()
    {
        foreach (var p in _media.Players)
        {
            var key = AudioService.AppKey(p.AppId);
            var v = _audio?.AppVolume(key);
            p.HasVolume = v != null;
            p.SetVolumeSilently(Math.Round((v ?? 0) * 100));
            p.VolumeChanged = pl => _audio?.SetAppVolume(AudioService.AppKey(pl.AppId), (float)(pl.Volume / 100));
        }
        PlayersList.ItemsSource = null;
        PlayersList.ItemsSource = _media.Players;
    }

    /// <summary>
    /// The wheel over the player list: over a player's slider it changes that player's volume, anywhere else it scrolls
    /// the list — never the main volume, which the wheel controls elsewhere on the island.
    /// </summary>
    private void PlayersPanel_Wheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        for (var d = e.OriginalSource as DependencyObject; d != null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is Slider sl) { sl.Value = Math.Clamp(sl.Value + (e.Delta > 0 ? 4 : -4), 0, 100); return; }
            if (d == PlayersScroll) break;
        }
        PlayersScroll.ScrollToVerticalOffset(PlayersScroll.VerticalOffset - e.Delta / 3.0);
    }

    // dragging a player's volume must not also select that player
    private void PlayerVolume_Handled(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void PlayersBadge_Click(object sender, RoutedEventArgs e)
    {
        OutputPanel.Visibility = Visibility.Collapsed;
        RenderPlayers();
        PlayersPanel.Visibility = PlayersPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        // fresh covers and titles (the list updates itself when they arrive)
        if (PlayersPanel.Visibility == Visibility.Visible) _ = _media.RefreshAsync();
    }

    private void PlayersClose_Click(object sender, RoutedEventArgs e) => PlayersPanel.Visibility = Visibility.Collapsed;

    private void PlayersAuto_Click(object sender, RoutedEventArgs e)
    {
        _media.Select(null);
        PlayersPanel.Visibility = Visibility.Collapsed;
    }

    private void PlayerRow_Click(object sender, MouseButtonEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d != null && d != sender; d = VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d))
            if (d is Button or System.Windows.Controls.Primitives.RangeBase) return;   // the hide button and the volume slider handle themselves
        if (sender is FrameworkElement { Tag: string id }) _media.Select(id);
        PlayersPanel.Visibility = Visibility.Collapsed;
    }

    private void PlayerPick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id }) _media.Select(id);
        PlayersPanel.Visibility = Visibility.Collapsed;
    }

    private void PlayerHide_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            var name = MediaService.FriendlyName(id);
            if (!_settings.HiddenPlayers.Contains(name)) _settings.HiddenPlayers.Add(name);
            SaveSettings();
            if (_media.PinnedAppId == id) _media.PinnedAppId = null;
            _media.Pick();
            Flash("🙈", name + " hidden · Settings → General to undo", 3);
        }
    }

    // =====================================================================
    //  Launcher dock
    // =====================================================================

    private void SaveLauncher()
    {
        _settings.LauncherItems = _launcherItems.Select(i => i.FullPath).ToList();
        SaveSettings();
        UpdateEmptyStates();
    }

    private void AddLauncherItems(IEnumerable<string> paths)
    {
        foreach (var p in paths)
            if (!_launcherItems.Any(x => string.Equals(x.FullPath, p, StringComparison.OrdinalIgnoreCase)))
                _launcherItems.Add(new ShelfItem { FullPath = p });
        SaveLauncher();
    }

    private void Launcher_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = !_draggingOut && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Link : DragDropEffects.None;
        e.Handled = true;
    }

    private void Launcher_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!_draggingOut && e.Data.GetData(DataFormats.FileDrop) is string[] paths) AddLauncherItems(paths);
    }

    private void LauncherAdd_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Add to the island launcher",
            Multiselect = true,
            DereferenceLinks = false,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Programs)
        };
        _collapse.Stop();
        if (dlg.ShowDialog() == true) AddLauncherItems(dlg.FileNames);
    }

    private void Launcher_Click(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is ShelfItem item)
        {
            LauncherService.Open(item.FullPath);
            Collapse();
        }
    }

    private void Launcher_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is ShelfItem item)
        {
            _launcherItems.Remove(item);
            SaveLauncher();
            Flash("🗑", "Removed from launcher", 1);
            e.Handled = true;
        }
    }

    // =====================================================================
    //  Helpers
    // =====================================================================

    private void UpdateEmptyStates()
    {
        ClipEmpty.Visibility = _clips.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShelfEmpty.Visibility = _shelf.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShelfHeader.Visibility = ShelfFooter.Visibility = ShelfLine.Visibility = ShelfGlow.Visibility =
            _shelf.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        DragAllCount.Text = _shelf.Count.ToString();
        ShelfCount.Text = _shelf.Count.ToString();
        ShelfCountBadge.Visibility = _shelf.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LauncherHint.Visibility = _launcherItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static T FindAncestor<T>(DependencyObject d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = d is Visual || d is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(d)
                : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }
}
