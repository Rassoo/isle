using System.Media;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Text.RegularExpressions;
using Isle.Core;
using Isle.Services;

namespace Isle;

/// <summary>
/// Voice: dictation (speak → text typed where you are), voice commands ("next song", "timer 5 minutes"…),
/// "what's this song?", and the pill showing when your microphone hears you in a call.
/// </summary>
public partial class IslandWindow
{
    private VoiceService _voice;
    private VoiceListener _listener;
    private string _voiceMode;                 // "dictate" / "command" while listening
    private AlertData _voiceCard;
    private bool _voiceBusy;
    private CancellationTokenSource _modelCts;
    private float _voiceLevel;

    private VoiceService Voice => _voice ??= new VoiceService();

    /// <summary>The hotkey (or a click): start listening; pressed again while listening = done talking.</summary>
    private void VoiceHotkey(string mode)
    {
        if (_listener != null) { FinishListening(); return; }
        if (_voiceBusy) return;
        _ = StartVoiceAsync(mode);
    }

    private async Task StartVoiceAsync(string mode)
    {
        _voiceBusy = true;
        try
        {
            Voice.Model = _settings.VoiceModel;
            Voice.Language = _settings.VoiceLanguage;
            if (!Voice.ModelReady && !await DownloadModelAsync()) return;

            _voiceMode = mode;
            _listener = new VoiceListener(_settings.VoiceMic, TimeSpan.FromSeconds(mode == "dictate" ? 60 : 12));
            _listener.Level += l => _voiceLevel = l;
            _listener.Ended += () => Dispatcher.InvokeAsync(FinishListening);
            _voiceCard = new AlertData
            {
                Kind = "voice", Sticky = true,
                Title = L(mode == "dictate" ? "Listening — speak, it will be typed" : "Listening — say a command"),
                Sub = L("Stops by itself when you're quiet · the shortcut again to finish")
            };
            _voiceCard.Actions.Add((null, "", true, CancelListening));
            ShowCard(_voiceCard);
            SystemSounds.Asterisk.Play();
            _listener.Start();
            VoiceMeter();
        }
        catch (Exception ex)
        {
            DebugLog("voice: " + ex.Message);
            CleanupListener();
            Alert("error", L("The microphone couldn't be opened"), ex.Message, 4);
        }
        finally { if (_listener == null) _voiceBusy = false; }
    }

    /// <summary>The level of your voice drawn in the card while listening.</summary>
    private async void VoiceMeter()
    {
        const string bars = "▁▂▃▄▅▆▇█";
        var hist = new Queue<float>(Enumerable.Repeat(0f, 14));
        while (_listener != null && _voiceCard != null)
        {
            hist.Dequeue(); hist.Enqueue(_voiceLevel);
            _voiceCard.Sub = new string(hist.Select(v => bars[Math.Clamp((int)(v * 7.99f), 0, 7)]).ToArray()) + "  " + L("the shortcut again to finish");
            if (ReferenceEquals(CurrentAlert, _voiceCard)) ToastSub.Text = _voiceCard.Sub;
            await Task.Delay(70);
        }
    }

    private void CancelListening()
    {
        var l = _listener;
        CleanupListener();
        try { l?.Stop(); } catch { }
        _voiceBusy = false;
    }

    private void CleanupListener()
    {
        try { _listener?.Dispose(); } catch { }
        _listener = null;
        if (_voiceCard != null) { _sticky.Remove(_voiceCard); DismissCard(_voiceCard); _voiceCard = null; }
    }

    private async void FinishListening()
    {
        var l = _listener;
        if (l == null) return;
        var mode = _voiceMode;
        var samples = l.Stop();
        bool heard = l.HeardSpeech;
        CleanupListener();
        if (!heard) { _voiceBusy = false; Alert("info", L("Didn't hear anything"), null, 2); return; }

        var thinking = new AlertData { Kind = "voice", Sticky = true, Title = L("Writing it down…") };
        ShowCard(thinking);
        string text = "";
        try
        {
            // a hint of the words commands use helps Whisper with short phrases
            var prompt = mode == "command" ? "next song, previous, pause, play, volume 50, timer 5 minutes, remind me, screenshot, open Spotify" : null;
            text = await Voice.TranscribeAsync(samples, prompt);
        }
        catch (Exception ex)
        {
            DebugLog("voice transcribe: " + ex);
            _sticky.Remove(thinking); DismissCard(thinking);
            _voiceBusy = false;
            Alert("error", L("Speech recognition failed"), ex.Message, 5);
            return;
        }
        _sticky.Remove(thinking); DismissCard(thinking);
        _voiceBusy = false;
        if (string.IsNullOrWhiteSpace(text)) { Alert("info", L("Didn't catch that"), null, 2); return; }

        if (mode == "dictate") TypeText(text);
        else RunVoiceCommand(text);
    }

    /// <summary>The dictated text goes where you were typing (through the clipboard, which is put back afterwards).</summary>
    private async void TypeText(string text)
    {
        string before = null;
        try { if (Clipboard.ContainsText()) before = Clipboard.GetText(); } catch { }
        SetClipboard(text, null);
        await Task.Delay(60);
        InputHelper.PasteToForeground();
        Alert("ok", text.Length > 60 ? text[..57] + "…" : text, L("Typed"), 2);
        await Task.Delay(700);
        if (before != null) try { SetClipboard(before, null); } catch { }
    }

    private async Task<bool> DownloadModelAsync()
    {
        var card = new AlertData
        {
            Kind = "voice", Sticky = true, Title = L("Getting the speech model ready"),
            Sub = L(_settings.VoiceModel == "small" ? "One-time download · 466 MB" : "One-time download · 142 MB")
        };
        _modelCts = new CancellationTokenSource();
        card.Actions.Add((null, "", true, () => _modelCts.Cancel()));
        ShowCard(card);
        bool ok = await Voice.EnsureModelAsync(p => Dispatcher.InvokeAsync(() =>
        {
            card.Sub = $"{p * 100:0}% · " + L(_settings.VoiceModel == "small" ? "One-time download · 466 MB" : "One-time download · 142 MB");
            if (ReferenceEquals(CurrentAlert, card)) ToastSub.Text = card.Sub;
        }), _modelCts.Token);
        _sticky.Remove(card); DismissCard(card);
        if (!ok && !_modelCts.IsCancellationRequested) Alert("error", L("The speech model couldn't be downloaded"), L("Check the internet connection and try again"), 5);
        return ok;
    }

    // ---------- voice commands ----------

    private static readonly RegexOptions RxO = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static bool Has(string t, string pattern) => Regex.IsMatch(t, pattern, RxO);

    /// <summary>Understands short commands in English, Ukrainian, Russian and French.</summary>
    private void RunVoiceCommand(string said)
    {
        var t = " " + said.ToLowerInvariant().Trim().TrimEnd('.', '!', '?') + " ";
        DebugLog("voice command: " + said);
        void Done(string what) => Alert("ok", what, "“" + said + "”", 3);
        int? Num()
        {
            var m = Regex.Match(t, @"(\d+)");
            if (m.Success) return int.Parse(m.Groups[1].Value);
            var words = new Dictionary<string, int>
            {
                ["one"] = 1, ["two"] = 2, ["three"] = 3, ["five"] = 5, ["ten"] = 10, ["fifteen"] = 15, ["twenty"] = 20, ["thirty"] = 30, ["half"] = 50,
                ["одну"] = 1, ["одна"] = 1, ["дві"] = 2, ["два"] = 2, ["три"] = 3, ["п'ять"] = 5, ["пять"] = 5, ["десять"] = 10, ["п'ятнадцять"] = 15, ["пятнадцать"] = 15, ["двадцять"] = 20, ["двадцать"] = 20, ["тридцять"] = 30, ["тридцать"] = 30,
                ["un"] = 1, ["deux"] = 2, ["trois"] = 3, ["cinq"] = 5, ["dix"] = 10, ["quinze"] = 15, ["vingt"] = 20, ["trente"] = 30,
            };
            foreach (var (w, n) in words) if (Has(t, $@"\b{Regex.Escape(w)}\b")) return n;
            return null;
        }

        // what's this song
        if (Has(t, @"what('s| is) (this|the) song|which song|що (це )?за пісн|какая (это )?песня|что (это )?за песн|quelle (est cette )?chanson|shazam"))
        { StartSongRecognition(); return; }

        // stop / cancel a timer (before music, where "stop" pauses the song)
        if (Has(t, @"timer|таймер|minuteur|chrono") && Has(t, @"\b(stop|cancel|end|off|remove|delete)\b|зупин|скасу|вимкн|прибер|видал|останов|отмен|выключ|убер|удали|стоп|arrête|annule|supprime"))
        {
            if (_timers.Count == 0) { Done(L("No timer is running")); return; }
            var last = _timers.OrderBy(x => x.End).First();
            _timers.Remove(last);
            UpdateBigTimer(); UpdateCompact();
            Done($"⏱ {L("Timer stopped")}");
            return;
        }

        // music
        if (Has(t, @"\b(next|skip)\b|наступн|далі|следующ|дальше|suivant"))
        { _media.Next(); Done(L("Next song")); return; }
        if (Has(t, @"\b(previous|back)\b|попередн|назад|предыдущ|précédent"))
        { _media.Previous(); Done(L("Previous song")); return; }
        if (Has(t, @"\b(pause|stop)\b|пауз|зупини|стоп|останови|arrête|mets en pause"))
        { if (_media.IsPlaying) _media.PlayPause(); Done(L("Paused")); return; }
        if (Has(t, @"\b(play|resume|continue)\b|грай|відтвори|продовж|играй|включи музык|продолж|joue|reprends|lecture"))
        { if (!_media.IsPlaying) _media.PlayPause(); Done(L("Playing")); return; }

        // volume
        if (Has(t, @"\bunmute\b|увімкни звук|включи звук|réactive le son"))
        { _audio.Muted = false; Done(L("Sound on")); return; }
        if (Has(t, @"\bmute\b|без звуку|вимкни звук|выключи звук|отключи звук|coupe le son|\bmuet\b"))
        { _audio.Muted = true; Done(L("Sound off")); return; }
        if (Has(t, @"volume|гучн|громк|звук"))
        {
            var n = Num();
            float v = _audio.Volume;
            if (n != null) v = n.Value / 100f;
            else if (Has(t, @"\b(up|louder)\b|голосн|громче|плюс|monte|plus fort")) v += 0.1f;
            else if (Has(t, @"\b(down|quieter|lower)\b|тихіш|тише|минус|baisse|moins fort")) v -= 0.1f;
            _audio.Volume = Math.Clamp(v, 0, 1);
            Done($"{L("Volume")} {Math.Round(_audio.Volume * 100)}%");
            return;
        }

        // reminders ("remind me in 10 minutes to call mum" / "нагадай через 10 хвилин…")
        if (Has(t, @"remind|нагада|напомни|rappelle"))
        {
            var cleaned = Regex.Replace(said, @"^\s*(please\s+)?(remind me( to)?|нагадай( мені)?|напомни( мне)?|rappelle-moi( de)?)\s*", "", RxO);
            var r = ReminderParser.Parse(cleaned, DateTime.Now);
            if (r != null) { _reminders.Add(r); SaveReminders(); RefreshReminders(); Done($"🔔 {r.Text} · {r.When}"); return; }
        }

        // timer ("timer 5 minutes" / "таймер на 10 хвилин")
        if (Has(t, @"timer|таймер|minuteur|chrono"))
        {
            var n = Num() ?? 5;
            bool secs = Has(t, @"second|секунд"), hours = Has(t, @"\bhour|годин|час\b|часа|heure");
            var len = secs ? TimeSpan.FromSeconds(n) : hours ? TimeSpan.FromHours(n) : TimeSpan.FromMinutes(n);
            var label = len.TotalHours >= 1 ? $"{(int)len.TotalHours}h {len.Minutes:00}m" : len.TotalMinutes >= 1 ? $"{(int)Math.Ceiling(len.TotalMinutes)} min" : $"{len.TotalSeconds:0} s";
            _timers.Add(new IsleTimer { Label = label, End = DateTime.Now + len, Total = len });
            UpdateBigTimer(); UpdateCompact();
            Done($"⏱ {L("Timer")} · {(len.TotalMinutes >= 1 ? $"{len.TotalMinutes:0} {L("min")}" : $"{len.TotalSeconds:0} s")}");
            return;
        }

        // screen
        if (Has(t, @"screenshot|скріншот|скриншот|знімок екрана|снимок экрана|capture d'écran"))
        { RunTool(Has(t, @"whole|full|весь|весь екран|entier") ? "full" : "area"); return; }
        if (Has(t, @"\brecord\b|запиши|запис екран|запись экрана|enregistre"))
        { RunTool("record"); return; }

        // calendar ("plan dentist friday 14:30" / "заплануй спортзал завтра о 18")
        if (Has(t, @"^\s*(plan|add|schedule)\b|заплану|запланиру|ajoute|planifie"))
        {
            var what = Regex.Replace(said, @"^\s*(please\s+)?(plan|add( to (the )?calendar)?|schedule|заплануй|запланируй|ajoute( au calendrier)?|planifie)\s*", "", RxO);
            var ev = CalendarService.ParseQuick(what, DateTime.Today);
            if (ev != null && !string.IsNullOrWhiteSpace(ev.Title))
            {
                _calendar.Local.Add(ev); _calendar.SaveLocal(); RenderCalendar();
                Done($"📅 {ev.Title} · {ev.Start.ToString(ev.AllDay ? "ddd d MMM" : "ddd d MMM HH:mm", Loc.Culture)}");
                return;
            }
        }

        // focus, weather, island
        if (Has(t, @"\bfocus\b|фокус|концентрац|concentration"))
        { if (_focusPhase is "focus" or "break") StopFocus(); else StartFocus(); return; }
        if (Has(t, @"weather|погод|météo"))
        { Expand("Weather"); return; }
        if (Has(t, @"calendar|календар|calendrier"))
        { Expand("Calendar"); return; }
        if (Has(t, @"clipboard|буфер|presse-papiers"))
        { Expand("Clipboard"); return; }

        // open an app ("open Spotify" / "відкрий телеграм")
        var open = Regex.Match(said, @"^\s*(open|launch|start|відкрий|запусти|открой|ouvre|lance)\s+(.+)$", RxO);
        if (open.Success)
        {
            var hit = _launcher.Search(open.Groups[2].Value.Trim().TrimEnd('.', '!')).FirstOrDefault(r => r.Score >= 2000);
            if (hit != null) { hit.Run(); Done(hit.Title); return; }
        }

        // search the web ("search for …" / "знайди …")
        var search = Regex.Match(said, @"^\s*(search( for)?|google|look up|знайди|пошукай|найди|поищи|cherche)\s+(.+)$", RxO);
        if (search.Success)
        {
            var q = search.Groups[3].Value.Trim().TrimEnd('.');
            _launcher.Search(q).Last().Run();
            Done(string.Format(L("Search the web for “{0}”"), q));
            return;
        }

        // not a command: offer what can be done with it
        var card = new AlertData { Kind = "voice", Title = L("Not a command I know"), Sub = "“" + said + "”" };
        card.Actions.Add((L("Search"), null, true, () => { DismissCard(card); _launcher.Search(said).Last().Run(); }));
        card.Actions.Add((L("Copy"), null, false, () => { DismissCard(card); SetClipboard(said, "Copied"); }));
        ShowCard(card, 8);
    }

    // ---------- what's this song ----------

    private bool _songBusy;

    private async void StartSongRecognition()
    {
        if (_songBusy) return;
        _songBusy = true;
        bool mic = _settings.SongSource == "mic";
        var card = new AlertData { Kind = "song", Sticky = true, Title = L(mic ? "Listening to the room…" : "Listening to what's playing…"), Sub = "" };
        ShowCard(card);
        float lvl = 0;
        var meter = Task.Run(async () =>
        {
            const string bars = "▁▂▃▄▅▆▇█";
            var hist = new Queue<float>(Enumerable.Repeat(0f, 14));
            while (_songBusy)
            {
                hist.Dequeue(); hist.Enqueue(lvl);
                var s = new string(hist.Select(v => bars[Math.Clamp((int)(v * 7.99f), 0, 7)]).ToArray());
                await Dispatcher.InvokeAsync(() => { card.Sub = s; if (ReferenceEquals(CurrentAlert, card)) ToastSub.Text = s; });
                await Task.Delay(80);
            }
        });
        var (m, err) = await SongService.RecognizeAsync(_settings.AudDToken, mic, _settings.VoiceMic, v => lvl = v);
        _songBusy = false;
        _sticky.Remove(card); DismissCard(card);
        if (err == "silent") { Alert("info", L("Didn't hear any music"), L(mic ? "Hold the microphone closer to the music" : "Is something playing on this PC?"), 4); return; }
        if (err != null)
        {
            DebugLog("song: " + err);
            var c = new AlertData { Kind = "song", Title = L("Shazam couldn't be reached"), Sub = string.IsNullOrWhiteSpace(_settings.AudDToken) ? L("Check the internet connection, or add an AudD key in Settings → Voice as a backup") : err };
            c.Actions.Add((L("Settings"), null, true, () => { DismissCard(c); OpenSettings("Voice"); }));
            ShowCard(c, 8);
            return;
        }
        if (m == null) { Alert("info", L("No song recognised"), L(mic ? "Hold the microphone closer to the music" : "Is something playing on this PC?"), 4); return; }

        var res = new AlertData { Kind = "song", Title = m.Title, Sub = m.Artist + (string.IsNullOrEmpty(m.Album) ? "" : " · " + m.Album) };
        if (m.CoverUrl != null)
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit(); bi.UriSource = new Uri(m.CoverUrl); bi.DecodePixelWidth = 128; bi.CacheOption = BitmapCacheOption.OnLoad; bi.EndInit();
                res.Thumb = bi;
            }
            catch { }
        if (m.Spotify != null) res.Actions.Add(("Spotify", null, true, () => OpenUrl(m.Spotify)));
        if (m.Apple != null) res.Actions.Add(("Apple Music", null, m.Spotify == null, () => OpenUrl(m.Apple)));
        else if (m.Link != null && m.Spotify == null) res.Actions.Add((L("Open"), null, true, () => OpenUrl(m.Link)));
        res.Actions.Add((L("Copy"), null, false, () => SetClipboard($"{m.Artist} — {m.Title}", "Copied")));
        ShowCard(res, 15);
    }

    // ---------- your voice in calls: the microphone dot follows it ----------

    private System.Windows.Threading.DispatcherTimer _micMeter;
    private List<NAudio.CoreAudioApi.MMDevice> _micDevs = new();
    private DateTime _micDevsAt;
    private double _micShown;

    /// <summary>While some app uses the microphone, the orange dot in the pill grows and glows with your voice.</summary>
    private void UpdateMicMeter()
    {
        bool want = _settings.MicActivity && _micOn && !_hiddenForFullscreen;
        if (!want)
        {
            if (_micMeter?.IsEnabled == true) { _micMeter.Stop(); MicDot.RenderTransform = null; MicDot.Effect = null; }
            return;
        }
        if (_micMeter == null)
        {
            _micMeter = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            _micMeter.Tick += (_, _) => MicMeterTick();
        }
        if (!_micMeter.IsEnabled) _micMeter.Start();
    }

    private void MicMeterTick()
    {
        // reading the level doesn't open the microphone (no extra "in use" mark), it only looks at it
        if ((DateTime.Now - _micDevsAt).TotalSeconds > 5)
        {
            _micDevsAt = DateTime.Now;
            try { _micDevs = new NAudio.CoreAudioApi.MMDeviceEnumerator().EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.Active).ToList(); }
            catch { _micDevs = new(); }
        }
        float peak = 0;
        foreach (var d in _micDevs) try { peak = Math.Max(peak, d.AudioMeterInformation.MasterPeakValue); } catch { }
        double target = Math.Clamp(Math.Sqrt(peak) * 1.4, 0, 1);
        _micShown = target > _micShown ? target : _micShown * 0.82;           // quick up, gentle down
        double s = 1 + _micShown * 0.9;
        if (MicDot.RenderTransform is not ScaleTransform st) { st = new ScaleTransform(1, 1); MicDot.RenderTransformOrigin = new Point(0.5, 0.5); MicDot.RenderTransform = st; }
        st.ScaleX = st.ScaleY = s;
        if (_micShown > 0.15)
        {
            if (MicDot.Effect is not System.Windows.Media.Effects.DropShadowEffect glow)
                MicDot.Effect = glow = new System.Windows.Media.Effects.DropShadowEffect { Color = Color.FromRgb(0xFF, 0x9F, 0x0A), ShadowDepth = 0 };
            glow.BlurRadius = 4 + _micShown * 10;
            glow.Opacity = 0.4 + _micShown * 0.6;
        }
        else MicDot.Effect = null;
    }
}
