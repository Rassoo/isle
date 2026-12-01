using HidSharp;

namespace Isle.Services;

/// <summary>
/// Battery of Logitech mice and keyboards on a wireless receiver (Unifying, Bolt, Lightspeed) or plugged in,
/// asked directly over Logitech's own HID++ 2.0 protocol — the same thing G HUB / Logi Options do, read-only.
/// Knows the three ways devices report it: percentage (0x1004, 0x1000) or battery voltage (0x1001, gaming mice).
/// </summary>
public static class LogitechBattery
{
    private const int Logi = 0x046D;
    private const byte Short = 0x10, Long = 0x11, Sw = 0x0A;

    /// <summary>What a device told us once: where it answers and which feature holds its battery (asked again every time is slow).</summary>
    private sealed class Known
    {
        public string Path; public int OutLen; public byte Idx; public byte Feature; public int Kind; public string Name; public string DevKind;
    }
    private static readonly List<Known> _known = new();
    private static DateTime _lastFullScan;
    public static string LastScan { get; private set; }
    public static string LastError { get; private set; }
    public static string Trace = "";

    public static List<DeviceBattery> Read()
    {
        var found = new List<DeviceBattery>();
        var devices = DeviceList.Local.GetHidDevices(Logi).ToList();
        // a full search (every receiver slot, every feature) only now and then; in between, just ask the known devices
        bool full = _known.Count == 0 || (DateTime.Now - _lastFullScan).TotalMinutes > 3;
        if (full)
        {
            Trace = "";
            _lastFullScan = DateTime.Now;
            var fresh = new List<Known>();
            foreach (var d in devices)
            {
                int outLen;
                try { outLen = d.GetMaxOutputReportLength(); } catch { continue; }
                if (outLen != 7 && outLen != 20) continue;               // only the HID++ channel
                if (!d.TryOpen(out HidStream s)) { Trace += $" [{d.ProductID:X4}/{outLen}: can't open]"; continue; }
                Trace += $" [{d.ProductID:X4}/{outLen}]";
                using (s)
                {
                    s.ReadTimeout = 250; s.WriteTimeout = 250;
                    foreach (byte idx in new byte[] { 1, 2, 3, 4, 5, 6, 0xFF })
                    {
                        try
                        {
                            var k = Discover(s, outLen, idx);
                            if (k == null) continue;
                            k.Path = d.DevicePath;
                            // the same mouse answers on several channels (short/long report, receiver and cable): keep one
                            if (fresh.Any(x => x.Name == k.Name && (k.Name != "Logitech" || x.Idx == k.Idx))) continue;
                            fresh.Add(k);
                        }
                        catch { }
                    }
                }
            }
            lock (_known)
            {
                // a sleeping mouse doesn't answer: keep what we knew about it instead of forgetting it
                foreach (var k in _known.Where(k => !fresh.Any(f => f.Name == k.Name)))
                    if (_last.TryGetValue(k.Name, out var l) && (DateTime.Now - l.At).TotalMinutes < 30) fresh.Add(k);
                _known.Clear(); _known.AddRange(fresh);
            }
            LastScan = $"logitech: {devices.Count} hid, found " + string.Join(", ", fresh.Select(k => $"{k.Name}@{k.Idx:X2}/{k.Kind:X4}/{k.OutLen}")) + " ·" + (Trace.Length > 400 ? Trace[..400] : Trace);
        }
        List<Known> list;
        lock (_known) list = _known.ToList();
        foreach (var k in list)
        {
            var d = devices.FirstOrDefault(x => x.DevicePath == k.Path);
            if (d == null || !d.TryOpen(out HidStream s)) continue;
            using (s)
            {
                s.ReadTimeout = 250; s.WriteTimeout = 250;
                try
                {
                    // the same two steps as the first time (which device answers reliably): find the feature, then read it
                    byte f = Feature(s, k.OutLen, k.Idx, k.Kind);
                    if (f == 0) continue;                                // asleep: the last reading is added below
                    k.Feature = f;
                    var b = Status(s, k) ?? Status(s, k);
                    if (b != null) { found.Add(b); _last[k.Name] = (b, DateTime.Now); }
                    else LastError = $"no status from {k.Name}";
                }
                catch (Exception ex) { LastError = ex.Message; }
            }
        }
        // asleep or out of reach for now: show the last reading (up to half an hour old)
        foreach (var (name, (b, at)) in _last.ToList())
            if (!found.Any(f => f.Name == name) && (DateTime.Now - at).TotalMinutes < 30) found.Add(b);
        return found;
    }

    private static readonly Dictionary<string, (DeviceBattery B, DateTime At)> _last = new();

    private static Known Discover(HidStream s, int outLen, byte idx)
    {
        byte f = Feature(s, outLen, idx, 0x1004); int kind = 0x1004;
        if (f == 0) { f = Feature(s, outLen, idx, 0x1000); kind = 0x1000; }
        if (f == 0) { f = Feature(s, outLen, idx, 0x1001); kind = 0x1001; }
        if (f == 0) return null;
        string name = null;
        for (int i = 0; i < 3 && name == null; i++) name = Name(s, outLen, idx);      // the receiver sometimes drops an answer
        name ??= "Logitech";
        var low = name.ToLowerInvariant();
        string dk = new[] { "keyboard", "keys", "g915", "g913", "mx mech", "craft", "k8" }.Any(low.Contains) ? "keyboard"
                  : low.Contains("headset") ? "headset" : "mouse";
        return new Known { OutLen = outLen, Idx = idx, Feature = f, Kind = kind, Name = name, DevKind = dk };
    }

    private static DeviceBattery Status(HidStream s, Known k)
    {
        int? pct; bool charging;
        var r = Call(s, k.OutLen, k.Idx, k.Feature, k.Kind == 0x1004 ? 1 : 0);
        if (r == null) return null;                                   // switched off / out of range
        switch (k.Kind)
        {
            case 0x1004:
                pct = r[0] > 0 ? r[0] : r[1] switch { >= 8 => 90, >= 4 => 50, >= 2 => 20, _ => 5 };
                charging = r[2] is 1 or 2;
                break;
            case 0x1000:
                pct = r[0]; charging = r[2] is 1 or 2 or 3;
                break;
            default:
                pct = FromVoltage(r[0] << 8 | r[1]); charging = (r[2] & 0x80) != 0;
                break;
        }
        return new DeviceBattery { Key = "logi:" + k.Name, Name = k.Name, Kind = k.DevKind, Percent = pct is > 0 and <= 100 ? pct : null, Charging = charging };
    }

    /// <summary>Gaming mice report volts, not percent: a Li-ion discharge curve turns one into the other.</summary>
    private static int FromVoltage(int mv)
    {
        int[,] curve = { { 4186, 100 }, { 4067, 90 }, { 3989, 80 }, { 3922, 70 }, { 3859, 60 }, { 3811, 50 }, { 3778, 40 }, { 3751, 30 }, { 3717, 20 }, { 3671, 10 }, { 3646, 5 }, { 3579, 2 }, { 3500, 0 } };
        if (mv >= curve[0, 0]) return 100;
        for (int i = 1; i < curve.GetLength(0); i++)
            if (mv >= curve[i, 0])
            {
                double t = (mv - curve[i, 0]) / (double)(curve[i - 1, 0] - curve[i, 0]);
                return (int)Math.Round(curve[i, 1] + t * (curve[i - 1, 1] - curve[i, 1]));
            }
        return 0;
    }

    /// <summary>IRoot.getFeature: the index of a feature on this device, 0 = it doesn't have it.</summary>
    private static byte Feature(HidStream s, int outLen, byte idx, int id)
    {
        var r = Call(s, outLen, idx, 0x00, 0, (byte)(id >> 8), (byte)id);
        return r == null ? (byte)0 : r[0];
    }

    private static string Name(HidStream s, int outLen, byte idx)
    {
        byte f = Feature(s, outLen, idx, 0x0005);
        if (f == 0) return null;
        var c = Call(s, outLen, idx, f, 0);
        if (c == null || c[0] == 0) return null;
        int len = c[0];
        var chars = new List<byte>();
        while (chars.Count < len)
        {
            var part = Call(s, outLen, idx, f, 1, (byte)chars.Count);
            if (part == null) break;
            foreach (var ch in part) { if (chars.Count >= len || ch == 0) break; chars.Add(ch); }
            if (part.All(x => x != 0) == false && chars.Count < len) break;
        }
        var name = System.Text.Encoding.UTF8.GetString(chars.ToArray()).Trim();
        return name.Length > 0 ? name : null;
    }

    /// <summary>Sends one HID++ 2.0 request and waits for its answer; returns the answer's parameters, or null.</summary>
    private static byte[] Call(HidStream s, int outLen, byte idx, byte feature, int function, params byte[] args)
    {
        var req = new byte[outLen];
        req[0] = outLen == 20 ? Long : Short;
        req[1] = idx;
        req[2] = feature;
        req[3] = (byte)(function << 4 | Sw);
        for (int i = 0; i < args.Length && 4 + i < req.Length; i++) req[4 + i] = args[i];
        s.Write(req);
        var buf = new byte[64];
        var until = DateTime.Now.AddMilliseconds(400);
        while (DateTime.Now < until)
        {
            int n;
            try { n = s.Read(buf); } catch (TimeoutException) { if (idx is 1 or 0xFF) Trace += $" t{idx:X2}"; return null; }
            if (n < 4 || buf[1] != idx) continue;
            if (buf[2] == 0x8F || buf[2] == 0xFF) { if (idx is 1 or 0xFF) Trace += $" e{idx:X2}:{buf[4]:X2}{buf[5]:X2}"; return null; }      // error: no such device / feature
            if (buf[2] == feature && buf[3] == req[3]) return buf.Skip(4).Take(n - 4).ToArray();
        }
        return null;
    }
}
