using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Isle.Core;

/// <summary>
/// Smooth mouse between screens of different sizes. Windows moves the pointer pixel for pixel, so going from a tall
/// screen to a short one it jumps (or gets stuck at the edge where the other screen ends). Isle maps the crossing by
/// proportion instead: leaving the left screen at 70 % of its height, you arrive at 70 % of the right one — top edge to
/// top edge, bottom to bottom, and no dead zones.
/// </summary>
public sealed class MouseBridge : IDisposable
{
    private IntPtr _hook;
    private readonly LowLevelMouseProc _proc;          // kept alive: Windows calls it
    private List<Native.MonitorInfo> _mons = new();
    private DateTime _monsAt;
    private long _monsTick;
    private POINT _last;
    private bool _haveLast;

    public MouseBridge() => _proc = Hook;

    public bool Running => _hook != IntPtr.Zero;

    private Thread _thread;
    private uint _threadId;

    /// <summary>
    /// The hook lives on its own thread with its own message loop: Windows waits for the hook on every mouse move,
    /// so it must never sit behind Isle's busy UI thread.
    /// </summary>
    public void Start()
    {
        if (_thread != null) return;
        Refresh();
        var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            using (var me = Process.GetCurrentProcess())
                _hook = SetWindowsHookEx(14 /*WH_MOUSE_LL*/, _proc, GetModuleHandle(me.MainModule?.ModuleName), 0);
            // Raw mouse movement too. Where a smaller screen ends, Windows keeps the pointer at the edge and the hook
            // never sees it "leave" — but the mouse still reports the push. That push is what crosses the gap.
            _sink = CreateWindowEx(0, "Message", null, 0, 0, 0, 0, 0, new IntPtr(-3) /*HWND_MESSAGE*/, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_sink != IntPtr.Zero)
            {
                var dev = new RAWINPUTDEVICE { usUsagePage = 1, usUsage = 2, dwFlags = 0x100 /*RIDEV_INPUTSINK*/, hwndTarget = _sink };
                RegisterRawInputDevices(new[] { dev }, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            }
            ready.Set();
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == 0x00FF /*WM_INPUT*/) { try { OnRaw(msg.lParam); } catch { } }
                TranslateMessage(ref msg); DispatchMessage(ref msg);
            }
            if (_sink != IntPtr.Zero) DestroyWindow(_sink);
            _sink = IntPtr.Zero;
            if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }) { IsBackground = true, Name = "Isle mouse bridge", Priority = ThreadPriority.Highest };
        _thread.Start();
        ready.Wait(2000);
    }

    public void Refresh()
    {
        _mons = Native.Monitors();      // replaced as a whole: the hook thread only ever reads it
        _lastMon = null;
        _monsAt = DateTime.Now;
    }

    public void Dispose()
    {
        if (_threadId != 0) PostThreadMessage(_threadId, 0x0012 /*WM_QUIT*/, IntPtr.Zero, IntPtr.Zero);
        _thread = null;
        _threadId = 0;
    }

    // runs on every mouse move (up to 8000 times a second with a gaming mouse): no LINQ, no allocations
    private Native.MonitorInfo At(int x, int y)
    {
        var mons = _mons;
        for (int i = 0; i < mons.Count; i++)
        {
            var m = mons[i];
            if (x >= m.Left && x < m.Right && y >= m.Top && y < m.Bottom) return m;
        }
        return null;
    }

    private Native.MonitorInfo _lastMon;
    private IntPtr _sink;
    private readonly byte[] _raw = new byte[64];
    private int _pushX, _pushY;

    /// <summary>
    /// One raw mouse movement. If the pointer sits on an edge where Windows won't let it through (no screen right there,
    /// but there is one further along that side) and the mouse keeps pushing that way, take it across by proportion.
    /// </summary>
    private void OnRaw(IntPtr hRaw)
    {
        if (_mons.Count < 2) return;
        uint size = (uint)_raw.Length;
        if (GetRawInputData(hRaw, 0x10000003 /*RID_INPUT*/, _raw, ref size, (uint)(8 + IntPtr.Size * 2)) == unchecked((uint)-1)) return;
        if (BitConverter.ToUInt32(_raw, 0) != 0) return;                 // not a mouse
        int hdr = 8 + IntPtr.Size * 2;
        if ((BitConverter.ToUInt16(_raw, hdr) & 1) != 0) return;         // absolute (tablet, remote desktop): not a push
        int dx = BitConverter.ToInt32(_raw, hdr + 12), dy = BitConverter.ToInt32(_raw, hdr + 16);
        if (dx == 0 && dy == 0) return;
        if (!GetCursorPos(out var c)) return;
        var a = At(c.X, c.Y);
        if (a == null) return;
        // how far the mouse pushed beyond the edge it's resting on (resets as soon as it moves away)
        _pushX = dx > 0 && c.X >= a.Right - 1 ? Math.Max(0, _pushX) + dx : dx < 0 && c.X <= a.Left ? Math.Min(0, _pushX) + dx : 0;
        _pushY = dy > 0 && c.Y >= a.Bottom - 1 ? Math.Max(0, _pushY) + dy : dy < 0 && c.Y <= a.Top ? Math.Min(0, _pushY) + dy : 0;
        POINT beyond;
        if (Math.Abs(_pushX) >= 4) beyond = new POINT { X = _pushX > 0 ? a.Right : a.Left - 1, Y = c.Y };
        else if (Math.Abs(_pushY) >= 4) beyond = new POINT { X = c.X, Y = _pushY > 0 ? a.Bottom : a.Top - 1 };
        else return;
        _pushX = _pushY = 0;
        if (At(beyond.X, beyond.Y) != null) return;                      // a screen right there: Windows crosses by itself
        if (!Bridge(a, beyond, out var dest)) return;                     // nothing on that side at all
        SetCursorPos(dest.X, dest.Y);
        _last = dest; _haveLast = true;
        _lastMon = At(dest.X, dest.Y);
    }

    private IntPtr Hook(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code >= 0 && wParam == (IntPtr)0x0200)                // WM_MOUSEMOVE
            {
                // read the three numbers straight from the hook data (no struct copy per move)
                int px = Marshal.ReadInt32(lParam, 0), py = Marshal.ReadInt32(lParam, 4), flags = Marshal.ReadInt32(lParam, 12);
                var h = new MSLLHOOKSTRUCT { pt = new POINT { X = px, Y = py }, flags = (uint)flags };
                if ((flags & 1) == 0 && _mons.Count > 1)               // not from SetCursorPos / another program
                {
                    // still inside the same screen: nothing to do — the common case, kept as cheap as possible
                    var lm = _lastMon;
                    if (lm != null && px >= lm.Left && px < lm.Right && py >= lm.Top && py < lm.Bottom) { _last.X = px; _last.Y = py; return CallNextHookEx(_hook, code, wParam, lParam); }
                    if (Environment.TickCount64 - _monsTick > 5000) { Refresh(); _monsTick = Environment.TickCount64; }
                    if (!_haveLast) { GetCursorPos(out _last); _haveLast = true; }
                    var from = At(_last.X, _last.Y);
                    var to = At(h.pt.X, h.pt.Y);
                    _lastMon = to;
                    if (from != null && to != from && Bridge(from, h.pt, out var dest))
                    {
                        SetCursorPos(dest.X, dest.Y);
                        _last = dest;
                        _lastMon = At(dest.X, dest.Y);
                        return (IntPtr)1;                                 // swallow Windows' own (jumpy) move
                    }
                    _last = to != null ? h.pt : _last;
                }
            }
        }
        catch { }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    /// <summary>The pointer left <paramref name="a"/>: find the screen on that side and the proportional point on it.</summary>
    private bool Bridge(Native.MonitorInfo a, POINT p, out POINT dest)
    {
        dest = p;
        const int tol = 8;
        if (p.X >= a.Right || p.X < a.Left)
        {
            bool right = p.X >= a.Right;
            var side = _mons.Where(m => m != a && (right ? Math.Abs(m.Left - a.Right) <= tol : Math.Abs(m.Right - a.Left) <= tol)).ToList();
            if (side.Count == 0) return false;
            double f = Math.Clamp((p.Y - a.Top) / (double)(a.Bottom - a.Top), 0, 0.9999);
            int top = side.Min(m => m.Top), bottom = side.Max(m => m.Bottom);
            int y = (int)(top + f * (bottom - top));
            var b = side.FirstOrDefault(m => y >= m.Top && y < m.Bottom) ?? side.OrderBy(m => Math.Abs((m.Top + m.Bottom) / 2 - y)).First();
            y = Math.Clamp(y, b.Top, b.Bottom - 1);
            dest = new POINT { X = right ? b.Left + Math.Max(0, p.X - a.Right) : b.Right - 1 - Math.Max(0, a.Left - p.X - 1), Y = y };
            return true;
        }
        if (p.Y >= a.Bottom || p.Y < a.Top)
        {
            bool down = p.Y >= a.Bottom;
            var side = _mons.Where(m => m != a && (down ? Math.Abs(m.Top - a.Bottom) <= tol : Math.Abs(m.Bottom - a.Top) <= tol)).ToList();
            if (side.Count == 0) return false;
            double f = Math.Clamp((p.X - a.Left) / (double)(a.Right - a.Left), 0, 0.9999);
            int left = side.Min(m => m.Left), rightEdge = side.Max(m => m.Right);
            int x = (int)(left + f * (rightEdge - left));
            var b = side.FirstOrDefault(m => x >= m.Left && x < m.Right) ?? side.OrderBy(m => Math.Abs((m.Left + m.Right) / 2 - x)).First();
            x = Math.Clamp(x, b.Left, b.Right - 1);
            dest = new POINT { X = x, Y = down ? b.Top + Math.Max(0, p.Y - a.Bottom) : b.Bottom - 1 - Math.Max(0, a.Top - p.Y - 1) };
            return true;
        }
        return false;
    }

    private delegate IntPtr LowLevelMouseProc(int code, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr extra; }
    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int id, LowLevelMouseProc proc, IntPtr mod, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTDEVICE { public ushort usUsagePage, usUsage; public uint dwFlags; public IntPtr hwndTarget; }
    [DllImport("user32.dll")] private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(IntPtr hRaw, uint command, byte[] data, ref uint size, uint headerSize);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
}
