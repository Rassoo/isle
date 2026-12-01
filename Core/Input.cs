using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Input;

namespace Isle.Core;

/// <summary>"Ctrl+Alt+Shift+V" ⇄ (modifiers, virtual key).</summary>
public static class Hotkey
{
    public static bool TryParse(string text, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= Native.MOD_CONTROL; break;
                case "alt": mods |= Native.MOD_ALT; break;
                case "shift": mods |= 0x0004; break;
                case "win": mods |= 0x0008; break;
                default:
                    var name = raw.Length == 1 && char.IsDigit(raw[0]) ? "D" + raw : raw;
                    if (!Enum.TryParse(name, true, out Key key)) return false;
                    vk = (uint)KeyInterop.VirtualKeyFromKey(key);
                    break;
            }
        }
        return vk != 0;
    }

    public static string Format(ModifierKeys mods, Key key)
    {
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        var k = key.ToString();
        if (k.Length == 2 && k[0] == 'D' && char.IsDigit(k[1])) k = k[1..];
        parts.Add(k);
        return string.Join("+", parts);
    }

    public static bool IsModifier(Key k) =>
        k is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.System;
}

public static class InputHelper
{
    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public KEYBDINPUT ki;
        private readonly long pad; // union padding: MOUSEINPUT is 8 bytes larger (struct = 40 bytes on x64)
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint n, INPUT[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int vk);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vk);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint thread);

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    private const uint KEYUP = 0x0002;

    private static INPUT Key(ushort vk, bool up) =>
        new() { type = 1, ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? KEYUP : 0 } };

    /// <summary>Presses Ctrl+V in whatever window has focus (the island never takes focus).</summary>
    public static void PasteToForeground()
    {
        // let go of any modifiers the user is still holding from a hotkey
        var release = new List<INPUT>();
        foreach (ushort m in new ushort[] { 0x10, 0x11, 0x12, 0x5B })
            if ((GetAsyncKeyState(m) & 0x8000) != 0) release.Add(Key(m, true));

        var seq = new List<INPUT>(release)
        {
            Key(0x11, false), Key(0x56, false), Key(0x56, true), Key(0x11, true)
        };
        SendInput((uint)seq.Count, seq.ToArray(), Marshal.SizeOf<INPUT>());
    }

    /// <summary>Presses a key combination, e.g. Win+Shift+R.</summary>
    public static void PressCombo(params ushort[] vks)
    {
        var seq = new List<INPUT>();
        foreach (var k in vks) seq.Add(Key(k, false));
        foreach (var k in vks.Reverse()) seq.Add(Key(k, true));
        SendInput((uint)seq.Count, seq.ToArray(), Marshal.SizeOf<INPUT>());
    }

    public static bool CapsLockOn => (GetKeyState(0x14) & 1) != 0;

    /// <summary>Two-letter language of the keyboard layout in the foreground window, e.g. "EN", "UK".</summary>
    public static string ForegroundLayout()
    {
        try
        {
            var thread = GetWindowThreadProcessId(Native.GetForegroundWindow(), out _);
            int lang = GetKeyboardLayout(thread).ToInt32() & 0xFFFF;
            if (lang == 0) return "";
            return new CultureInfo(lang).TwoLetterISOLanguageName.ToUpperInvariant();
        }
        catch { return ""; }
    }

    /// <summary>Process name (e.g. "KeePass.exe") of whoever put the current data on the clipboard.</summary>
    public static string ClipboardOwnerProcess()
    {
        try
        {
            var hwnd = GetClipboardOwner();
            if (hwnd == IntPtr.Zero) return "";
            GetWindowThreadProcessId(hwnd, out uint pid);
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName + ".exe";
        }
        catch { return ""; }
    }
}
