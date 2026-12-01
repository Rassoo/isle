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
    private static readonly string[] PartialExt = { ".crdownload", ".part", ".partial", ".download", ".opdownload" };
    private readonly FileSystemWatcher _w;
    private readonly object _lock = new();
    private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);

    public string Folder { get; }
    public event Action<string> Completed;   // full path of finished file
    public event Action ActiveChanged;
    /// <summary>File-name filter: return true to ignore a download (checked on the final name).</summary>
    public Func<string, bool> Ignore { get; set; } = _ => false;

    public DownloadsService(string folder = null)
    {
        Folder = string.IsNullOrWhiteSpace(folder) ? GetDownloadsFolder() : folder;
        if (!Directory.Exists(Folder)) return;

        _w = new FileSystemWatcher(Folder) { IncludeSubdirectories = false, EnableRaisingEvents = true };
        _w.Created += (_, e) => { if (IsPartial(e.FullPath)) { lock (_lock) _active.Add(e.FullPath); ActiveChanged?.Invoke(); } };
        _w.Deleted += (_, e) => { bool removed; lock (_lock) removed = _active.Remove(e.FullPath); if (removed) ActiveChanged?.Invoke(); };
        _w.Renamed += (_, e) =>
        {
            bool wasPartial = IsPartial(e.OldFullPath), isPartial = IsPartial(e.FullPath);
            lock (_lock) { _active.Remove(e.OldFullPath); if (isPartial) _active.Add(e.FullPath); }
            ActiveChanged?.Invoke();
            if (wasPartial && !isPartial && !Ignore(Path.GetFileName(e.FullPath))) Completed?.Invoke(e.FullPath);
        };
    }

    /// <summary>Currently downloading file (display name, bytes so far) or null.</summary>
    public (string Name, long Bytes, int Count)? Current()
    {
        string[] items;
        lock (_lock) items = _active.ToArray();
        foreach (var p in items)
        {
            try
            {
                var fi = new FileInfo(p);
                if (!fi.Exists) { lock (_lock) _active.Remove(p); continue; }
                string name = Path.GetFileNameWithoutExtension(p);
                if (Ignore(name)) continue;
                if (name.StartsWith("Unconfirmed ", StringComparison.OrdinalIgnoreCase)) name = "Download";
                return (name, fi.Length, items.Length);
            }
            catch { }
        }
        return null;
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

    public void Dispose() => _w?.Dispose();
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
