using HidSharp;
using HidSharp.Reports;

namespace Isle.Services;

/// <summary>
/// Batteries of mice and keyboards that are not Logitech, Sony or Microsoft (Lamzu, Pulsar, Razer dongles, …).
/// Some of them report their charge the standard HID way: a "Battery Strength" value (Generic Device Controls page)
/// in a feature report. Isle reads that when a device has it. Devices that only talk their maker's own language
/// show up in the device report (Settings → Devices) so support can be added for them.
/// </summary>
public static class GenericHidBattery
{
    private const uint BatteryStrength = 0x00060020;
    private static readonly HashSet<int> Handled = new() { 0x046D /*Logitech*/, 0x054C /*Sony*/, 0x045E /*Microsoft*/ };

    private sealed class Source
    {
        public HidDevice Device;
        public Report Report;
        public string Name;
        public string Kind;
    }

    private static List<Source> _sources = new();
    private static string _sig;

    public static IEnumerable<DeviceBattery> Read()
    {
        var devs = DeviceList.Local.GetHidDevices().Where(d => !Handled.Contains(d.VendorID)).ToList();
        var sig = string.Join("|", devs.Select(d => d.DevicePath).OrderBy(x => x));
        if (sig != _sig)
        {
            // which devices have a battery value at all: worked out only when the device list changes
            _sig = sig;
            var found = new List<Source>();
            foreach (var d in devs)
            {
                try
                {
                    var rd = d.GetReportDescriptor();
                    foreach (var rep in rd.FeatureReports)
                        if (rep.DataItems.Any(i => i.Usages.GetAllValues().Contains(BatteryStrength)))
                            found.Add(new Source { Device = d, Report = rep, Name = SafeName(d), Kind = KindOf(rd) });
                }
                catch { }
            }
            _sources = found;
        }

        var list = new List<DeviceBattery>();
        foreach (var src in _sources)
        {
            try
            {
                if (!src.Device.TryOpen(out var s)) continue;
                using (s)
                {
                    s.ReadTimeout = 300;
                    var buf = new byte[Math.Max(src.Report.Length, src.Device.GetMaxFeatureReportLength())];
                    buf[0] = src.Report.ReportID;
                    s.GetFeature(buf);
                    int? pct = null;
                    src.Report.Read(buf, 0, (bytes, bitOffset, item, index) =>
                    {
                        if (pct != null || !item.Usages.GetAllValues().Contains(BatteryStrength)) return;
                        int raw = item.ReadLogical(bytes, bitOffset, 0);
                        int max = item.LogicalMaximum > item.LogicalMinimum ? item.LogicalMaximum : 100;
                        pct = Math.Clamp((int)Math.Round((raw - item.LogicalMinimum) * 100.0 / Math.Max(1, max - item.LogicalMinimum)), 0, 100);
                    });
                    if (pct is { } p && p > 0 && list.All(x => x.Name != src.Name))
                        list.Add(new DeviceBattery { Key = "hid:" + src.Device.VendorID.ToString("X4") + src.Device.ProductID.ToString("X4"), Name = src.Name, Kind = src.Kind, Percent = p });
                }
            }
            catch { }
        }
        return list;
    }

    private static string SafeName(HidDevice d)
    {
        try { var n = d.GetProductName(); if (!string.IsNullOrWhiteSpace(n)) return n.Trim(); } catch { }
        return $"HID {d.VendorID:X4}:{d.ProductID:X4}";
    }

    private static string KindOf(ReportDescriptor rd)
    {
        try
        {
            foreach (var it in rd.DeviceItems)
                foreach (var u in it.Usages.GetAllValues())
                {
                    if (u == 0x00010002) return "mouse";
                    if (u == 0x00010006) return "keyboard";
                    if (u is 0x00010004 or 0x00010005) return "gamepad";
                }
        }
        catch { }
        return "other";
    }

    /// <summary>
    /// A plain-text list of every HID device: maker and product ids, names, what kind of device, report sizes and
    /// whether it has a standard battery value. Nothing is sent anywhere; it's saved to the Desktop to be shared.
    /// </summary>
    public static string Report()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Isle device report · {DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine("Every input device Windows sees. No personal data; share it to get battery support for a device.");
        sb.AppendLine();
        foreach (var g in DeviceList.Local.GetHidDevices().GroupBy(d => (d.VendorID, d.ProductID)).OrderBy(g => g.Key.VendorID))
        {
            var first = g.First();
            string maker = "", product = "";
            try { maker = first.GetManufacturer(); } catch { }
            try { product = first.GetProductName(); } catch { }
            sb.AppendLine($"{g.Key.VendorID:X4}:{g.Key.ProductID:X4}  {maker} — {product}");
            foreach (var d in g)
            {
                string usages = "", battery = "";
                try
                {
                    var rd = d.GetReportDescriptor();
                    usages = string.Join(",", rd.DeviceItems.SelectMany(i => i.Usages.GetAllValues()).Distinct().Take(6).Select(u => u.ToString("X8")));
                    bool bf = rd.FeatureReports.Any(r => r.DataItems.Any(i => i.Usages.GetAllValues().Contains(BatteryStrength)));
                    bool bi = rd.InputReports.Any(r => r.DataItems.Any(i => i.Usages.GetAllValues().Contains(BatteryStrength)));
                    battery = bf ? " battery(feature)" : bi ? " battery(input)" : "";
                }
                catch (Exception ex) { usages = "descriptor: " + ex.GetType().Name; }
                int inLen = 0, outLen = 0, featLen = 0;
                try { inLen = d.GetMaxInputReportLength(); outLen = d.GetMaxOutputReportLength(); featLen = d.GetMaxFeatureReportLength(); } catch { }
                sb.AppendLine($"    usages {usages}  in/out/feature {inLen}/{outLen}/{featLen}{battery}");
            }
        }
        return sb.ToString();
    }
}
