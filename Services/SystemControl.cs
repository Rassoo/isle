using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace Isle.Services;

public class MonitorBrightness : System.ComponentModel.INotifyPropertyChanged
{
    private int _value;
    public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
    public IntPtr Handle { get; set; }
    public string Name { get; set; }
    public int Value
    {
        get => _value;
        set { _value = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Value))); }
    }
    public int Min { get; set; }
    public int Max { get; set; } = 100;
    public int Left { get; set; }          // position on the desk, so the sliders go left → right like the screens
    public bool ViaVcp { get; set; }       // the monitor only answers the raw "luminance" code 0x10
}

public class BtDevice
{
    public string Name { get; set; }
    public bool Connected { get; set; }
    public string State => Connected ? "Connected" : "Paired";
}

/// <summary>Everything the Control tab needs: load, network, radios, theme, brightness, power.</summary>
public class SystemControl
{
    // ---------------- load ----------------
    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME { public uint Low, High; public ulong Value => ((ulong)High << 32) | Low; }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

    private ulong _idle, _kernel, _user;
    private long _rx, _tx;
    private DateTime _netAt;
    private List<PerformanceCounter> _gpu;
    private DateTime _gpuBuilt;

    public double Cpu { get; private set; }
    public double Memory { get; private set; }
    public double? Gpu { get; private set; }
    public double DownBps { get; private set; }
    public double UpBps { get; private set; }

    /// <summary>Call about once a second (from a background thread is fine).</summary>
    public void Sample()
    {
        try
        {
            GetSystemTimes(out var i, out var k, out var u);
            ulong di = i.Value - _idle, dk = k.Value - _kernel, du = u.Value - _user;
            if (_idle != 0 && dk + du > 0) Cpu = Math.Clamp(100.0 * (dk + du - di) / (dk + du), 0, 100);
            _idle = i.Value; _kernel = k.Value; _user = u.Value;
        }
        catch { }

        try
        {
            var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref m)) Memory = m.dwMemoryLoad;
        }
        catch { }

        try
        {
            long rx = 0, tx = 0;
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var st = n.GetIPStatistics();
                rx += st.BytesReceived; tx += st.BytesSent;
            }
            var now = DateTime.UtcNow;
            if (_netAt != default)
            {
                double sec = Math.Max(0.2, (now - _netAt).TotalSeconds);
                DownBps = Math.Max(0, (rx - _rx) / sec);
                UpBps = Math.Max(0, (tx - _tx) / sec);
            }
            _rx = rx; _tx = tx; _netAt = now;
        }
        catch { }

        try
        {
            if (_gpu == null || DateTime.UtcNow - _gpuBuilt > TimeSpan.FromSeconds(30))
            {
                _gpu?.ForEach(c => c.Dispose());
                var cat = new PerformanceCounterCategory("GPU Engine");
                _gpu = cat.GetInstanceNames().Where(n => n.EndsWith("engtype_3D"))
                          .Select(n => new PerformanceCounter("GPU Engine", "Utilization Percentage", n, true)).ToList();
                foreach (var c in _gpu) c.NextValue();
                _gpuBuilt = DateTime.UtcNow;
            }
            else
            {
                double sum = 0;
                foreach (var c in _gpu) { try { sum += c.NextValue(); } catch { } }
                Gpu = Math.Clamp(sum, 0, 100);
            }
        }
        catch { Gpu = null; }
    }

    public static string Speed(double bps) =>
        bps >= 1 << 20 ? $"{bps / (1 << 20):0.0} MB/s" : bps >= 1024 ? $"{bps / 1024:0} KB/s" : $"{bps:0} B/s";

    // ---------------- network ----------------
    public (string Kind, bool Up) Network()
    {
        try
        {
            var up = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                            !n.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) &&
                            n.GetIPProperties().GatewayAddresses.Count > 0).ToList();
            if (up.Any(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)) return ("Wi-Fi", true);
            if (up.Any(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet)) return ("Ethernet", true);
            if (up.Count > 0) return ("Network", true);
            bool hasWifi = NetworkInterface.GetAllNetworkInterfaces().Any(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);
            return (hasWifi ? "Wi-Fi" : "Ethernet", false);
        }
        catch { return ("Network", false); }
    }

    // ---------------- radios ----------------
    private async Task<Radio> GetRadio(RadioKind kind)
    {
        try
        {
            if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed) return null;
            var radios = await Radio.GetRadiosAsync();
            return radios.FirstOrDefault(r => r.Kind == kind);
        }
        catch { return null; }
    }

    public async Task<bool?> RadioOn(RadioKind kind)
    {
        var r = await GetRadio(kind);
        return r == null ? null : r.State == RadioState.On;
    }

    public async Task<bool?> ToggleRadio(RadioKind kind)
    {
        var r = await GetRadio(kind);
        if (r == null) return null;
        var target = r.State == RadioState.On ? RadioState.Off : RadioState.On;
        try { await r.SetStateAsync(target); } catch { }
        return r.State == RadioState.On;
    }

    public async Task<List<BtDevice>> BluetoothDevices()
    {
        var list = new List<BtDevice>();
        try
        {
            var found = await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true));
            foreach (var d in found)
            {
                bool connected = false;
                try
                {
                    using var dev = await BluetoothDevice.FromIdAsync(d.Id);
                    connected = dev?.ConnectionStatus == BluetoothConnectionStatus.Connected;
                }
                catch { }
                list.Add(new BtDevice { Name = string.IsNullOrWhiteSpace(d.Name) ? "Device" : d.Name, Connected = connected });
            }
            var le = await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true));
            foreach (var d in le)
            {
                if (list.Any(x => x.Name == d.Name)) continue;
                bool connected = false;
                try
                {
                    using var dev = await BluetoothLEDevice.FromIdAsync(d.Id);
                    connected = dev?.ConnectionStatus == BluetoothConnectionStatus.Connected;
                }
                catch { }
                list.Add(new BtDevice { Name = string.IsNullOrWhiteSpace(d.Name) ? "Device" : d.Name, Connected = connected });
            }
        }
        catch { }
        return list.OrderByDescending(d => d.Connected).ThenBy(d => d.Name).ToList();
    }

    // ---------------- dark theme ----------------
    private const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static bool DarkTheme
    {
        get
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(Personalize);
                var apps = k?.GetValue("AppsUseLightTheme") as int?;
                var sys = k?.GetValue("SystemUsesLightTheme") as int?;
                return (apps ?? sys ?? 1) == 0;
            }
            catch { return false; }
        }
        set
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(Personalize, true);
                if (k == null) return;
                k.SetValue("AppsUseLightTheme", value ? 0 : 1, RegistryValueKind.DWord);
                k.SetValue("SystemUsesLightTheme", value ? 0 : 1, RegistryValueKind.DWord);
                BroadcastThemeChange();
            }
            catch { }
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, int msg, IntPtr wParam, string lParam, int flags, int timeout, out IntPtr result);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);

    /// <summary>Tells Windows and every taskbar (main and secondary monitors) that the theme changed,
    /// the same way the Settings app does. Runs off the UI thread.</summary>
    private static void BroadcastThemeChange()
    {
        Task.Run(async () =>
        {
            const int WM_SETTINGCHANGE = 0x001A, WM_THEMECHANGED = 0x031A, SMTO = 0x0002 | 0x0008; // ABORTIFHUNG | NOTIMEOUTIFNOTHUNG
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (var area in new[] { "ImmersiveColorSet", "WindowsThemeElement" })
                    SendMessageTimeout(new IntPtr(0xffff), WM_SETTINGCHANGE, IntPtr.Zero, area, SMTO, 1000, out _);

                var taskbars = new List<IntPtr>();
                var main = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", null);
                if (main != IntPtr.Zero) taskbars.Add(main);
                IntPtr sec = IntPtr.Zero;
                while ((sec = FindWindowEx(IntPtr.Zero, sec, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero) taskbars.Add(sec);
                foreach (var tb in taskbars)
                {
                    SendMessageTimeout(tb, WM_SETTINGCHANGE, IntPtr.Zero, "ImmersiveColorSet", SMTO, 1000, out _);
                    SendMessageTimeout(tb, WM_THEMECHANGED, IntPtr.Zero, null, SMTO, 1000, out _);
                }
                await Task.Delay(700);   // some windows only repaint on the second nudge
            }
        });
    }

    // ---------------- brightness (DDC/CI for external monitors) ----------------
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szPhysicalMonitorDescription;
    }

    [DllImport("dxva2.dll")] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint count);
    [DllImport("dxva2.dll")] private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count, [Out] PHYSICAL_MONITOR[] monitors);
    [DllImport("dxva2.dll")] private static extern bool GetMonitorBrightness(IntPtr h, out uint min, out uint cur, out uint max);
    [DllImport("dxva2.dll")] private static extern bool SetMonitorBrightness(IntPtr h, uint value);
    [DllImport("dxva2.dll")] private static extern bool DestroyPhysicalMonitors(uint count, PHYSICAL_MONITOR[] monitors);

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public int l, t, r, b, wl, wt, wr, wb;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfoEx(IntPtr hMonitor, ref MONITORINFOEX info);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string device, uint devNum, ref DISPLAY_DEVICE dd, uint flags);

    /// <summary>Device-interface ids of the monitors attached to "\\.\DISPLAYn", e.g. "\\?\DISPLAY#DELA0B8#5&amp;..#{guid}".</summary>
    private static List<string> MonitorIds(string adapterDevice)
    {
        var ids = new List<string>();
        for (uint i = 0; ; i++)
        {
            var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevices(adapterDevice, i, ref dd, 1 /*EDD_GET_DEVICE_INTERFACE_NAME*/)) break;
            if ((dd.StateFlags & 1) != 0 || i == 0) ids.Add(dd.DeviceID ?? "");   // DISPLAY_DEVICE_ACTIVE
        }
        return ids;
    }

    /// <summary>"\\?\DISPLAY#DELA0B8#5&amp;2a&amp;0&amp;UID4352#{..}" and "DISPLAY\DELA0B8\5&amp;2a&amp;0&amp;UID4352_0" → "dela0b8|5&amp;2a&amp;0&amp;uid4352".</summary>
    private static string Key(string id)
    {
        if (string.IsNullOrEmpty(id)) return "";
        var parts = id.Replace('\\', '#').Split('#', StringSplitOptions.RemoveEmptyEntries);
        int i = Array.FindIndex(parts, p => p.Equals("DISPLAY", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 2 >= parts.Length) return "";
        var inst = parts[i + 2];
        int us = inst.LastIndexOf('_');
        if (us > 0 && inst[(us + 1)..].All(char.IsDigit)) inst = inst[..us];
        return (parts[i + 1] + "|" + inst).ToLowerInvariant();
    }

    private readonly List<PHYSICAL_MONITOR[]> _physical = new();

    /// <summary>Monitors that accept brightness over DDC/CI (slow: call off the UI thread).</summary>
    private readonly object _monLock = new();

    // two refreshes at once (the Control tab opening while its own refresh runs) used to tear the list apart
    public List<MonitorBrightness> Monitors()
    {
        lock (_monLock) return MonitorsCore();
    }

    private List<MonitorBrightness> MonitorsCore()
    {
        foreach (var arr in _physical) try { DestroyPhysicalMonitors((uint)arr.Length, arr); } catch { }
        _physical.Clear();

        var names = FriendlyMonitorNames();   // key → "DELL U2515H"
        var res = new List<MonitorBrightness>();
        var handles = new List<IntPtr>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, _, _) => { handles.Add(h); return true; }, IntPtr.Zero);
        int idx = 0;
        foreach (var hm in handles)
        {
            try
            {
                if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hm, out uint n) || n == 0) continue;
                var arr = new PHYSICAL_MONITOR[n];
                if (!GetPhysicalMonitorsFromHMONITOR(hm, n, arr)) continue;
                _physical.Add(arr);

                var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                var ids = GetMonitorInfoEx(hm, ref mi) ? MonitorIds(mi.szDevice) : new List<string>();

                for (int k = 0; k < arr.Length; k++)
                {
                    var pm = arr[k];
                    string name = null;
                    if (k < ids.Count && names.TryGetValue(Key(ids[k]), out var nm)) name = nm;
                    if (name == null && k < ids.Count)
                    {
                        // fall back to manufacturer+product code only
                        var code = Key(ids[k]).Split('|')[0];
                        name = names.FirstOrDefault(kv => kv.Key.StartsWith(code + "|")).Value;
                    }
                    name ??= pm.szPhysicalMonitorDescription;
                    if (string.IsNullOrWhiteSpace(name) || name.Contains("Generic", StringComparison.OrdinalIgnoreCase))
                        name = $"Monitor {idx + 1}";
                    idx++;
                    var m = ReadBrightness(pm.hPhysicalMonitor);
                    if (m == null && LastKnown.TryGetValue(name, out var last))
                        m = new MonitorBrightness { Min = last.Min, Max = last.Max, Value = last.Value, ViaVcp = last.ViaVcp };   // busy right now: keep it in the list
                    if (m == null) continue;
                    m.Handle = pm.hPhysicalMonitor; m.Name = name; m.Left = mi.l;
                    LastKnown[name] = m;
                    res.Add(m);
                }
            }
            catch { }
        }
        return res.OrderBy(m => m.Left).ToList();
    }

    /// <summary>One DDC/CI conversation at a time across the whole app (the island and the switcher share the monitors).</summary>
    public static readonly object Ddc = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, MonitorBrightness> LastKnown = new();

    /// <summary>Brightness with retries; falls back to the raw VCP luminance code that some monitors (ASUS) prefer.</summary>
    private static MonitorBrightness ReadBrightness(IntPtr h)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            lock (Ddc)
            {
                if (GetMonitorBrightness(h, out uint mn, out uint cur, out uint mx) && mx > mn)
                    return new MonitorBrightness { Min = (int)mn, Max = (int)mx, Value = (int)Math.Round(100.0 * (cur - mn) / (mx - mn)) };
                if (GetVCPFeatureAndVCPFeatureReply(h, 0x10, out _, out uint c2, out uint m2) && m2 > 0)
                    return new MonitorBrightness { Min = 0, Max = (int)m2, Value = (int)Math.Round(100.0 * c2 / m2), ViaVcp = true };
            }
            Thread.Sleep(80);
        }
        return null;
    }

    // ---------------- input source (DDC/CI VCP 0x60) ----------------
    [DllImport("dxva2.dll")] private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr h, byte code, out uint type, out uint cur, out uint max);
    [DllImport("dxva2.dll")] private static extern bool SetVCPFeature(IntPtr h, byte code, uint value);
    [DllImport("dxva2.dll")] private static extern bool GetCapabilitiesStringLength(IntPtr h, out uint len);
    [DllImport("dxva2.dll", CharSet = CharSet.Ansi)] private static extern bool CapabilitiesRequestAndCapabilitiesReply(IntPtr h, System.Text.StringBuilder s, uint len);

    public static int? CurrentInput(MonitorBrightness m)
    {
        lock (Ddc) return GetVCPFeatureAndVCPFeatureReply(m.Handle, 0x60, out _, out uint cur, out _) ? (int)(cur & 0xFF) : null;
    }

    public static bool SetInput(MonitorBrightness m, int code) { lock (Ddc) return SetVCPFeature(m.Handle, 0x60, (uint)code); }

    /// <summary>The monitor's own description of what it supports, e.g. "...vcp(... 60(0F 11 12) ...)".</summary>
    public static string Capabilities(MonitorBrightness m)
    {
        try
        {
            lock (Ddc)
            {
                if (!GetCapabilitiesStringLength(m.Handle, out uint len) || len == 0) return "";
                var sb = new System.Text.StringBuilder((int)len);
                return CapabilitiesRequestAndCapabilitiesReply(m.Handle, sb, len) ? sb.ToString() : "";
            }
        }
        catch { return ""; }
    }

    public static string InputName(int code) => code switch
    {
        0x01 => "VGA", 0x03 => "DVI", 0x04 => "DVI 2", 0x0F => "DisplayPort", 0x10 => "DisplayPort 2",
        0x11 => "HDMI", 0x12 => "HDMI 2", 0x1B => "USB-C", _ => $"input 0x{code:X2}"
    };

    public static void SetBrightness(MonitorBrightness m, int percent)
    {
        try
        {
            uint v = (uint)Math.Round(m.Min + (m.Max - m.Min) * Math.Clamp(percent, 0, 100) / 100.0);
            lock (Ddc)
            {
                bool ok = !m.ViaVcp && SetMonitorBrightness(m.Handle, v);
                if (!ok) SetVCPFeature(m.Handle, 0x10, v);
            }
            m.Value = percent;
            if (m.Name != null) LastKnown[m.Name] = m;
        }
        catch { }
    }

    /// <summary>EDID model names ("VG27A", "DELL U2515H") from WMI, keyed by device id.</summary>
    private static Dictionary<string, string> FriendlyMonitorNames()
    {
        var map = new Dictionary<string, string>();
        try
        {
            using var s = new System.Management.ManagementObjectSearcher(@"root\wmi", "SELECT InstanceName, UserFriendlyName FROM WmiMonitorID");
            foreach (System.Management.ManagementObject o in s.Get())
            {
                var key = Key(o["InstanceName"] as string);
                if (key.Length == 0) continue;
                if (o["UserFriendlyName"] is ushort[] chars)
                    map[key] = new string(chars.TakeWhile(c => c != 0).Select(c => (char)c).ToArray()).Trim();
            }
        }
        catch { }
        return map;
    }

    // ---------------- power ----------------
    [DllImport("user32.dll")] private static extern bool LockWorkStation();
    [DllImport("powrprof.dll")] private static extern bool SetSuspendState(bool hibernate, bool force, bool wakeupEventsDisabled);

    public static void Lock() => LockWorkStation();
    public static void Sleep() => SetSuspendState(false, false, false);
    public static void Restart() => Process.Start(new ProcessStartInfo("shutdown", "/r /t 0") { CreateNoWindow = true, UseShellExecute = false });
    public static void Shutdown() => Process.Start(new ProcessStartInfo("shutdown", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false });
}

/// <summary>The Windows camera privacy switch ("Let apps access your camera") for this user.</summary>
public static class CameraSwitch
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";

    public static bool Blocked
    {
        get
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key);
                return (k?.GetValue("Value") as string) == "Deny";
            }
            catch { return false; }
        }
        set
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key);
                k.SetValue("Value", value ? "Deny" : "Allow");
                using var n = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key + @"\NonPackaged");
                n.SetValue("Value", value ? "Deny" : "Allow");
            }
            catch { }
        }
    }
}
