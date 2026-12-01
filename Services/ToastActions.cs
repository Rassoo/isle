using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Isle.Services;

/// <summary>
/// Presses a notification's own button (Accept, Decline, Reply…) on behalf of the app, the way Windows does it when you
/// click the button on the banner: by calling the app's registered "toast activator". Works for apps that register one
/// (Telegram, Teams, WhatsApp, Signal, most modern apps); otherwise the caller falls back to opening the app.
/// </summary>
public static class ToastActions
{
    public static bool Invoke(string appId, string arguments, string activationType)
    {
        try
        {
            if (string.Equals(activationType, "protocol", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo(arguments) { UseShellExecute = true });
                return true;
            }
            var clsid = ActivatorOf(appId);
            if (clsid == null) return false;
            var iid = typeof(INotificationActivationCallback).GUID;
            int hr = CoCreateInstance(clsid.Value, IntPtr.Zero, 4 /*CLSCTX_LOCAL_SERVER*/, ref iid, out var obj);
            if (hr != 0 || obj == null) return false;
            try { ((INotificationActivationCallback)obj).Activate(appId, arguments ?? "", IntPtr.Zero, 0); }
            finally { Marshal.ReleaseComObject(obj); }
            return true;
        }
        catch (Exception ex) { App.Log(ex); return false; }
    }

    private static readonly Dictionary<string, Guid?> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The app's activator: from the registry, or from its Start menu shortcut.</summary>
    private static Guid? ActivatorOf(string appId)
    {
        lock (_cache) if (_cache.TryGetValue(appId, out var c)) return c;
        Guid? found = null;
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var k = root.OpenSubKey($@"Software\Classes\AppUserModelId\{appId}");
                if (k?.GetValue("CustomActivator") is string g && Guid.TryParse(g, out var guid)) { found = guid; break; }
            }
            catch { }
        }
        if (found == null)
        {
            var dirs = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)
            };
            foreach (var dir in dirs.Where(Directory.Exists))
            {
                foreach (var lnk in SafeFiles(dir))
                {
                    var (id, act) = ShortcutIds(lnk);
                    if (act != null && string.Equals(id, appId, StringComparison.OrdinalIgnoreCase)) { found = act; break; }
                }
                if (found != null) break;
            }
        }
        lock (_cache) _cache[appId] = found;
        return found;
    }

    private static IEnumerable<string> SafeFiles(string dir)
    {
        try { return Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories).ToList(); }
        catch { return Array.Empty<string>(); }
    }

    private static readonly Guid AppUserModelFmt = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    private static (string Id, Guid? Activator) ShortcutIds(string lnk)
    {
        IPropertyStore store = null;
        try
        {
            var iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreFromParsingName(lnk, IntPtr.Zero, 0, ref iid, out store) != 0 || store == null) return (null, null);
            var kId = new PROPERTYKEY { fmtid = AppUserModelFmt, pid = 5 };
            var kAct = new PROPERTYKEY { fmtid = AppUserModelFmt, pid = 26 };
            string id = null; Guid? act = null;
            if (store.GetValue(ref kId, out var v1) == 0)
            {
                if (v1.vt == 31 && v1.p != IntPtr.Zero) id = Marshal.PtrToStringUni(v1.p);
                PropVariantClear(ref v1);
            }
            if (store.GetValue(ref kAct, out var v2) == 0)
            {
                if (v2.vt == 72 && v2.p != IntPtr.Zero) act = Marshal.PtrToStructure<Guid>(v2.p);
                PropVariantClear(ref v2);
            }
            return (id, act);
        }
        catch { return (null, null); }
        finally { if (store != null) Marshal.ReleaseComObject(store); }
    }

    [ComImport, Guid("53E31837-6600-4A81-9395-75CFFE746F94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INotificationActivationCallback
    {
        void Activate([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, [MarshalAs(UnmanagedType.LPWStr)] string invokedArgs, IntPtr data, uint count);
    }

    [StructLayout(LayoutKind.Sequential)] private struct PROPERTYKEY { public Guid fmtid; public uint pid; }
    [StructLayout(LayoutKind.Sequential)] private struct PROPVARIANT { public ushort vt; public ushort r1, r2, r3; public IntPtr p; public IntPtr p2; }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint i, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr bindCtx, int flags, ref Guid riid, out IPropertyStore store);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PROPVARIANT pv);
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(in Guid clsid, IntPtr outer, uint ctx, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object obj);
}
