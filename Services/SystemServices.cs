using System.Runtime.InteropServices;
using Microsoft.Win32;
using Isle.Core;

namespace Isle.Services;

public static class Battery
{
    /// <summary>Returns (percent, charging) or null on desktops without a battery.</summary>
    public static (int Percent, bool Charging)? Read()
    {
        if (!Native.GetSystemPowerStatus(out var s)) return null;
        if (s.BatteryFlag == 128 || s.BatteryFlag == 255 || s.BatteryLifePercent > 100) return null; // no battery / unknown
        return (s.BatteryLifePercent, s.ACLineStatus == 1);
    }
}

/// <summary>Detects whether any app is currently using the microphone or camera,
/// using the same registry data that drives Windows' own privacy indicator.
/// Stale entries (app crashed / closed before the last reboot) are filtered out.</summary>
public static class Privacy
{
    private const string Root = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\";

    public static List<string> MicUsers() => Users("microphone");
    public static List<string> CameraUsers() => Users("webcam");

    private static List<string> Users(string capability)
    {
        var found = new List<string>();
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(Root + capability);
            if (k != null) Scan(k, false, found);
        }
        catch { }
        return found;
    }

    private static void Scan(RegistryKey k, bool nonPackaged, List<string> found)
    {
        var boot = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        foreach (var name in k.GetSubKeyNames())
        {
            using var sub = k.OpenSubKey(name);
            if (sub == null) continue;
            if (name == "NonPackaged") { Scan(sub, true, found); continue; }

            if (sub.GetValue("LastUsedTimeStop") is not long stop || stop != 0) continue;
            if (sub.GetValue("LastUsedTimeStart") is not long start || start <= 0) continue;

            DateTime startedUtc;
            try { startedUtc = DateTime.FromFileTimeUtc(start); } catch { continue; }
            if (startedUtc < boot) continue; // left over from before this boot

            if (nonPackaged)
            {
                // Key is the exe path with '\' replaced by '#': make sure that process is actually running.
                var exe = Path.GetFileNameWithoutExtension(name.Replace('#', '\\'));
                bool running = false;
                try
                {
                    var procs = System.Diagnostics.Process.GetProcessesByName(exe);
                    running = procs.Length > 0;
                    foreach (var p in procs) p.Dispose();
                }
                catch { }
                if (!running) continue;
                found.Add(exe);
            }
            else
            {
                found.Add(name.Split('_')[0]);
            }
        }
    }
}

/// <summary>Watches the Downloads folder for browser downloads (.crdownload / .part …).</summary>
public class DownloadsService : IDisposable
{
    // browsers, download managers and torrent clients mark unfinished files with these
    private static readonly string[] PartialExt = { ".crdownload", ".part", ".partial", ".download", ".opdownload", ".!ut", ".!bt", ".!qb", ".bc!", ".aria2", ".tmp-dl" };
    private readonly List<FileSystemWatcher> _w = new();
    private readonly object _lock = new();
    private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);
    // files in extra folders that keep growing (torrents that write without a special extension)
    private readonly Dictionary<string, (long Size, DateTime At, DateTime Since)> _growing = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Threading.Timer _steamTimer;
    private SteamDownload _steam;
    private readonly Dictionary<string, (long Done, long Total)> _steamLast = new();

    public string Folder { get; }
    public event Action<string> Completed;          // full path of a finished file
    public event Action<string> SteamFinished;      // game name
    public event Action ActiveChanged;
    /// <summary>File-name filter: return true to ignore a download (checked on the final name).</summary>
    public Func<string, bool> Ignore { get; set; } = _ => false;

    public DownloadsService(string folder = null, IEnumerable<string> extra = null, bool steam = false)
    {
        Folder = string.IsNullOrWhiteSpace(folder) ? GetDownloadsFolder() : folder;
        Watch(Folder, false);
        foreach (var f in extra ?? Enumerable.Empty<string>())
            if (!string.Equals(f, Folder, StringComparison.OrdinalIgnoreCase)) Watch(f, true);
        if (steam) _steamTimer = new System.Threading.Timer(_ => PollSteam(), null, 2000, 3000);
    }

    private void Watch(string folder, bool deep)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;
        try
        {
            var w = new FileSystemWatcher(folder) { IncludeSubdirectories = deep, EnableRaisingEvents = true, InternalBufferSize = 64 * 1024 };
            w.Created += (_, e) => { if (IsPartial(e.FullPath)) { lock (_lock) _active.Add(e.FullPath); ActiveChanged?.Invoke(); } };
            w.Deleted += (_, e) => { bool removed; lock (_lock) { removed = _active.Remove(e.FullPath); _growing.Remove(e.FullPath); } if (removed) ActiveChanged?.Invoke(); };
            w.Renamed += (_, e) =>
            {
                bool wasPartial = IsPartial(e.OldFullPath), isPartial = IsPartial(e.FullPath);
                lock (_lock) { _active.Remove(e.OldFullPath); _growing.Remove(e.OldFullPath); if (isPartial) _active.Add(e.FullPath); }
                ActiveChanged?.Invoke();
                if (wasPartial && !isPartial && !Ignore(Path.GetFileName(e.FullPath))) Completed?.Invoke(e.FullPath);
            };
            if (deep)
            {
                w.NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite;
                w.Changed += (_, e) =>
                {
                    if (IsPartial(e.FullPath)) { lock (_lock) _active.Add(e.FullPath); return; }
                    try
                    {
                        var fi = new FileInfo(e.FullPath);
                        if (!fi.Exists || fi.Length < 1_000_000) return;      // only real downloads
                        lock (_lock)
                        {
                            var now = DateTime.Now;
                            _growing[e.FullPath] = _growing.TryGetValue(e.FullPath, out var g) ? (fi.Length, now, g.Since) : (fi.Length, now, now);
                        }
                    }
                    catch { }
                };
            }
            _w.Add(w);
        }
        catch { }
    }

    /// <summary>Currently downloading: display name, bytes so far, total (0 = unknown), how many, where from.</summary>
    public (string Name, long Bytes, int Count, long Total, string Source)? Current()
    {
        var steam = _steam;
        string[] items;
        (string Path, long Size)[] grow;
        lock (_lock)
        {
            items = _active.ToArray();
            var cutoff = DateTime.Now.AddSeconds(-6);
            foreach (var k in _growing.Where(g => g.Value.At < DateTime.Now.AddMinutes(-2)).Select(g => g.Key).ToList()) _growing.Remove(k);
            grow = _growing.Where(g => g.Value.At > cutoff && (g.Value.At - g.Value.Since).TotalSeconds > 3).Select(g => (g.Key, g.Value.Size)).ToArray();
        }
        int count = items.Length + grow.Length + (steam != null ? 1 : 0);
        if (steam != null) return (steam.Name, steam.Done, count, steam.Total, "Steam");
        foreach (var p in items)
        {
            try
            {
                var fi = new FileInfo(p);
                if (!fi.Exists) { lock (_lock) _active.Remove(p); continue; }
                string name = Path.GetFileNameWithoutExtension(p);
                if (Ignore(name)) continue;
                if (name.StartsWith("Unconfirmed ", StringComparison.OrdinalIgnoreCase)) name = "Download";
                return (name, fi.Length, count, 0, "");
            }
            catch { }
        }
        foreach (var (p, size) in grow)
        {
            var name = Path.GetFileName(p);
            if (Ignore(name)) continue;
            return (name, size, count, 0, "");
        }
        return null;
    }

    // ---------------- Steam: progress from the game manifests ----------------

    private sealed class SteamDownload { public string Name; public long Done, Total; }

    private static List<string> _steamLibs;

    private static List<string> SteamLibraries()
    {
        if (_steamLibs != null) return _steamLibs;
        var libs = new List<string>();
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            var root = (k?.GetValue("SteamPath") as string)?.Replace('/', '\\');
            if (!string.IsNullOrEmpty(root))
            {
                libs.Add(Path.Combine(root, "steamapps"));
                var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                        libs.Add(Path.Combine(m.Groups[1].Value.Replace("\\\\", "\\"), "steamapps"));
            }
        }
        catch { }
        return _steamLibs = libs.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).ToList();
    }

    private int _steamBusy;

    private void PollSteam()
    {
        // the timer doesn't wait for a slow disk: skip a tick instead of running twice at once
        if (Interlocked.Exchange(ref _steamBusy, 1) == 1) return;
        try { PollSteamCore(); } finally { Interlocked.Exchange(ref _steamBusy, 0); }
    }

    private void PollSteamCore()
    {
        SteamDownload best = null;
        try
        {
            foreach (var lib in SteamLibraries())
                foreach (var f in Directory.EnumerateFiles(lib, "appmanifest_*.acf"))
                {
                    var fi = new FileInfo(f);
                    if (fi.LastWriteTime < DateTime.Now.AddMinutes(-10)) continue;      // only games touched lately
                    var t = File.ReadAllText(f);
                    string V(string key) { var m = System.Text.RegularExpressions.Regex.Match(t, "\"" + key + "\"\\s+\"([^\"]*)\""); return m.Success ? m.Groups[1].Value : ""; }
                    long.TryParse(V("BytesToDownload"), out var total);
                    long.TryParse(V("BytesDownloaded"), out var done);
                    int.TryParse(V("StateFlags"), out var flags);
                    var name = V("name");
                    bool running = (flags & 1024) != 0;      // "update running" (queued or paused games don't count)
                    if (total > 0 && done < total && running)
                    {
                        if (best == null || done > 0) best = new SteamDownload { Name = name, Done = done, Total = total };
                        _steamLast[name] = (done, total);
                    }
                    else if (_steamLast.TryGetValue(name, out var last) && (flags & 4) != 0 && (flags & 1024) == 0)
                    {
                        _steamLast.Remove(name);
                        SteamFinished?.Invoke(name);
                    }
                }
        }
        catch { }
        bool changed = (best == null) != (_steam == null);
        _steam = best;
        if (changed || best != null) ActiveChanged?.Invoke();
    }

    private static bool IsPartial(string p) =>
        PartialExt.Any(x => p.EndsWith(x, StringComparison.OrdinalIgnoreCase));

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token, out IntPtr path);

    public static string GetDownloadsFolder()
    {
        try
        {
            if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out var ptr) == 0)
            {
                string s = Marshal.PtrToStringUni(ptr);
                Marshal.FreeCoTaskMem(ptr);
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    public void Dispose()
    {
        foreach (var w in _w) w.Dispose();
        _steamTimer?.Dispose();
    }
}

public class IsleTimer : System.ComponentModel.INotifyPropertyChanged
{
    public bool Paused { get; private set; }
    private TimeSpan _pausedLeft;
    public void Pause() { if (Paused) return; _pausedLeft = End - DateTime.Now; Paused = true; Notify(); }
    public void Resume() { if (!Paused) return; End = DateTime.Now + _pausedLeft; Paused = false; Notify(); }
    public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
    public void Notify() => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(LeftText)));

    public string Label { get; set; }
    public DateTime End { get; set; }
    public TimeSpan Total { get; set; }
    public double Fraction => Total.TotalSeconds <= 0 ? 0 : Math.Clamp(Left.TotalSeconds / Total.TotalSeconds, 0, 1);
    public TimeSpan Left => Paused ? _pausedLeft : End - DateTime.Now < TimeSpan.Zero ? TimeSpan.Zero : End - DateTime.Now;
    public string LeftText => Left.TotalHours >= 1 ? Left.ToString(@"h\:mm\:ss") : Left.ToString(@"mm\:ss");
}

public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static void Set(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (k == null) return;
            if (on) k.SetValue("Isle", $"\"{Environment.ProcessPath}\"");
            else k.DeleteValue("Isle", false);
        }
        catch { }
    }
}
