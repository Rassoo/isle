using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using Isle.Core;

namespace Isle.Services;

public sealed class CalEvent
{
    public string Title = "", Location = "", Link, Calendar = "";
    public DateTime Start, End;       // local time
    public bool AllDay;
    public Color Color;
    public string LocalId;            // set for plans made in Isle: they can be edited
    public int? Reminder;             // minutes before; null = as in settings, -1 = none
    public string Notes = "";
    public bool Editable => LocalId != null;
    public string Key => Calendar + "|" + Title + "|" + Start.Ticks;
}

/// <summary>
/// Reads calendars from their iCal (.ics) links — Google ("Secret address in iCal format"),
/// Outlook ("Publish calendar → ICS"), iCloud (public calendar), Proton, Fastmail…
/// Read-only, no account sign-in; the links stay on this PC.
/// </summary>
public sealed class CalendarService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };
    public List<CalEvent> Events { get; private set; } = new();
    private List<CalEvent> _remote = new();

    /// <summary>Plans made in Isle; saved in calendar.json next to the settings.</summary>
    public List<LocalEvent> Local { get; private set; } = Store.Load<List<LocalEvent>>("calendar.json");

    public void SaveLocal()
    {
        Store.Save("calendar.json", Local);
        Merge();
        Changed?.Invoke();
    }

    public LocalEvent FindLocal(string id) => Local.FirstOrDefault(l => l.Id == id);

    private void Merge()
    {
        var from = DateTime.Today.AddDays(-40);
        var to = DateTime.Today.AddDays(400);
        var local = new List<CalEvent>();
        foreach (var l in Local)
        {
            Color col;
            try { col = (Color)ColorConverter.ConvertFromString(l.Color); } catch { col = Color.FromRgb(0xFF, 0x9F, 0x0A); }
            var dur = l.End > l.Start ? l.End - l.Start : (l.AllDay ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1));
            foreach (var st in Occurrences(l, from, to))
            {
                if (l.Skip.Any(x => x.Date == st.Date)) continue;
                local.Add(new CalEvent
                {
                    Title = l.Title, Location = l.Location ?? "", Notes = l.Notes ?? "", Calendar = "Isle", Color = col,
                    Start = st, End = st + dur, AllDay = l.AllDay, LocalId = l.Id, Reminder = l.Reminder,
                    Link = MeetRx.Match((l.Location ?? "") + " " + (l.Notes ?? "")) is { Success: true } m ? m.Value : null
                });
            }
        }
        Events = _remote.Concat(local).OrderBy(e => e.Start).ThenBy(e => e.Title).ToList();
    }

    private static IEnumerable<DateTime> Occurrences(LocalEvent l, DateTime from, DateTime to)
    {
        var start = l.AllDay ? l.Start.Date : l.Start;
        if (string.IsNullOrEmpty(l.Repeat)) { yield return start; yield break; }
        var until = l.RepeatUntil?.Date.AddDays(1) ?? to;
        for (int k = 0; k < 2000; k++)
        {
            DateTime d = l.Repeat switch
            {
                "daily" or "weekdays" => start.AddDays(k),
                "weekly" => start.AddDays(7 * k),
                "monthly" => start.AddMonths(k),
                "yearly" => start.AddYears(k),
                _ => start
            };
            if (d > to || d >= until) yield break;
            if (l.Repeat == "weekdays" && d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            if (d >= from) yield return d;
            if (l.Repeat == "" ) yield break;
        }
    }
    public string Error { get; private set; }
    public DateTime LastSync { get; private set; }
    public event Action Changed;
    private bool _busy;

    private static string CacheDir => Path.Combine(Store.Dir, "calendar");

    public async Task RefreshAsync(IEnumerable<CalendarSource> sources)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var list = sources?.Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Url)).ToList() ?? new();
            var all = new List<CalEvent>();
            string err = null;
            foreach (var src in list)
            {
                string text = null;
                var cache = Path.Combine(CacheDir, Hash(src.Url) + ".ics");
                try
                {
                    var url = src.Url.Trim();
                    if (url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url[9..];
                    text = await Http.GetStringAsync(url);
                    if (!text.Contains("BEGIN:VCALENDAR")) { err = $"{src.Name}: not an iCal link"; text = null; }
                    else { Directory.CreateDirectory(CacheDir); await File.WriteAllTextAsync(cache, text); }
                }
                catch (Exception ex)
                {
                    err = $"{src.Name}: {(ex is HttpRequestException h && h.StatusCode != null ? "HTTP " + (int)h.StatusCode : "no connection")}";
                    if (File.Exists(cache)) text = await File.ReadAllTextAsync(cache);   // offline: last copy
                }
                if (text == null) continue;
                Color col;
                try { col = (Color)ColorConverter.ConvertFromString(string.IsNullOrEmpty(src.Color) ? "#BF5AF2" : src.Color); }
                catch { col = Color.FromRgb(0xBF, 0x5A, 0xF2); }
                try { all.AddRange(Parse(text, src.Name, col, DateTime.Today.AddDays(-1), DateTime.Today.AddDays(45))); }
                catch { err = $"{src.Name}: could not read the calendar"; }
            }
            _remote = all;
            Merge();
            Error = err;
            LastSync = DateTime.Now;
        }
        finally { _busy = false; }
        Changed?.Invoke();
    }

    public IEnumerable<CalEvent> On(DateTime day) =>
        Events.Where(e => e.Start.Date <= day.Date && (e.End > day.Date || e.Start.Date == day.Date) && !(e.AllDay && e.End <= day.Date));

    /// <summary>Next timed event that hasn't ended yet.</summary>
    public CalEvent Next(DateTime now) => Events.FirstOrDefault(e => !e.AllDay && e.End > now);

    // ------------------------------------------------------------------ quick add: "Gym tomorrow 18:00"

    private static readonly (string[] Words, int Day)[] WeekWords =
    {
        (new[] { "mon", "monday", "пн", "понедельник", "понеділок", "lun", "lundi" }, 1),
        (new[] { "tue", "tuesday", "вт", "вторник", "вівторок", "mar", "mardi" }, 2),
        (new[] { "wed", "wednesday", "ср", "среда", "среду", "середа", "середу", "mer", "mercredi" }, 3),
        (new[] { "thu", "thursday", "чт", "четверг", "четвер", "jeu", "jeudi" }, 4),
        (new[] { "fri", "friday", "пт", "пятница", "пятницу", "пʼятниця", "п'ятниця", "п'ятницю", "ven", "vendredi" }, 5),
        (new[] { "sat", "saturday", "сб", "суббота", "субботу", "субота", "суботу", "sam", "samedi" }, 6),
        (new[] { "sun", "sunday", "вс", "нд", "воскресенье", "неділя", "неділю", "dim", "dimanche" }, 0),
    };

    /// <summary>Turns "Dentist fri 14:30", "Gym tomorrow 18-19:30", "Call mum 12.12 9am" into a plan.</summary>
    // month names (first letters) in the four languages: "5 December", "Dec 5", "5 грудня", "le 5 déc"
    private static readonly (string P, int M)[] Months =
    {
        ("jan",1),("feb",2),("mar",3),("apr",4),("may",5),("jun",6),("jul",7),("aug",8),("sep",9),("oct",10),("nov",11),("dec",12),
        ("янв",1),("фев",2),("мар",3),("апр",4),("мая",5),("май",5),("июн",6),("июл",7),("авг",8),("сен",9),("окт",10),("ноя",11),("дек",12),
        ("січ",1),("лют",2),("бер",3),("кві",4),("тра",5),("чер",6),("лип",7),("сер",8),("вер",9),("жов",10),("лис",11),("гру",12),
        ("janv",1),("fév",2),("fev",2),("avr",4),("mai",5),("juin",6),("juil",7),("aoû",8),("aou",8),("déc",12),
    };

    // every way the four languages write a month: full, genitive ("грудня", "декабря") and short ("Dec", "déc.")
    private static readonly Dictionary<string, int> MonthWords = BuildMonthWords();

    private static Dictionary<string, int> BuildMonthWords()
    {
        var d = new Dictionary<string, int>();
        foreach (var name in new[] { "en-US", "ru-RU", "uk-UA", "fr-FR" })
        {
            try
            {
                var f = System.Globalization.CultureInfo.GetCultureInfo(name).DateTimeFormat;
                for (int m = 0; m < 12; m++)
                    foreach (var n in new[] { f.MonthNames[m], f.MonthGenitiveNames[m], f.AbbreviatedMonthNames[m], f.AbbreviatedMonthGenitiveNames[m] })
                    {
                        var k = (n ?? "").Trim().TrimEnd('.').ToLowerInvariant();
                        if (k.Length >= 3) d.TryAdd(k, m + 1);
                    }
            }
            catch { }
        }
        foreach (var (p, m) in Months) d.TryAdd(p, m);          // 3-letter forms
        d.TryAdd("sept", 9);
        return d;
    }

    /// <summary>The month a word names — only real month words ("Marathon" is not March).</summary>
    private static int MonthOf(string w)
    {
        w = w.ToLowerInvariant().Trim(',', '.', ';');
        return w.Length >= 3 && MonthWords.TryGetValue(w, out var m) ? m : 0;
    }

    /// <summary>
    /// A plan out of any text — a pasted message, an email, a note dropped on the calendar: the first line is the
    /// title, the day and time are found anywhere in it, a meeting link or an address goes to the place.
    /// </summary>
    public static LocalEvent FromText(string text, DateTime day)
    {
        text = text.Replace("\r", "").Trim();
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0) return null;
        var whole = ParseQuick(string.Join(" ", lines), day);              // day / time from anywhere
        var first = ParseQuick(lines[0], day);                              // title = first line without the time words
        var ev = whole;
        ev.Title = first.Title.Length > 70 ? first.Title[..67].TrimEnd() + "…" : first.Title;
        var link = MeetRx.Match(text);
        if (link.Success) ev.Location = link.Value;
        if (lines.Count > 1) ev.Notes = string.Join("\n", lines.Skip(1)).Trim();
        if (ev.Notes.Length > 600) ev.Notes = ev.Notes[..600] + "…";
        return ev;
    }

    public static LocalEvent ParseQuick(string text, DateTime day)
    {
        var words = text.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        var title = new List<string>();
        DateTime date = day.Date;
        // "5 December" / "December 5": the pair becomes the date
        for (int i = 0; i < words.Count; i++)
        {
            int mo = MonthOf(words[i]);
            if (mo == 0) continue;
            int at = -1, d = 0;
            if (i > 0 && int.TryParse(words[i - 1].Trim(',', '.'), out d) && d is >= 1 and <= 31) at = i - 1;
            else if (i + 1 < words.Count && int.TryParse(words[i + 1].Trim(',', '.', 't', 'h', 's', 'n', 'd', 'r'), out d) && d is >= 1 and <= 31) at = i + 1;
            if (at < 0) continue;
            int y = DateTime.Today.Year;
            if (d > DateTime.DaysInMonth(y, mo)) continue;
            date = new DateTime(y, mo, d);
            if (date < DateTime.Today.AddDays(-1)) date = date.AddYears(1);
            words.RemoveAt(Math.Max(at, i)); words.RemoveAt(Math.Min(at, i));
            break;
        }
        TimeSpan? t1 = null, t2 = null;
        var timeRx = new Regex(@"^(\d{1,2})(?:[:.h](\d{2}))?\s*(am|pm)?$", RegexOptions.IgnoreCase);
        bool TryTime(string w, out TimeSpan t)
        {
            t = default;
            var m = timeRx.Match(w);
            if (!m.Success) return false;
            bool hasColon = m.Groups[2].Success, ampm = m.Groups[3].Success;
            if (!hasColon && !ampm && !w.Contains('h')) return false;       // a bare number is not a time
            int h = int.Parse(m.Groups[1].Value), mi = hasColon ? int.Parse(m.Groups[2].Value) : 0;
            if (ampm) { var pm = m.Groups[3].Value.ToLowerInvariant() == "pm"; if (h == 12) h = 0; if (pm) h += 12; }
            if (h > 23 || mi > 59) return false;
            t = new TimeSpan(h, mi, 0);
            return true;
        }
        foreach (var raw in words)
        {
            var w = raw.ToLowerInvariant().Trim(',', ';');
            if (w is "today" or "сегодня" or "сьогодні" or "aujourd'hui") { date = DateTime.Today; continue; }
            if (w is "tomorrow" or "завтра" or "demain") { date = DateTime.Today.AddDays(1); continue; }
            if (w is "at" or "в" or "о" or "à" or "on" or "le" or "об") continue;
            var wd = WeekWords.FirstOrDefault(x => x.Words.Contains(w));
            if (wd.Words != null)
            {
                int diff = ((wd.Day - (int)DateTime.Today.DayOfWeek) + 7) % 7;
                date = DateTime.Today.AddDays(diff == 0 ? 7 : diff);
                continue;
            }
            var dm = Regex.Match(w, @"^(\d{1,2})[./](\d{1,2})(?:[./](\d{2,4}))?$");
            if (dm.Success && !w.Contains(':'))
            {
                int d = int.Parse(dm.Groups[1].Value), mo = int.Parse(dm.Groups[2].Value);
                int y = dm.Groups[3].Success ? int.Parse(dm.Groups[3].Value) : DateTime.Today.Year;
                if (y < 100) y += 2000;
                if (mo is >= 1 and <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, mo))
                {
                    date = new DateTime(y, mo, d);
                    if (!dm.Groups[3].Success && date < DateTime.Today.AddDays(-1)) date = date.AddYears(1);
                    continue;
                }
            }
            var range = w.Split('-', '–');
            if (range.Length == 2 && TryTime(range[1], out var b))
            {
                var a0 = range[0];
                if (!a0.Contains(':') && !a0.Contains('h') && int.TryParse(a0, out var ah) && ah < 24) { t1 = new TimeSpan(ah, 0, 0); t2 = b; continue; }
                if (TryTime(a0, out var a)) { t1 = a; t2 = b; continue; }
            }
            if (t1 == null && TryTime(w, out var tt)) { t1 = tt; continue; }
            title.Add(raw);
        }
        var ev = new LocalEvent { Title = string.Join(' ', title).Trim() };
        if (ev.Title.Length == 0) ev.Title = Loc.T("Plan");
        if (t1 == null) { ev.AllDay = true; ev.Start = date; ev.End = date.AddDays(1); }
        else
        {
            ev.Start = date + t1.Value;
            ev.End = date + (t2 ?? t1.Value + TimeSpan.FromHours(1));
            if (ev.End <= ev.Start) ev.End = ev.Start.AddHours(1);
        }
        return ev;
    }

    private static string Hash(string s)
    {
        var b = System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(s));
        return Convert.ToHexString(b)[..16];
    }

    // ------------------------------------------------------------------ iCal

    private sealed class Prop { public string Name, Value; public Dictionary<string, string> P = new(StringComparer.OrdinalIgnoreCase); }

    private static readonly Regex MeetRx = new(@"https://[^\s""'<>\\]*(meet\.google\.com|teams\.microsoft\.com|teams\.live\.com|zoom\.us|webex\.com|whereby\.com|meet\.jit\.si)[^\s""'<>\\]*",
                                               RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<CalEvent> Parse(string ics, string calName, Color color, DateTime from, DateTime to)
    {
        // unfold continuation lines
        var lines = new List<string>();
        foreach (var raw in ics.Replace("\r\n", "\n").Split('\n'))
        {
            if ((raw.StartsWith(' ') || raw.StartsWith('\t')) && lines.Count > 0) lines[^1] += raw[1..];
            else lines.Add(raw);
        }

        var events = new List<List<Prop>>();
        List<Prop> cur = null;
        int depth = 0;
        foreach (var l in lines)
        {
            if (l == "BEGIN:VEVENT") { cur = new(); depth = 0; continue; }
            if (cur == null) continue;
            if (l.StartsWith("BEGIN:")) { depth++; continue; }       // VALARM etc.
            if (l.StartsWith("END:") && depth > 0) { depth--; continue; }
            if (l == "END:VEVENT") { events.Add(cur); cur = null; continue; }
            if (depth > 0) continue;
            var p = ParseProp(l);
            if (p != null) cur.Add(p);
        }

        var result = new List<CalEvent>();
        // moved/edited single occurrences: UID + original start
        var overrides = new HashSet<string>();
        foreach (var ev in events)
        {
            var rid = ev.FirstOrDefault(p => p.Name == "RECURRENCE-ID");
            var uid = ev.FirstOrDefault(p => p.Name == "UID")?.Value ?? "";
            if (rid != null && ParseTime(rid, out var rt, out _)) overrides.Add(uid + "|" + rt.Ticks);
        }

        foreach (var ev in events)
        {
            string Get(string n) => ev.FirstOrDefault(p => p.Name == n)?.Value;
            if (string.Equals(Get("STATUS"), "CANCELLED", StringComparison.OrdinalIgnoreCase)) continue;
            var ds = ev.FirstOrDefault(p => p.Name == "DTSTART");
            if (ds == null || !ParseTime(ds, out var start, out bool allDay)) continue;

            TimeSpan dur;
            var de = ev.FirstOrDefault(p => p.Name == "DTEND");
            if (de != null && ParseTime(de, out var end, out _)) dur = end - start;
            else if (Get("DURATION") is { } d) dur = ParseDuration(d);
            else dur = allDay ? TimeSpan.FromDays(1) : TimeSpan.Zero;
            if (dur < TimeSpan.Zero) dur = TimeSpan.Zero;

            string title = Unescape(Get("SUMMARY") ?? "(no title)");
            string loc = Unescape(Get("LOCATION") ?? "");
            string desc = Unescape(Get("DESCRIPTION") ?? "");
            string link = MeetRx.Match(Get("URL") ?? "") is { Success: true } m1 ? m1.Value
                        : MeetRx.Match(loc) is { Success: true } m2 ? m2.Value
                        : MeetRx.Match(desc) is { Success: true } m3 ? m3.Value : null;
            var uid = Get("UID") ?? "";
            bool isOverride = ev.Any(p => p.Name == "RECURRENCE-ID");

            var exdates = new HashSet<long>();
            foreach (var ex in ev.Where(p => p.Name == "EXDATE"))
                foreach (var part in ex.Value.Split(','))
                {
                    var one = new Prop { Name = "EXDATE", Value = part, P = ex.P };
                    if (ParseTime(one, out var x, out _)) exdates.Add(x.Ticks);
                }

            IEnumerable<DateTime> starts = Get("RRULE") is { } rule && !isOverride
                ? Expand(start, rule, ds.P.TryGetValue("TZID", out var tz) ? tz : null, ds.Value.EndsWith("Z"), allDay, to)
                : new[] { start };

            foreach (var s in starts)
            {
                if (exdates.Contains(s.Ticks)) continue;
                if (!isOverride && overrides.Contains(uid + "|" + s.Ticks)) continue;
                var e = s + dur;
                if (e < from || s > to) continue;
                result.Add(new CalEvent
                {
                    Title = title, Location = loc, Link = link, Calendar = calName, Color = color,
                    Start = s, End = e == s && allDay ? s.AddDays(1) : e, AllDay = allDay
                });
            }
        }
        return result;
    }

    private static Prop ParseProp(string line)
    {
        // NAME;PARAM=a;PARAM="b:c":VALUE
        int i = 0; bool q = false;
        for (; i < line.Length; i++)
        {
            if (line[i] == '"') q = !q;
            else if (line[i] == ':' && !q) break;
        }
        if (i >= line.Length) return null;
        var head = line[..i].Split(';');
        var p = new Prop { Name = head[0].ToUpperInvariant(), Value = line[(i + 1)..] };
        foreach (var h in head.Skip(1))
        {
            int eq = h.IndexOf('=');
            if (eq > 0) p.P[h[..eq]] = h[(eq + 1)..].Trim('"');
        }
        return p;
    }

    private static string Unescape(string s) =>
        s.Replace("\\n", "\n").Replace("\\N", "\n").Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\").Trim();

    /// <summary>iCal time → local DateTime.</summary>
    private static bool ParseTime(Prop p, out DateTime local, out bool allDay)
    {
        local = default; allDay = false;
        var v = p.Value.Trim();
        if (v.Length == 8 || (p.P.TryGetValue("VALUE", out var vt) && vt == "DATE"))
        {
            allDay = DateTime.TryParseExact(v[..Math.Min(8, v.Length)], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out local);
            return allDay;
        }
        bool utc = v.EndsWith("Z");
        if (!DateTime.TryParseExact(v.TrimEnd('Z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return false;
        local = ToLocal(t, p.P.TryGetValue("TZID", out var tz) ? tz : null, utc);
        return true;
    }

    private static DateTime ToLocal(DateTime wall, string tzid, bool utc)
    {
        if (utc) return DateTime.SpecifyKind(wall, DateTimeKind.Utc).ToLocalTime();
        var zone = Zone(tzid);
        if (zone == null) return wall;   // floating time
        try { return TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), zone, TimeZoneInfo.Local); }
        catch { return wall; }
    }

    private static readonly Dictionary<string, TimeZoneInfo> Zones = new();
    private static TimeZoneInfo Zone(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (Zones.TryGetValue(id, out var z)) return z;
        try { z = TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch
        {
            try { z = TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win) ? TimeZoneInfo.FindSystemTimeZoneById(win) : null; }
            catch { z = null; }
        }
        return Zones[id] = z;
    }

    private static TimeSpan ParseDuration(string d)
    {
        // P1D, PT1H30M, P1W
        var m = Regex.Match(d, @"P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?");
        int G(int i) => m.Groups[i].Success ? int.Parse(m.Groups[i].Value) : 0;
        return m.Success ? new TimeSpan(G(1) * 7 + G(2), G(3), G(4), G(5)) : TimeSpan.Zero;
    }

    private static readonly string[] Days = { "SU", "MO", "TU", "WE", "TH", "FR", "SA" };

    /// <summary>Occurrences of a repeating event (DAILY / WEEKLY / MONTHLY / YEARLY, the common rules).</summary>
    private static IEnumerable<DateTime> Expand(DateTime firstLocal, string rule, string tzid, bool utc, bool allDay, DateTime to)
    {
        var r = rule.Split(';').Select(x => x.Split('=')).Where(x => x.Length == 2)
                    .ToDictionary(x => x[0].ToUpperInvariant(), x => x[1], StringComparer.OrdinalIgnoreCase);
        string freq = r.GetValueOrDefault("FREQ", "DAILY");
        int interval = int.TryParse(r.GetValueOrDefault("INTERVAL"), out var iv) && iv > 0 ? iv : 1;
        int count = int.TryParse(r.GetValueOrDefault("COUNT"), out var c) ? c : int.MaxValue;
        DateTime until = DateTime.MaxValue;
        if (r.TryGetValue("UNTIL", out var u))
        {
            var up = new Prop { Name = "UNTIL", Value = u };
            if (ParseTime(up, out var ut, out bool uDay)) until = uDay ? ut.AddDays(1).AddTicks(-1) : ut;
        }
        var byDay = r.TryGetValue("BYDAY", out var bd) ? bd.Split(',') : Array.Empty<string>();
        var byMonthDay = r.TryGetValue("BYMONTHDAY", out var bmd) ? bmd.Split(',').Select(int.Parse).ToArray() : Array.Empty<int>();

        // repeat in the event's own wall-clock time so the hour survives DST changes
        DateTime wall0 = firstLocal;
        var zone = Zone(tzid);
        if (!allDay && !utc && zone != null)
            try { wall0 = TimeZoneInfo.ConvertTime(firstLocal, TimeZoneInfo.Local, zone); } catch { }
        DateTime Local(DateTime wall) => allDay ? wall : utc ? wall : zone == null ? wall
            : TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), zone, TimeZoneInfo.Local);

        int n = 0, guard = 0;
        var tod = wall0.TimeOfDay;
        for (int k = 0; guard < 3000; k++)
        {
            IEnumerable<DateTime> batch;
            switch (freq)
            {
                case "WEEKLY":
                    var weekStart = wall0.Date.AddDays(-(((int)wall0.DayOfWeek + 6) % 7)).AddDays(7 * interval * k);   // Monday
                    batch = byDay.Length == 0
                        ? new[] { wall0.AddDays(7 * interval * k) }
                        : byDay.Select(d => Array.IndexOf(Days, d[^2..])).Where(i => i >= 0)
                               .Select(i => weekStart.AddDays((i + 6) % 7) + tod).OrderBy(x => x);
                    break;
                case "MONTHLY":
                    var month = new DateTime(wall0.Year, wall0.Month, 1).AddMonths(interval * k);
                    if (byDay.Length > 0)
                        batch = byDay.Select(d => NthWeekday(month, d)).Where(x => x != null).Select(x => x.Value + tod).OrderBy(x => x);
                    else
                    {
                        var days = byMonthDay.Length > 0 ? byMonthDay : new[] { wall0.Day };
                        int dim = DateTime.DaysInMonth(month.Year, month.Month);
                        batch = days.Select(d => d < 0 ? dim + 1 + d : d).Where(d => d >= 1 && d <= dim)
                                    .Select(d => month.AddDays(d - 1) + tod).OrderBy(x => x);
                    }
                    break;
                case "YEARLY":
                    var y = wall0.Year + interval * k;
                    batch = wall0.Month == 2 && wall0.Day == 29 && !DateTime.IsLeapYear(y)
                        ? Array.Empty<DateTime>() : new[] { new DateTime(y, wall0.Month, wall0.Day) + tod };
                    break;
                default:
                    batch = new[] { wall0.AddDays(interval * k) };
                    break;
            }
            bool past = false;
            foreach (var w in batch)
            {
                guard++;
                if (w < wall0) continue;
                var loc = Local(w);
                if (loc > until || n >= count) yield break;
                if (loc > to) { past = true; break; }
                n++;
                yield return loc;
            }
            if (past) yield break;
            if (k > 2000) yield break;
        }
    }

    private static DateTime? NthWeekday(DateTime month, string spec)
    {
        // "2TU", "-1FR", "MO" (every Monday → first one here)
        int di = Array.IndexOf(Days, spec[^2..]);
        if (di < 0) return null;
        int nth = spec.Length > 2 && int.TryParse(spec[..^2], out var x) ? x : 1;
        int dim = DateTime.DaysInMonth(month.Year, month.Month);
        var hits = Enumerable.Range(0, dim).Select(i => month.AddDays(i)).Where(d => (int)d.DayOfWeek == di).ToList();
        if (hits.Count == 0) return null;
        int idx = nth > 0 ? nth - 1 : hits.Count + nth;
        return idx >= 0 && idx < hits.Count ? hits[idx] : null;
    }
}
