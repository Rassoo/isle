using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Isle.Services;

public record AudioDevice(string Id, string Name);

/// <summary>System / per-app volume, output-device switching and microphone mute (Windows Core Audio via NAudio).</summary>
public class AudioService : IDisposable
{
    private readonly MMDeviceEnumerator _en = new();
    private MMDevice _device;
    private string _deviceId;

    /// <summary>"" = default output device; otherwise a specific device id.</summary>
    public string PreferredDeviceId { get; set; } = "";

    /// <summary>Fires (on a background thread) when the system volume or mute changes.</summary>
    public event Action Changed;

    public AudioService() => Refresh();

    public void Refresh()
    {
        try
        {
            MMDevice dev = null;
            if (!string.IsNullOrEmpty(PreferredDeviceId))
            {
                try { dev = _en.GetDevice(PreferredDeviceId); if (dev.State != DeviceState.Active) dev = null; } catch { dev = null; }
            }
            dev ??= _en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (dev.ID == _deviceId) return;

            if (_device != null)
            {
                try { _device.AudioEndpointVolume.OnVolumeNotification -= OnNotify; } catch { }
                _device.Dispose();
            }
            _device = dev;
            _deviceId = dev.ID;
            _device.AudioEndpointVolume.OnVolumeNotification += OnNotify;
        }
        catch { }
    }

    private void OnNotify(AudioVolumeNotificationData data) => Changed?.Invoke();

    public string DeviceName
    {
        get { try { return _device?.FriendlyName ?? ""; } catch { return ""; } }
    }

    public string DeviceId => _deviceId;

    // ---------- system volume ----------
    public float Volume
    {
        get { try { return _device?.AudioEndpointVolume.MasterVolumeLevelScalar ?? 0; } catch { return 0; } }
        set { try { if (_device != null) _device.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(value, 0f, 1f); } catch { } }
    }

    public bool Muted
    {
        get { try { return _device?.AudioEndpointVolume.Mute ?? false; } catch { return false; } }
        set { try { if (_device != null) _device.AudioEndpointVolume.Mute = value; } catch { } }
    }

    // ---------- per-app volume (the selected player) ----------
    private List<AudioSessionControl> AppSessions(string appKey)
    {
        var list = new List<AudioSessionControl>();
        if (_device == null || string.IsNullOrEmpty(appKey)) return list;
        try
        {
            var mgr = _device.AudioSessionManager;
            mgr.RefreshSessions();
            var sessions = mgr.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                if (s.IsSystemSoundsSession) continue;
                string name;
                try
                {
                    using var p = Process.GetProcessById((int)s.GetProcessID);
                    name = p.ProcessName.ToLowerInvariant();
                }
                catch { continue; }
                if (name.StartsWith(appKey)) list.Add(s);
            }
        }
        catch { }
        return list;
    }

    /// <summary>Process-name key for a media session app id: "Spotify.exe" → "spotify", "Chrome" → "chrome".</summary>
    public static string AppKey(string appId)
    {
        if (string.IsNullOrEmpty(appId)) return "";
        var a = appId.ToLowerInvariant();
        if (a.Contains("chrome")) return "chrome";
        if (a.Contains("msedge") || a.Contains("edge")) return "msedge";
        if (a.Contains("opera")) return "opera";
        if (a.Contains("firefox") || a.Contains("308046b0af4a39cb")) return "firefox";
        if (a.Contains("spotify")) return "spotify";
        a = a.Split('!')[0];
        if (a.EndsWith(".exe")) a = a[..^4];
        a = a.Split('\\').Last();
        if (a.Contains('_')) a = a.Split('_')[0];        // packaged app family name
        if (a.Contains('.')) a = a.Split('.').Last();
        return a;
    }

    public float? AppVolume(string appKey)
    {
        var s = AppSessions(appKey);
        if (s.Count == 0) return null;
        try { return s.Max(x => x.SimpleAudioVolume.Volume); } catch { return null; }
    }

    public void SetAppVolume(string appKey, float v)
    {
        foreach (var s in AppSessions(appKey))
            try { s.SimpleAudioVolume.Volume = Math.Clamp(v, 0f, 1f); } catch { }
    }

    public bool AppMuted(string appKey)
    {
        var s = AppSessions(appKey);
        try { return s.Count > 0 && s.All(x => x.SimpleAudioVolume.Mute); } catch { return false; }
    }

    public void SetAppMuted(string appKey, bool m)
    {
        foreach (var s in AppSessions(appKey))
            try { s.SimpleAudioVolume.Mute = m; } catch { }
    }

    // ---------- per-app mixer ----------
    /// <summary>Apps that currently have an audio session, grouped by process name.</summary>
    public List<(string Name, string ExePath, List<AudioSessionControl> Sessions)> AppsWithSound()
    {
        var map = new Dictionary<string, (string Name, string ExePath, List<AudioSessionControl> Sessions)>(StringComparer.OrdinalIgnoreCase);
        if (_device == null) return new();
        try
        {
            var mgr = _device.AudioSessionManager;
            mgr.RefreshSessions();
            var sessions = mgr.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                if (s.IsSystemSoundsSession) continue;
                try { if (s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateExpired) continue; } catch { }
                string pname, path = null, nice;
                try
                {
                    using var p = Process.GetProcessById((int)s.GetProcessID);
                    pname = p.ProcessName;
                    try { path = p.MainModule?.FileName; } catch { }
                    nice = pname;
                    try
                    {
                        if (path != null)
                        {
                            var d = FileVersionInfo.GetVersionInfo(path).FileDescription;
                            if (!string.IsNullOrWhiteSpace(d) && d.Length < 30) nice = d;
                        }
                    }
                    catch { }
                }
                catch { continue; }
                if (!map.TryGetValue(pname, out var entry))
                {
                    entry = (nice, path, new List<AudioSessionControl>());
                    map[pname] = entry;
                }
                entry.Sessions.Add(s);
            }
        }
        catch { }
        return map.Values.OrderBy(v => v.Name).ToList();
    }

    // ---------- devices ----------
    public List<AudioDevice> Outputs() => List(DataFlow.Render);
    public List<AudioDevice> Microphones() => List(DataFlow.Capture);

    private List<AudioDevice> List(DataFlow flow)
    {
        var res = new List<AudioDevice>();
        try
        {
            foreach (var d in _en.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                res.Add(new AudioDevice(d.ID, d.FriendlyName));
                d.Dispose();
            }
        }
        catch { }
        return res;
    }

    public string DefaultOutputId()
    {
        try { using var d = _en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); return d.ID; } catch { return ""; }
    }

    /// <summary>Makes a device the Windows default output (all roles).</summary>
    public bool SetDefaultOutput(string id)
    {
        try
        {
            var cfg = (IPolicyConfig)new PolicyConfigClient();
            cfg.SetDefaultEndpoint(id, 0);
            cfg.SetDefaultEndpoint(id, 1);
            cfg.SetDefaultEndpoint(id, 2);
            Marshal.ReleaseComObject(cfg);
            Refresh();
            return true;
        }
        catch { return false; }
    }

    // ---------- microphone ----------
    /// <summary>Toggles mute on the chosen microphone (or all microphones). Returns the new muted state.</summary>
    public bool ToggleMicMute(string micId)
    {
        bool target = true;
        try
        {
            var mics = _en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                          .Where(d => string.IsNullOrEmpty(micId) || d.ID == micId).ToList();
            if (mics.Count == 0) return false;
            target = !mics.All(m => m.AudioEndpointVolume.Mute);
            foreach (var m in mics) { m.AudioEndpointVolume.Mute = target; m.Dispose(); }
        }
        catch { }
        return target;
    }

    public bool MicMuted(string micId)
    {
        try
        {
            var mics = _en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                          .Where(d => string.IsNullOrEmpty(micId) || d.ID == micId).ToList();
            bool r = mics.Count > 0 && mics.All(m => m.AudioEndpointVolume.Mute);
            foreach (var m in mics) m.Dispose();
            return r;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        try { if (_device != null) _device.AudioEndpointVolume.OnVolumeNotification -= OnNotify; } catch { }
        _device?.Dispose();
        _en.Dispose();
    }

    // Undocumented but long-stable Windows interface used by every "audio switcher" app.
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class PolicyConfigClient { }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string id, IntPtr format);
        [PreserveSig] int GetDeviceFormat(string id, int def, IntPtr format);
        [PreserveSig] int ResetDeviceFormat(string id);
        [PreserveSig] int SetDeviceFormat(string id, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod(string id, int def, IntPtr defaultPeriod, IntPtr minPeriod);
        [PreserveSig] int SetProcessingPeriod(string id, IntPtr period);
        [PreserveSig] int GetShareMode(string id, IntPtr mode);
        [PreserveSig] int SetShareMode(string id, IntPtr mode);
        [PreserveSig] int GetPropertyValue(string id, IntPtr key, IntPtr value);
        [PreserveSig] int SetPropertyValue(string id, IntPtr key, IntPtr value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility(string id, int visible);
    }
}
