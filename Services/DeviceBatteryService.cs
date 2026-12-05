using System.Runtime.InteropServices;
using HidSharp;
using Windows.Devices.Enumeration;

namespace Isle.Services;

public sealed class DeviceBattery
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "other";      // gamepad | headset | mouse | keyboard | other
    public int? Percent { get; set; }                 // null = plugged in / unknown
    public bool Charging { get; set; }

    public string Glyph => Kind switch
    {
        "gamepad" => "",
        "headset" => "",
        "mouse" => "",
        "keyboard" => "",
        _ => ""
    };
    public string Text => Percent is { } p ? (Charging ? "⚡ " : "") + p + "%" : Charging ? "⚡" : "USB";
    public string Short => Name.Length > 14 ? Name[..13] + "…" : Name;
    /// <summary>Ring around the icon, like Island's battery widget.</summary>
    public System.Windows.Media.Geometry Arc
    {
        get
        {
            double f = Math.Clamp((Percent ?? 100) / 100.0, 0.001, 0.999), r = 19, c = 21;
            double a = f * 2 * Math.PI - Math.PI / 2;
            var g = new System.Windows.Media.StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new System.Windows.Point(c, c - r), false, false);
                ctx.ArcTo(new System.Windows.Point(c + r * Math.Cos(a), c + r * Math.Sin(a)), new System.Windows.Size(r, r), 0, f > 0.5,
                          System.Windows.Media.SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            return g;
        }
    }
    public double Fill => Math.Clamp((Percent ?? 100) / 100.0, 0.04, 1) * 18;
    public System.Windows.Media.Brush FillBrush => new System.Windows.Media.SolidColorBrush(
        Charging || Percent is > 50 ? System.Windows.Media.Color.FromRgb(0x30, 0xD1, 0x58)
        : Percent is <= 15 ? System.Windows.Media.Color.FromRgb(0xFF, 0x45, 0x3A)
        : Percent is <= 30 ? System.Windows.Media.Color.FromRgb(0xFF, 0x9F, 0x0A)
        : System.Windows.Media.Color.FromRgb(0x30, 0xD1, 0x58));
}

/// <summary>
/// Battery of connected devices: PlayStation controllers (DualSense, DualSense Edge, DualShock 4) read over USB/Bluetooth HID,
/// Xbox controllers through XInput, and Bluetooth headphones/mice that report their level to Windows.
/// </summary>
public sealed class DeviceBatteryService
{
    public List<DeviceBattery> Devices { get; private set; } = new();

    public async Task<List<DeviceBattery>> ScanAsync()
    {
        var list = new List<DeviceBattery>();
        await Task.Run(() =>
        {
            try { list.AddRange(PlayStation()); } catch { }
            try { list.AddRange(Xbox()); } catch { }
            try { list.AddRange(LogitechBattery.Read()); } catch { }
            try { list.AddRange(GenericHidBattery.Read().Where(g => list.All(x => x.Name != g.Name))); } catch { }
        });
        try { list.AddRange(await WindowsReported(list)); } catch { }
        Devices = list;
        return list;
    }

    // ---------------------------------------------------------------- PlayStation (HID)

    private const int Sony = 0x054C;
    private static readonly Dictionary<int, string> SonyPads = new()
    {
        [0x0CE6] = "DualSense", [0x0DF2] = "DualSense Edge", [0x05C4] = "DualShock 4", [0x09CC] = "DualShock 4"
    };

    private static IEnumerable<DeviceBattery> PlayStation()
    {
        var seen = new HashSet<string>();
        foreach (var d in DeviceList.Local.GetHidDevices(Sony))
        {
            if (!SonyPads.TryGetValue(d.ProductID, out var name)) continue;
            string serial = "";
            try { serial = d.GetSerialNumber(); } catch { }
            var key = "ps:" + (serial.Length > 0 ? serial : d.DevicePath);
            if (!seen.Add(key)) continue;
            var b = ReadSony(d, name.StartsWith("DualSense"));
            if (b == null) continue;
            b.Key = key; b.Name = name; b.Kind = "gamepad";
            yield return b;
        }
    }

    private static DeviceBattery ReadSony(HidDevice d, bool dualSense)
    {
        if (!d.TryOpen(out HidStream s)) return null;
        using (s)
        {
            s.ReadTimeout = 700;
            int len = d.GetMaxInputReportLength();
            bool bt = len > 64;
            var buf = new byte[len];
            for (int attempt = 0; attempt < 3; attempt++)
            {
                int n;
                try { n = s.Read(buf, 0, buf.Length); } catch { return null; }
                if (n <= 0) continue;
                int at = -1;
                if (dualSense)
                {
                    if (buf[0] == 0x01 && n >= 54 && !bt) at = 53;        // USB
                    else if (buf[0] == 0x31 && n >= 55) at = 54;          // Bluetooth, full report
                }
                else
                {
                    if (buf[0] == 0x01 && n >= 31 && !bt) at = 30;
                    else if (buf[0] == 0x11 && n >= 33) at = 32;
                }
                if (at < 0)
                {
                    // Bluetooth starts with a short report; asking for the calibration data switches it to the full one
                    if (bt) try { var f = new byte[d.GetMaxFeatureReportLength()]; f[0] = dualSense ? (byte)0x05 : (byte)0x02; s.GetFeature(f); } catch { }
                    continue;
                }
                byte st = buf[at];
                int level = st & 0x0F;
                if (dualSense)
                {
                    int state = st >> 4;                      // 0 on battery, 1 charging, 2 full
                    return new DeviceBattery { Percent = state == 2 ? 100 : Math.Min(100, level * 10 + 5), Charging = state == 1 };
                }
                bool cable = (st & 0x10) != 0;
                return new DeviceBattery { Percent = Math.Min(100, cable ? level * 10 : level * 10 + 5), Charging = cable && level < 11 };
            }
        }
        return null;
    }

    // ---------------------------------------------------------------- Xbox (XInput)

    [StructLayout(LayoutKind.Sequential)] private struct XBattery { public byte Type, Level; }
    [StructLayout(LayoutKind.Sequential)] private struct XState { public uint Packet; public ushort Buttons; public byte LT, RT; public short LX, LY, RX, RY; }
    [DllImport("xinput1_4.dll")] private static extern int XInputGetState(int user, out XState state);
    [DllImport("xinput1_4.dll")] private static extern int XInputGetBatteryInformation(int user, byte devType, out XBattery info);

    private static IEnumerable<DeviceBattery> Xbox()
    {
        for (int i = 0; i < 4; i++)
        {
            if (XInputGetState(i, out _) != 0) continue;
            if (XInputGetBatteryInformation(i, 0, out var b) != 0) continue;
            if (b.Type == 0) continue;
            bool wired = b.Type == 1;
            yield return new DeviceBattery
            {
                Key = "xbox:" + i, Name = "Xbox controller" + (i > 0 ? $" {i + 1}" : ""), Kind = "gamepad",
                Percent = wired || b.Type == 0xFF ? null : b.Level switch { 0 => 5, 1 => 30, 2 => 65, _ => 100 },
                Charging = wired
            };
        }
    }

    // ---------------------------------------------------------------- Bluetooth devices that report to Windows

    private const string BatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
    private const string PresentKey = "{540B947E-8B40-45BC-A8A2-6A0B894CBDA2} 5";   // DEVPKEY_Device_IsPresent
    private const string BluetoothClass = "{E0CBF06C-CD8B-4647-BB8A-263B43F0F974}";

    private static async Task<IEnumerable<DeviceBattery>> WindowsReported(List<DeviceBattery> already)
    {
        var aqs = $"System.Devices.ClassGuid:=\"{BluetoothClass}\"";
        var found = await DeviceInformation.FindAllAsync(aqs, new[] { BatteryKey, PresentKey }, DeviceInformationKind.Device);
        var result = new Dictionary<string, DeviceBattery>(StringComparer.OrdinalIgnoreCase);
        foreach (var di in found)
        {
            if (!di.Properties.TryGetValue(BatteryKey, out var v) || v == null) continue;
            if (di.Properties.TryGetValue(PresentKey, out var pr) && pr is bool present && !present) continue;
            int pct = Convert.ToInt32(v);
            var name = (di.Name ?? "").Replace("Hands-Free AG", "").Replace("Hands-Free", "").Replace("Avrcp Transport", "").Trim();
            if (name.Length == 0 || pct <= 0) continue;
            if (already.Any(a => name.Contains("Wireless Controller", StringComparison.OrdinalIgnoreCase) || name.Contains(a.Name, StringComparison.OrdinalIgnoreCase))) continue;
            string lower = name.ToLowerInvariant();
            string kind = lower.Contains("mouse") || lower.Contains("mx ") ? "mouse"
                        : lower.Contains("keyboard") || lower.Contains("keys") ? "keyboard"
                        : lower.Contains("controller") || lower.Contains("gamepad") ? "gamepad" : "headset";
            if (!result.ContainsKey(name))
                result[name] = new DeviceBattery { Key = "bt:" + name, Name = name, Kind = kind, Percent = Math.Clamp(pct, 0, 100) };
        }
        return result.Values;
    }
}
