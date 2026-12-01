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

    public static List<DeviceBattery> Read()
    {
        var found = new List<DeviceBattery>();
        var seen = new HashSet<string>();
        foreach (var d in DeviceList.Local.GetHidDevices(Logi))
        {
            int outLen;
            try { outLen = d.GetMaxOutputReportLength(); } catch { continue; }
            if (outLen != 7 && outLen != 20) continue;               // only the HID++ channel
            if (!d.TryOpen(out HidStream s)) continue;
            using (s)
            {
                s.ReadTimeout = 250;
                s.WriteTimeout = 250;
                // a receiver carries up to 6 devices; a device on its own cable / Bluetooth answers as 0xFF
                foreach (byte idx in new byte[] { 1, 2, 3, 4, 5, 6, 0xFF })
                {
                    try
                    {
                        var b = Ask(s, outLen, idx);
                        if (b == null || !seen.Add(b.Name + "|" + idx)) continue;
                        found.Add(b);
                    }
                    catch { }
                }
            }
        }
        return found;
    }

    private static DeviceBattery Ask(HidStream s, int outLen, byte idx)
    {
        // which features this device has (asking an empty receiver slot just times out / errors)
        byte fUnified = Feature(s, outLen, idx, 0x1004);
        byte fLevel = fUnified == 0 ? Feature(s, outLen, idx, 0x1000) : (byte)0;
        byte fVolt = fUnified == 0 && fLevel == 0 ? Feature(s, outLen, idx, 0x1001) : (byte)0;
        if (fUnified == 0 && fLevel == 0 && fVolt == 0) return null;

        int? pct = null; bool charging = false;
        if (fUnified != 0)
        {
            var r = Call(s, outLen, idx, fUnified, 1);              // getStatus
            if (r == null) return null;
            pct = r[0] > 0 ? r[0] : r[1] switch { >= 8 => 90, >= 4 => 50, >= 2 => 20, _ => 5 };   // % or level bits
            charging = r[2] is 1 or 2;
        }
        else if (fLevel != 0)
        {
            var r = Call(s, outLen, idx, fLevel, 0);                // getBatteryLevelStatus
            if (r == null) return null;
            pct = r[0];
            charging = r[2] is 1 or 2 or 3;
        }
        else
        {
            var r = Call(s, outLen, idx, fVolt, 0);                 // getBatteryVoltage
            if (r == null) return null;
            int mv = r[0] << 8 | r[1];
            charging = (r[2] & 0x80) != 0;
            pct = FromVoltage(mv);
        }

        var name = Name(s, outLen, idx) ?? "Logitech";
        var low = name.ToLowerInvariant();
        string kind = new[] { "keyboard", "keys", "g915", "g913", "mx mech", "craft", "k8" }.Any(low.Contains) ? "keyboard"
                    : low.Contains("headset") ? "headset" : "mouse";
        return new DeviceBattery { Key = "logi:" + name, Name = name, Kind = kind, Percent = pct is > 0 and <= 100 ? pct : null, Charging = charging };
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
            try { n = s.Read(buf); } catch (TimeoutException) { return null; }
            if (n < 4 || buf[1] != idx) continue;
            if (buf[2] == 0x8F || buf[2] == 0xFF) return null;      // error: no such device / feature
            if (buf[2] == feature && buf[3] == req[3]) return buf.Skip(4).Take(n - 4).ToArray();
        }
        return null;
    }
}
