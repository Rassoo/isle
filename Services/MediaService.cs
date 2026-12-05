using Windows.Media.Control;

namespace Isle.Services;

public class PlayerInfo : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
    public string AppId { get; set; }

    /// <summary>This player's own volume in the Windows mixer (0–100); null = it has no sound session right now.</summary>
    private double _volume;
    public double Volume
    {
        get => _volume;
        set
        {
            if (Math.Abs(_volume - value) < 0.5) return;
            _volume = value;
            PropertyChanged?.Invoke(this, new(nameof(Volume)));
            VolumeChanged?.Invoke(this);
        }
    }
    public bool HasVolume { get; set; }
    public System.Windows.Visibility VolumeVis => HasVolume ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public Action<PlayerInfo> VolumeChanged;
    public void SetVolumeSilently(double v) { _volume = v; }
    public string Name { get; set; }
    public string Title { get; set; }
    public bool Playing { get; set; }
    public bool Selected { get; set; }
    public string Mark => Selected ? "  ●" : "";
    public string Artist { get; set; }
    public System.Windows.Media.ImageSource Cover { get; set; }
    public string Glyph => "\uE8D6";
    public System.Windows.Visibility CoverVis => Cover != null ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public string Sub => string.IsNullOrEmpty(Artist) ? Title : $"{Title} · {Artist}";
    public string State => Playing ? "\uE768" : "\uE769";   // ▶ playing / ❚❚ paused
    public System.Windows.Media.Brush StateBrush => Playing
        ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x30, 0xD1, 0x58))
        : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
}

/// <summary>Reads what is playing from any app that talks to Windows media controls
/// (Spotify, YouTube in Chrome/Edge, VLC…), lets you pick which player the island follows,
/// and controls it.</summary>
public class MediaService
{
    private GlobalSystemMediaTransportControlsSessionManager _mgr;
    private GlobalSystemMediaTransportControlsSession _session;
    private readonly HashSet<GlobalSystemMediaTransportControlsSession> _hooked = new();

    /// <summary>App id the user picked in the switcher (null = follow Windows' current player).</summary>
    public string PinnedAppId { get; set; }
    /// <summary>Players the user never wants on the island.</summary>
    public Func<IEnumerable<string>> Hidden { get; set; } = () => Array.Empty<string>();

    public string Title { get; private set; }
    public string Artist { get; private set; }
    public string Album { get; private set; }
    public string AppId { get; private set; }
    public string AppName => FriendlyName(AppId);
    public bool IsPlaying { get; private set; }
    public byte[] Art { get; private set; }
    public bool HasMedia => !string.IsNullOrWhiteSpace(Title);
    public List<PlayerInfo> Players { get; private set; } = new();

    private TimeSpan _pos;
    private DateTimeOffset _posAt;
    public TimeSpan Duration { get; private set; }

    public TimeSpan Position
    {
        get
        {
            var p = _pos;
            if (IsPlaying && _posAt != default) p += DateTimeOffset.Now - _posAt;
            if (Duration > TimeSpan.Zero && p > Duration) p = Duration;
            return p < TimeSpan.Zero ? TimeSpan.Zero : p;
        }
    }

    public event Action Changed;

    public async Task InitAsync()
    {
        try
        {
            _mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _mgr.CurrentSessionChanged += (_, _) => Pick();
            _mgr.SessionsChanged += (_, _) => Pick();
            Pick();
        }
        catch { /* media controls unavailable */ }
    }

    public static string FriendlyName(string appId)
    {
        if (string.IsNullOrEmpty(appId)) return "";
        var a = appId.ToLowerInvariant();
        if (a.Contains("spotify")) return "Spotify";
        if (a.Contains("chrome")) return "Google Chrome";
        if (a.Contains("msedge")) return "Microsoft Edge";
        if (a.Contains("operagx")) return "Opera GX";
        if (a.Contains("opera")) return "Opera";
        if (a.Contains("firefox") || a.Contains("308046b0af4a39cb")) return "Firefox";
        if (a.Contains("vlc")) return "VLC";
        if (a.Contains("zunemusic") || a.Contains("media player")) return "Media Player";
        if (a.Contains("applemusic")) return "Apple Music";
        if (a.Contains("telegram")) return "Telegram";
        if (a.Contains("discord")) return "Discord";
        var n = appId.Split('!')[0].Split('\\').Last();
        if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n[..^4];
        if (n.Contains('_')) n = n.Split('_')[0];
        if (n.Contains('.')) n = n.Split('.').Last();
        return n.Length > 0 ? char.ToUpper(n[0]) + n[1..] : appId;
    }

    public static bool IsHidden(string appId, IEnumerable<string> hidden) =>
        hidden.Any(h => !string.IsNullOrWhiteSpace(h) &&
                        (string.Equals(h, appId, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(h, FriendlyName(appId), StringComparison.OrdinalIgnoreCase)));

    /// <summary>Choose which session the island follows.</summary>
    public void Pick()
    {
        try
        {
            var hidden = Hidden().ToList();
            var all = _mgr?.GetSessions()?.Where(s => !IsHidden(s.SourceAppUserModelId, hidden)).ToList()
                      ?? new List<GlobalSystemMediaTransportControlsSession>();

            foreach (var s in all)
                if (_hooked.Add(s))
                {
                    s.MediaPropertiesChanged += OnProps;
                    s.PlaybackInfoChanged += OnPlayback;
                    s.TimelinePropertiesChanged += OnTimeline;
                }

            GlobalSystemMediaTransportControlsSession next = null;
            if (!string.IsNullOrEmpty(PinnedAppId))
                next = all.FirstOrDefault(s => s.SourceAppUserModelId == PinnedAppId);
            next ??= AutoChoice(all);
            _session = next;
        }
        catch { _session = null; }
        _ = RefreshAsync();
    }

    // ---------- Auto: follow the player you can actually hear ----------

    private readonly Dictionary<string, DateTime> _lastHeard = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Process name a player's audio comes from ("Spotify.exe" → spotify, "Chrome" → chrome).</summary>
    private static string ProcKey(string appId)
    {
        var f = FriendlyName(appId).ToLowerInvariant();
        return f switch
        {
            "google chrome" => "chrome", "microsoft edge" => "msedge", "opera gx" => "opera", "media player" => "microsoft.media.player",
            _ => f.Replace(" ", "")
        };
    }

    /// <summary>Notes which apps are making sound right now (not muted, level above silence).</summary>
    private DateTime _lastListen;

    private void ListenToApps()
    {
        _lastListen = DateTime.Now;
        try
        {
            // a fresh enumerator each time: this runs on Windows' event threads as well as the UI thread.
            // Every active output, not just the default: Spotify can be set to play on the headphones only.
            using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            foreach (var dev in en.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active))
            {
                try
                {
                    var sessions = dev.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        var a = sessions[i];
                        try
                        {
                            var name = ProcName((int)a.GetProcessID);
                            if (name == null) continue;
                            if (a.SimpleAudioVolume.Mute || a.SimpleAudioVolume.Volume < 0.01f)
                            {
                                lock (_lastHeard) _lastMuted[name] = DateTime.Now;
                                continue;
                            }
                            if (a.AudioMeterInformation.MasterPeakValue < 0.002f) continue;
                            lock (_lastHeard) _lastHeard[name] = DateTime.Now;
                        }
                        catch { }
                    }
                }
                catch { }
                finally { dev.Dispose(); }
            }
        }
        catch { }
    }

    private readonly Dictionary<string, DateTime> _lastMuted = new();

    private static bool KeyMatch(string a, string key) => a == key || a.StartsWith(key) || key.StartsWith(a);

    private bool MutedLately(GlobalSystemMediaTransportControlsSession s, double seconds = 6)
    {
        var key = ProcKey(s.SourceAppUserModelId);
        lock (_lastHeard) return _lastMuted.Any(kv => KeyMatch(kv.Key, key) && (DateTime.Now - kv.Value).TotalSeconds < seconds);
    }

    private DateTime _playingSince;
    private bool _pollPlaying;

    /// <summary>
    /// The player says it's playing, but none of its sound has reached any output of this PC for a while:
    /// it plays on the phone or a speaker (Spotify Connect, casting). Muted players don't count.
    /// </summary>
    public bool PlayingElsewhere { get; private set; }

    // process id → name, so the 2-second check doesn't open every audio process again and again
    private readonly Dictionary<int, (string Name, DateTime At)> _procNames = new();
    private string ProcName(int pid)
    {
        lock (_procNames)
        {
            if (_procNames.TryGetValue(pid, out var v) && (DateTime.Now - v.At).TotalMinutes < 10) return v.Name;
        }
        string name = null;
        try { name = System.Diagnostics.Process.GetProcessById(pid).ProcessName.ToLowerInvariant(); } catch { }
        lock (_procNames)
        {
            if (_procNames.Count > 200) _procNames.Clear();
            _procNames[pid] = (name, DateTime.Now);
        }
        return name;
    }

    private bool Heard(GlobalSystemMediaTransportControlsSession s, double seconds = 5)
    {
        var key = ProcKey(s.SourceAppUserModelId);
        lock (_lastHeard) return _lastHeard.Any(kv => (kv.Key == key || kv.Key.StartsWith(key) || key.StartsWith(kv.Key)) && (DateTime.Now - kv.Value).TotalSeconds < seconds);
    }

    /// <summary>
    /// Which player Auto follows: one you can hear (playing, not muted, actually making sound) beats one that is only
    /// "playing" — so a muted YouTube tab loses to Spotify. Then whatever plays, then Windows' own choice.
    /// The current one is kept while it still qualifies, so the island doesn't flip back and forth.
    /// </summary>
    private GlobalSystemMediaTransportControlsSession AutoChoice(List<GlobalSystemMediaTransportControlsSession> all)
    {
        // asking every sound device is slow: use the 2-second check's fresh answer when there is one
        if ((DateTime.Now - _lastListen).TotalSeconds > 3) ListenToApps();
        var playing = all.Where(IsPlayingSession).ToList();
        var audible = playing.Where(s => Heard(s)).ToList();
        var cur = _session == null ? null : all.FirstOrDefault(a => a.SourceAppUserModelId == _session.SourceAppUserModelId);
        if (audible.Count > 0)
            return audible.FirstOrDefault(a => a.SourceAppUserModelId == cur?.SourceAppUserModelId) ?? audible[0];
        if (playing.Count > 0)
            return playing.FirstOrDefault(a => a.SourceAppUserModelId == cur?.SourceAppUserModelId) ?? playing[0];
        var win = _mgr?.GetCurrentSession();
        return (win == null ? null : all.FirstOrDefault(a => a.SourceAppUserModelId == win.SourceAppUserModelId)) ?? cur ?? all.FirstOrDefault();
    }

    private static bool IsPlayingSession(GlobalSystemMediaTransportControlsSession s)
    {
        try { return s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; }
        catch { return false; }
    }

    /// <summary>
    /// Safety net for players whose "song changed" event doesn't reach us (it happens once a player is chosen by hand):
    /// re-reads the song every couple of seconds and refreshes when it differs.
    /// </summary>
    public async Task PollAsync()
    {
        try
        {
            if (!string.IsNullOrEmpty(PinnedAppId))
            {
                // take a fresh handle on the chosen player; the old one can go stale
                var fresh = _mgr?.GetSessions()?.FirstOrDefault(x => x.SourceAppUserModelId == PinnedAppId);
                if (fresh != null) _session = fresh;
            }
            else
            {
                await Task.Run(ListenToApps);       // off the UI thread
                // Auto: re-check who you can hear; switch only when the answer changes
                var all = _mgr?.GetSessions()?.Where(x => !IsHidden(x.SourceAppUserModelId, Hidden().ToList())).ToList();
                if (all != null)
                {
                    var best = AutoChoice(all);
                    if (best != null && best.SourceAppUserModelId != _session?.SourceAppUserModelId) { Pick(); return; }
                }
            }
            var s = _session;
            if (s == null) return;
            var props = await s.TryGetMediaPropertiesAsync();
            bool playing = IsPlayingSession(s);
            if (playing && !_pollPlaying) _playingSince = DateTime.Now;
            _pollPlaying = playing;
            if (playing)
            {
                if ((DateTime.Now - _lastListen).TotalSeconds > 1) await Task.Run(ListenToApps);
                PlayingElsewhere = (DateTime.Now - _playingSince).TotalSeconds > 6 && !Heard(s, 6) && !MutedLately(s);
            }
            else PlayingElsewhere = false;
            if (props?.Title != Title || props?.Artist != Artist || playing != IsPlaying) await RefreshAsync();
        }
        catch { }
    }

    public void Select(string appId)
    {
        PinnedAppId = appId;
        Pick();
    }

    private void OnProps(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e) => _ = RefreshAsync();
    private void OnPlayback(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs e)
    {
        // A different player started while the user hasn't pinned one: follow it.
        bool other = _session == null || s.SourceAppUserModelId != _session.SourceAppUserModelId;
        if (string.IsNullOrEmpty(PinnedAppId) && other && IsPlayingSession(s) && (_session == null || !IsPlayingSession(_session))) Pick();
        else _ = RefreshAsync();
    }
    private void OnTimeline(GlobalSystemMediaTransportControlsSession s, TimelinePropertiesChangedEventArgs e)
    {
        if (_session != null && s.SourceAppUserModelId == _session.SourceAppUserModelId) ReadTimeline(s);
        Changed?.Invoke();
    }

    private void ReadTimeline(GlobalSystemMediaTransportControlsSession s)
    {
        try
        {
            var tl = s?.GetTimelineProperties();
            if (tl == null) { Duration = TimeSpan.Zero; return; }
            Duration = tl.EndTime - tl.StartTime;
            _pos = tl.Position - tl.StartTime;
            _posAt = tl.LastUpdatedTime;
            if (_posAt.Year < 2000) _posAt = DateTimeOffset.Now;
        }
        catch { Duration = TimeSpan.Zero; }
    }

    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private int _refreshAgain;

    /// <summary>
    /// One refresh at a time: Windows fires the "changed" events on background threads, often several at once,
    /// and the 2-second check runs too. Extra calls while one is running collapse into a single re-run.
    /// </summary>
    public async Task RefreshAsync()
    {
        if (!await _refreshGate.WaitAsync(0)) { Interlocked.Exchange(ref _refreshAgain, 1); return; }
        try
        {
            do
            {
                Interlocked.Exchange(ref _refreshAgain, 0);
                await RefreshCoreAsync();
            } while (Interlocked.Exchange(ref _refreshAgain, 0) == 1);
        }
        finally { _refreshGate.Release(); }
    }

    private async Task RefreshCoreAsync()
    {
        var s = _session;
        // 1) the song that's on: first, and shown right away — switching songs must feel instant
        try
        {
            if (s == null)
            {
                Title = Artist = AppId = null; IsPlaying = false; Art = null; Duration = TimeSpan.Zero;
            }
            else
            {
                IsPlaying = IsPlayingSession(s);
                AppId = s.SourceAppUserModelId;
                ReadTimeline(s);

                var props = await s.TryGetMediaPropertiesAsync();
                Title = props?.Title;
                Artist = props?.Artist;
                Album = props?.AlbumTitle;
                // Apple Music for Windows sends "Artist — Album" as the artist and leaves the album empty
                if (Artist != null && (AppId ?? "").Contains("AppleMusic", StringComparison.OrdinalIgnoreCase) && Artist.Contains(" — "))
                {
                    var parts = Artist.Split(" — ", 2);
                    Artist = parts[0].Trim();
                    if (string.IsNullOrEmpty(Album)) Album = parts[1].Trim();
                }
                // the new song's name right away; its cover follows a moment later
                Changed?.Invoke();

                // the cover is read every time: Spotify sends the new title first and the new cover a moment later,
                // so "same title → same cover" would keep the previous song's picture
                byte[] art = null;
                if (props?.Thumbnail != null)
                {
                    try
                    {
                        using var ras = await props.Thumbnail.OpenReadAsync();
                        using var stream = ras.AsStreamForRead();
                        using var ms = new MemoryStream();
                        await stream.CopyToAsync(ms);
                        art = ms.ToArray();
                    }
                    catch { }
                }
                if (art == null || Art == null || !art.AsSpan().SequenceEqual(Art)) { Art = art; Changed?.Invoke(); }
            }
        }
        catch { }
        if (s == null) Changed?.Invoke();

        // 2) the list of players for the switcher, all at once instead of one after another
        try
        {
            var hidden = Hidden().ToList();
            var sessions = (_mgr?.GetSessions() ?? (IReadOnlyList<GlobalSystemMediaTransportControlsSession>)Array.Empty<GlobalSystemMediaTransportControlsSession>())
                .Where(x => !IsHidden(x.SourceAppUserModelId, hidden)).ToList();
            var infos = await Task.WhenAll(sessions.Select(async x =>
            {
                string t = null, a = null;
                System.Windows.Media.ImageSource cover = null;
                try
                {
                    var pp = await x.TryGetMediaPropertiesAsync();
                    t = pp?.Title; a = pp?.Artist;
                    if (a != null && x.SourceAppUserModelId.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase) && a.Contains(" — ")) a = a.Split(" — ", 2)[0].Trim();
                    cover = await CoverFor(x.SourceAppUserModelId + "|" + t, pp?.Thumbnail);
                }
                catch { }
                return new PlayerInfo
                {
                    AppId = x.SourceAppUserModelId,
                    Name = FriendlyName(x.SourceAppUserModelId),
                    Title = t ?? "", Artist = a ?? "", Cover = cover,
                    Playing = IsPlayingSession(x),
                    Selected = s != null && x.SourceAppUserModelId == s.SourceAppUserModelId
                };
            }));
            Players = infos.ToList();
            PlayersChanged?.Invoke();
        }
        catch { }
    }

    /// <summary>The player list changed (separate from Changed, so the list doesn't redraw the whole player).</summary>
    public event Action PlayersChanged;

    // small covers for the player list, one per song (kept for the last few)
    private readonly Dictionary<string, System.Windows.Media.ImageSource> _covers = new();

    private async Task<System.Windows.Media.ImageSource> CoverFor(string key, Windows.Storage.Streams.IRandomAccessStreamReference thumb)
    {
        lock (_covers) if (_covers.TryGetValue(key, out var c)) return c;
        if (thumb == null) return null;
        try
        {
            using var ras = await thumb.OpenReadAsync();
            using var stream = ras.AsStreamForRead();
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            ms.Position = 0;
            var bi = new System.Windows.Media.Imaging.BitmapImage();
            bi.BeginInit();
            bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bi.DecodePixelWidth = 96;
            bi.StreamSource = ms;
            bi.EndInit();
            bi.Freeze();
            lock (_covers)
            {
                if (_covers.Count > 12) _covers.Clear();
                return _covers[key] = bi;
            }
        }
        catch { return null; }
    }

    /// <summary>Jump to a moment of the song (the player must allow it; Spotify and browsers do).</summary>
    public async void Seek(TimeSpan to)
    {
        try
        {
            if (_session == null) return;
            _pos = to; _posAt = DateTimeOffset.Now;              // move the bar right away
            await _session.TryChangePlaybackPositionAsync(to.Ticks);
        }
        catch { }
    }

    public async void PlayPause() { try { if (_session != null) await _session.TryTogglePlayPauseAsync(); } catch { } }
    public async void Next() { try { if (_session != null) await _session.TrySkipNextAsync(); } catch { } }
    public async void Previous() { try { if (_session != null) await _session.TrySkipPreviousAsync(); } catch { } }
}
