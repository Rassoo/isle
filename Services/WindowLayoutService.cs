using System.Diagnostics;
using System.Runtime.InteropServices;
using Isle.Core;

namespace Isle.Services;

/// <summary>An open app window, for the layout editor.</summary>
public sealed class AppWindow
{
    public IntPtr Handle;
    public string Process = "", Title = "";
    public string Display => string.IsNullOrEmpty(Title) ? Process : Process + " — " + (Title.Length > 40 ? Title[..40] + "…" : Title);
}

/// <summary>
/// Puts app windows where you want them: each rule says "Discord goes to the right third of the DELL".
/// When a window of that app appears, it's moved there once (you can still move it afterwards).
/// </summary>
public sealed class WindowLayoutService
{
    // ---------- layouts: zones as fractions of a monitor's work area ----------
    public static readonly (string Key, string Name, (double X, double Y, double W, double H)[] Zones)[] Layouts =
    {
        ("full", "Full", new[] { (0d, 0d, 1d, 1d) }),
        ("halves", "Halves", new[] { (0d, 0d, .5, 1d), (.5, 0d, .5, 1d) }),
        ("twothirds-left", "⅔ + ⅓", new[] { (0d, 0d, 2 / 3d, 1d), (2 / 3d, 0d, 1 / 3d, 1d) }),
        ("twothirds-right", "⅓ + ⅔", new[] { (0d, 0d, 1 / 3d, 1d), (1 / 3d, 0d, 2 / 3d, 1d) }),
        ("thirds", "Thirds", new[] { (0d, 0d, 1 / 3d, 1d), (1 / 3d, 0d, 1 / 3d, 1d), (2 / 3d, 0d, 1 / 3d, 1d) }),
        ("wide-centre", "¼ + ½ + ¼", new[] { (0d, 0d, .25, 1d), (.25, 0d, .5, 1d), (.75, 0d, .25, 1d) }),
        ("main-stack", "Big + 2", new[] { (0d, 0d, .5, 1d), (.5, 0d, .5, .5), (.5, .5, .5, .5) }),
        ("stack-main", "2 + Big", new[] { (0d, 0d, .5, .5), (0d, .5, .5, .5), (.5, 0d, .5, 1d) }),
        ("quarters", "Quarters", new[] { (0d, 0d, .5, .5), (.5, 0d, .5, .5), (0d, .5, .5, .5), (.5, .5, .5, .5) }),
        ("rows", "Top + bottom", new[] { (0d, 0d, 1d, .5), (0d, .5, 1d, .5) }),
    };

    private readonly HashSet<IntPtr> _placed = new();

    // ---------- Win32 ----------
    private delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int n);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int idx);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }

    private static readonly string[] Skip = { "explorer", "isle", "textinputhost", "applicationframehost", "shellexperiencehost", "searchhost", "startmenuexperiencehost", "systemsettings", "lockapp", "nvidia overlay", "steamwebhelper" };

    /// <summary>Normal app windows that are open now.</summary>
    public static List<AppWindow> OpenWindows()
    {
        var list = new List<AppWindow>();
        var names = new Dictionary<uint, string>();
        EnumWindows((h, _) =>
        {
            try
            {
                if (!IsWindowVisible(h) || GetWindow(h, 4 /*GW_OWNER*/) != IntPtr.Zero) return true;
                int ex = GetWindowLong(h, -20);
                if ((ex & 0x80) != 0 /*TOOLWINDOW*/ || (ex & 0x08000000) != 0 /*NOACTIVATE*/) return true;
                if (DwmGetWindowAttribute(h, 14 /*CLOAKED*/, out int cloaked, 4) == 0 && cloaked != 0) return true;
                int len = GetWindowTextLength(h);
                if (len == 0) return true;
                var sb = new System.Text.StringBuilder(len + 1);
                GetWindowText(h, sb, sb.Capacity);
                GetWindowThreadProcessId(h, out uint pid);
                if (!names.TryGetValue(pid, out var proc))
                {
                    try { proc = Process.GetProcessById((int)pid).ProcessName; } catch { proc = ""; }
                    names[pid] = proc;
                }
                if (proc.Length == 0 || Skip.Contains(proc.ToLowerInvariant())) return true;
                list.Add(new AppWindow { Handle = h, Process = proc, Title = sb.ToString() });
            }
            catch { }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static (double X, double Y, double W, double H) ZoneOf(string layout, int zone)
    {
        var l = Layouts.FirstOrDefault(x => x.Key == layout);
        return l.Zones != null && zone >= 0 && zone < l.Zones.Length ? l.Zones[zone] : (0, 0, 1, 1);
    }

    /// <summary>Moves every rule's window into place. <paramref name="onlyNew"/>: only windows not placed before.</summary>
    public int Arrange(IEnumerable<WindowRule> rules, bool onlyNew)
    {
        var ruleList = rules?.Where(r => !string.IsNullOrEmpty(r.Process)).ToList() ?? new();
        if (ruleList.Count == 0) return 0;
        var mons = Native.Monitors();
        int moved = 0;
        var open = OpenWindows();
        _placed.RemoveWhere(h => !open.Any(o => o.Handle == h));
        foreach (var w in open)
        {
            var rule = ruleList.FirstOrDefault(r => string.Equals(r.Process, w.Process, StringComparison.OrdinalIgnoreCase));
            if (rule == null) continue;
            if (onlyNew && _placed.Contains(w.Handle)) continue;
            if (IsIconic(w.Handle)) continue;          // waiting in the taskbar: place it when it's shown
            var mon = mons.FirstOrDefault(m => m.Name == rule.Monitor) ?? mons.FirstOrDefault(m => m.Primary) ?? mons.FirstOrDefault();
            if (mon == null) continue;
            if (Place(w.Handle, mon, rule)) moved++;
            _placed.Add(w.Handle);
        }
        return moved;
    }

    private static bool Place(IntPtr h, Native.MonitorInfo mon, WindowRule r)
    {
        int ax = mon.Left, ay = mon.WorkTop, aw = mon.Right - mon.Left, ah = mon.WorkBottom - mon.WorkTop;
        int x = ax + (int)Math.Round(r.X * aw), y = ay + (int)Math.Round(r.Y * ah);
        int w = (int)Math.Round(r.W * aw), hgt = (int)Math.Round(r.H * ah);
        if (IsZoomed(h)) ShowWindow(h, 9 /*SW_RESTORE*/);
        const uint flags = 0x0004 /*NOZORDER*/ | 0x0010 /*NOACTIVATE*/;

        // 1. move it onto the target monitor first: if that monitor has another scaling (125 % vs 100 %),
        //    the app resizes itself for it, and setting the size before that would be undone
        SetWindowPos(h, IntPtr.Zero, x, y, 0, 0, flags | 0x0001 /*NOSIZE*/);
        Thread.Sleep(120);

        // 2. now the exact size, then check and correct once more (Electron apps like Spotify and Discord settle late)
        bool ok = false;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var (fx, fy, fw, fh) = WithFrame(h, x, y, w, hgt);
            ok = SetWindowPos(h, IntPtr.Zero, fx, fy, fw, fh, flags);
            Thread.Sleep(attempt == 0 ? 150 : 250);
            if (VisibleRect(h, out var vr) && Math.Abs(vr.L - x) <= 2 && Math.Abs(vr.T - y) <= 2 && Math.Abs(vr.R - (x + w)) <= 2 && Math.Abs(vr.B - (y + hgt)) <= 2)
                break;
        }
        return ok;
    }

    /// <summary>Windows have an invisible resize border: grow the rectangle so the visible frame fits exactly.</summary>
    private static (int X, int Y, int W, int H) WithFrame(IntPtr h, int x, int y, int w, int hgt)
    {
        if (GetWindowRect(h, out var wr) && DwmGetWindowAttribute(h, 9 /*EXTENDED_FRAME_BOUNDS*/, out RECT fr, Marshal.SizeOf<RECT>()) == 0)
        {
            int l = fr.L - wr.L, t = fr.T - wr.T, rr = wr.R - fr.R, b = wr.B - fr.B;
            if (l is >= 0 and < 20 && t is >= 0 and < 20 && rr is >= 0 and < 20 && b is >= 0 and < 20)
                return (x - l, y - t, w + l + rr, hgt + t + b);
        }
        return (x, y, w, hgt);
    }

    private static bool VisibleRect(IntPtr h, out RECT r)
    {
        if (DwmGetWindowAttribute(h, 9, out r, Marshal.SizeOf<RECT>()) == 0) return true;
        return GetWindowRect(h, out r);
    }

    /// <summary>Rules from where the open windows are right now ("remember my layout").</summary>
    public static List<WindowRule> Snapshot()
    {
        var mons = Native.Monitors();
        var rules = new List<WindowRule>();
        foreach (var w in OpenWindows())
        {
            if (IsIconic(w.Handle) || rules.Any(r => string.Equals(r.Process, w.Process, StringComparison.OrdinalIgnoreCase))) continue;
            if (!GetWindowRect(w.Handle, out var wr)) continue;
            if (DwmGetWindowAttribute(w.Handle, 9, out RECT fr, Marshal.SizeOf<RECT>()) == 0) wr = fr;
            int cx = (wr.L + wr.R) / 2, cy = (wr.T + wr.B) / 2;
            var mon = mons.FirstOrDefault(m => cx >= m.Left && cx < m.Right && cy >= m.Top && cy < m.Bottom) ?? mons.FirstOrDefault();
            if (mon == null) continue;
            double aw = mon.Right - mon.Left, ah = mon.WorkBottom - mon.WorkTop;
            rules.Add(new WindowRule
            {
                Process = w.Process, Title = Friendly(w.Process), Monitor = mon.Name,
                X = Math.Clamp((wr.L - mon.Left) / aw, 0, 1), Y = Math.Clamp((wr.T - mon.WorkTop) / ah, 0, 1),
                W = Math.Clamp((wr.R - wr.L) / aw, 0.05, 1), H = Math.Clamp((wr.B - wr.T) / ah, 0.05, 1)
            });
        }
        return rules;
    }

    public static string Friendly(string process) =>
        string.IsNullOrEmpty(process) ? "" : char.ToUpper(process[0]) + process[1..];
}
