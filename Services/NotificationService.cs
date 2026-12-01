using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

namespace Isle.Services;

/// <summary>One Windows notification, as Isle shows it.</summary>
public sealed class IncomingNotification
{
    public long Id;
    public string AppId, App, Title, Body, ImagePath;
    public bool IsCall;
    /// <summary>The banner's own buttons: label, what it sends to the app, how.</summary>
    public List<(string Label, string Args, string Type)> Actions = new();
    public DateTime Arrived;
}

/// <summary>
/// Windows keeps every toast (Telegram, Discord, Outlook, WhatsApp…) in a small SQLite database in the user's profile.
/// Isle reads new rows from it every second — read-only, nothing is changed or sent anywhere. The listener API Windows
/// offers for this works only for Store-packaged apps, so this is the way an ordinary .exe can see notifications.
/// Uses winsqlite3.dll, which ships with Windows, so no extra library.
/// </summary>
public sealed class NotificationService : IDisposable
{
    public event Action<IncomingNotification> Arrived;
    public string LastError { get; private set; }
    public bool Working { get; private set; }

    private readonly string _db = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                              "Microsoft", "Windows", "Notifications", "wpndatabase.db");
    private System.Threading.Timer _timer;
    private (long, long, long, long) _stamp;
    private int _skips;
    private long _lastId = -1;
    private int _busy;

    public void Start()
    {
        if (_timer != null) return;
        _timer = new System.Threading.Timer(_ => Poll(), null, 500, 1000);
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        _lastId = -1;
    }

    public void Dispose() => Stop();

    private void Poll()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            if (!File.Exists(_db)) { LastError = "no notification database"; return; }
            // nothing written to the database since the last look: no need to open it (checked every second)
            var wal = new FileInfo(_db + "-wal");
            var main = new FileInfo(_db);
            var stamp = (main.LastWriteTimeUtc.Ticks, main.Length, wal.Exists ? wal.LastWriteTimeUtc.Ticks : 0, wal.Exists ? wal.Length : 0);
            if (_lastId >= 0 && stamp == _stamp && ++_skips < 10) return;      // still a real look every 10 s, just in case
            _stamp = stamp; _skips = 0;
            var rows = Read(_lastId);
            Working = true;
            LastError = null;
            if (_lastId < 0)
            {
                // first look: remember where we are, don't replay old notifications
                _lastId = rows.Count > 0 ? rows.Max(r => r.Id) : 0;
                return;
            }
            foreach (var r in rows.OrderBy(r => r.Id))
            {
                _lastId = Math.Max(_lastId, r.Id);
                if ((DateTime.Now - r.Arrived).TotalMinutes > 2) continue;      // a late sync, not a fresh one
                Arrived?.Invoke(r);
            }
        }
        catch (Exception ex) { LastError = ex.Message; Working = false; }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    private List<IncomingNotification> Read(long after)
    {
        var list = new List<IncomingNotification>();
        IntPtr db = IntPtr.Zero, st = IntPtr.Zero;
        try
        {
            int rc = sqlite3_open_v2(Utf8(_db), out db, SQLITE_OPEN_READONLY, IntPtr.Zero);
            if (rc != 0) throw new IOException("open " + rc);
            sqlite3_busy_timeout(db, 300);
            string sql = after < 0
                ? "SELECT n.Id, h.PrimaryId, n.Payload, n.ArrivalTime FROM Notification n JOIN NotificationHandler h ON n.HandlerId = h.RecordId WHERE n.Type = 'toast' ORDER BY n.Id DESC LIMIT 1"
                : "SELECT n.Id, h.PrimaryId, n.Payload, n.ArrivalTime FROM Notification n JOIN NotificationHandler h ON n.HandlerId = h.RecordId WHERE n.Type = 'toast' AND n.Id > " + after + " ORDER BY n.Id LIMIT 20";
            rc = sqlite3_prepare_v2(db, Utf8(sql), -1, out st, IntPtr.Zero);
            if (rc != 0) throw new IOException("prepare " + rc + " " + Marshal.PtrToStringUTF8(sqlite3_errmsg(db)));
            while (sqlite3_step(st) == SQLITE_ROW)
            {
                long id = sqlite3_column_int64(st, 0);
                string app = Marshal.PtrToStringUTF8(sqlite3_column_text(st, 1)) ?? "";
                int n = sqlite3_column_bytes(st, 2);
                var blob = new byte[Math.Max(0, n)];
                if (n > 0) Marshal.Copy(sqlite3_column_blob(st, 2), blob, 0, n);
                long ft = sqlite3_column_int64(st, 3);
                DateTime at;
                try { at = ft > 0 ? DateTime.FromFileTimeUtc(ft).ToLocalTime() : DateTime.Now; } catch { at = DateTime.Now; }
                var note = Parse(id, app, blob, at);
                if (note != null) list.Add(note);
            }
        }
        finally
        {
            if (st != IntPtr.Zero) sqlite3_finalize(st);
            if (db != IntPtr.Zero) sqlite3_close(db);
        }
        return list;
    }

    private static IncomingNotification Parse(long id, string appId, byte[] payload, DateTime at)
    {
        var note = new IncomingNotification { Id = id, AppId = appId, App = MediaService.FriendlyName(appId), Arrived = at };
        try
        {
            var xml = Encoding.UTF8.GetString(payload).TrimEnd('\0');
            var x = XDocument.Parse(xml);
            // a ringing call: Windows' "incomingCall" kind of toast, or the usual words for it
            string scenario = (string)x.Root?.Attribute("scenario") ?? "";
            var binding = x.Descendants("binding").FirstOrDefault();
            var texts = (binding ?? x.Root)!.Descendants("text").Select(t => t.Value.Trim()).Where(t => t.Length > 0).ToList();
            note.Title = texts.FirstOrDefault() ?? note.App;
            note.Body = string.Join(" · ", texts.Skip(1));
            foreach (var a in x.Descendants("action"))
            {
                var label = (string)a.Attribute("content");
                if (string.IsNullOrWhiteSpace(label) || (string)a.Attribute("placement") == "contextMenu") continue;
                note.Actions.Add((label, (string)a.Attribute("arguments") ?? "", (string)a.Attribute("activationType") ?? "foreground"));
            }
            var all = (note.Title + " " + note.Body).ToLowerInvariant();
            note.IsCall = scenario.Equals("incomingCall", StringComparison.OrdinalIgnoreCase)
                          || new[] { "incoming call", "is calling", "calling you", "incoming video call", "входящий звонок", "звонит", "вхідний дзвінок", "дзвонить", "appel entrant", "vous appelle" }.Any(all.Contains);
            // the sender's picture: appLogoOverride (Telegram, WhatsApp, Teams) or the first image, when it's a local file
            var img = x.Descendants("image").OrderByDescending(i => (string)i.Attribute("placement") == "appLogoOverride").FirstOrDefault();
            var src = (string)img?.Attribute("src");
            if (!string.IsNullOrEmpty(src))
            {
                if (src.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) src = Uri.UnescapeDataString(new Uri(src).LocalPath);
                if (Path.IsPathRooted(src) && File.Exists(src)) note.ImagePath = src;
            }
        }
        catch { note.Title ??= note.App; }
        return string.IsNullOrWhiteSpace(note.Title) && string.IsNullOrWhiteSpace(note.Body) ? null : note;
    }

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s + "\0");

    private const int SQLITE_OPEN_READONLY = 0x1, SQLITE_ROW = 100;
    private const string Lib = "winsqlite3.dll";
    [DllImport(Lib)] private static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Lib)] private static extern int sqlite3_close(IntPtr db);
    [DllImport(Lib)] private static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Lib)] private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int nBytes, out IntPtr stmt, IntPtr tail);
    [DllImport(Lib)] private static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Lib)] private static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport(Lib)] private static extern long sqlite3_column_int64(IntPtr stmt, int col);
    [DllImport(Lib)] private static extern IntPtr sqlite3_column_text(IntPtr stmt, int col);
    [DllImport(Lib)] private static extern IntPtr sqlite3_column_blob(IntPtr stmt, int col);
    [DllImport(Lib)] private static extern int sqlite3_column_bytes(IntPtr stmt, int col);
    [DllImport(Lib)] private static extern IntPtr sqlite3_errmsg(IntPtr db);
}
