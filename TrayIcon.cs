using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Isle.Core;

namespace Isle;

/// <summary>Isle's icon next to the clock (in the "^" overflow): click to open, right-click for a menu.</summary>
public sealed class TrayIcon : IDisposable
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(int msg, ref NOTIFYICONDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImage(IntPtr inst, string name, int type, int cx, int cy, int flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32.dll")] private static extern int RegisterWindowMessage(string msg);

    private const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    private const int WM_APP_TRAY = 0x8000 + 77, WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205;

    private readonly IslandWindow _island;
    private readonly HwndSource _src;
    private readonly IntPtr _icon;
    private readonly int _taskbarCreated;
    private ContextMenu _menu;

    public TrayIcon(IslandWindow island)
    {
        _island = island;
        _src = new HwndSource(new HwndSourceParameters("IsleTray") { Width = 0, Height = 0, WindowStyle = 0 });
        _src.AddHook(Hook);
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _icon = LoadIcon();
        Add();
    }

    private static IntPtr LoadIcon()
    {
        try
        {
            var path = System.IO.Path.Combine(Store.Dir, "isle.ico");
            Directory.CreateDirectory(Store.Dir);
            var res = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/isle.ico"));
            if (res != null)
            {
                using var fs = File.Create(path);
                res.Stream.CopyTo(fs);
            }
            int size = (int)Math.Round(16 * (System.Windows.Media.VisualTreeHelper.GetDpi(Application.Current.MainWindow ?? new Window()).DpiScaleX));
            return LoadImage(IntPtr.Zero, path, 1 /*IMAGE_ICON*/, size, size, 0x10 /*LR_LOADFROMFILE*/);
        }
        catch { return IntPtr.Zero; }
    }

    private NOTIFYICONDATA Data() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _src.Handle,
        uID = 1,
        uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_APP_TRAY,
        hIcon = _icon,
        szTip = "Isle"
    };

    private void Add()
    {
        var d = Data();
        Shell_NotifyIcon(NIM_ADD, ref d);
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _taskbarCreated) Add();               // Explorer restarted: put the icon back
        else if (msg == WM_APP_TRAY)
        {
            int ev = lParam.ToInt32() & 0xFFFF;
            if (ev == WM_LBUTTONUP) _island.OpenFromTray();
            else if (ev == WM_RBUTTONUP) ShowMenu();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        _menu = new ContextMenu();
        MenuItem Item(string text, Action a)
        {
            var mi = new MenuItem { Header = Loc.T(text) };
            mi.Click += (_, _) => a();
            _menu.Items.Add(mi);
            return mi;
        }
        Item("Open Isle", _island.OpenFromTray);
        Item(_island.IsPinned ? "Unpin the island" : "Pin the island open", _island.TogglePin);
        Item("Settings", _island.OpenSettings);
        _menu.Items.Add(new Separator());
        Item("Quit Isle", _island.Quit);
        Native.SetForegroundWindow(_src.Handle);         // so the menu closes when you click elsewhere
        _menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        _menu.IsOpen = true;
    }

    public void Relocalize() { }

    public void Dispose()
    {
        try
        {
            var d = Data();
            Shell_NotifyIcon(NIM_DELETE, ref d);
            if (_icon != IntPtr.Zero) DestroyIcon(_icon);
            _src.Dispose();
        }
        catch { }
    }
}
