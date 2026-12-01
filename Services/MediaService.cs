using Windows.Media.Control;

namespace Isle.Services;

public class PlayerInfo
{
    public string AppId { get; set; }
    public string Name { get; set; }
    public string Title { get; set; }
    public bool Playing { get; set; }
    public bool Selected { get; set; }
    public string Glyph => Playing ? "" : "";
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
            if (next == null)
            {
                var cur = _mgr?.GetCurrentSession();
                next = cur == null ? null : all.FirstOrDefault(a => a.SourceAppUserModelId == cur.SourceAppUserModelId);
                next ??= all.FirstOrDefault(s => IsPlayingSession(s)) ?? all.FirstOrDefault();
            }
            _session = next;
        }
        catch { _session = null; }
        _ = RefreshAsync();
    }

    private static bool IsPlayingSession(GlobalSystemMediaTransportControlsSession s)
    {
        try { return s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; }
        catch { return false; }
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

    public async Task RefreshAsync()
    {
        var s = _session;
        try
        {
            // list of players for the switcher
            var hidden = Hidden().ToList();
            var players = new List<PlayerInfo>();
            foreach (var x in _mgr?.GetSessions() ?? (IReadOnlyList<GlobalSystemMediaTransportControlsSession>)Array.Empty<GlobalSystemMediaTransportControlsSession>())
            {
                if (IsHidden(x.SourceAppUserModelId, hidden)) continue;
                string t = null;
                try { t = (await x.TryGetMediaPropertiesAsync())?.Title; } catch { }
                players.Add(new PlayerInfo
                {
                    AppId = x.SourceAppUserModelId,
                    Name = FriendlyName(x.SourceAppUserModelId),
                    Title = t ?? "",
                    Playing = IsPlayingSession(x),
                    Selected = s != null && x.SourceAppUserModelId == s.SourceAppUserModelId
                });
            }
            Players = players;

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
                string newTitle = props?.Title;
                bool trackChanged = newTitle != Title;
                Title = newTitle;
                Artist = props?.Artist;
                Album = props?.AlbumTitle;

                if (trackChanged || Art == null)
                {
                    Art = null;
                    if (props?.Thumbnail != null)
                    {
                        using var ras = await props.Thumbnail.OpenReadAsync();
                        using var stream = ras.AsStreamForRead();
                        using var ms = new MemoryStream();
                        await stream.CopyToAsync(ms);
                        Art = ms.ToArray();
                    }
                }
            }
        }
        catch { }
        Changed?.Invoke();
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
