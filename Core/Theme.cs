using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace Isle.Core;

/// <summary>
/// Island colours. Everything on the island draws with these keys (DynamicResource), so the theme,
/// a custom island colour and light/dark text can change live.
/// </summary>
public static class Theme
{
    public static readonly string[] Alphas = { "14", "1A", "1F", "20", "26", "33", "38", "40", "4D", "80", "99", "B3", "CC", "D9" };

    /// <summary>Island swatches, like Island's: auto, graphite, navy, purple, green, wine, brown, cream, mint, lavender.</summary>
    public static readonly string[] Swatches =
        { "", "#1C1C1E", "#16213D", "#2A1F4A", "#10302A", "#3A1220", "#3A2A1C", "#ECE4D3", "#D9EFE5", "#E1E0F6" };

    public static bool WindowsIsLight()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 1;
        }
        catch { return false; }
    }

    public static Color Parse(string hex, Color fallback)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); } catch { return fallback; }
    }

    public static Color IslandFill(string theme, string custom)
    {
        if (!string.IsNullOrEmpty(custom)) return Parse(custom, Colors.Black);
        bool light = theme == "Light" || (theme == "System" && WindowsIsLight());
        return light ? Color.FromRgb(0xF4, 0xF4, 0xF6) : Colors.Black;
    }

    public static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    private static SolidColorBrush B(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    /// <summary>Writes the palette for an island of colour <paramref name="fill"/> into a resource dictionary.</summary>
    public static void Install(ResourceDictionary r, Color fill, double contrast = 1.0)
    {
        contrast = Math.Clamp(contrast, 0.3, 2.5);
        bool lightIsland = Luminance(fill) > 0.55;
        Color ink = lightIsland ? Color.FromRgb(0x1C, 0x1C, 0x1E) : Color.FromRgb(0xF2, 0xF2, 0xF2);
        Color pure = lightIsland ? Colors.Black : Colors.White;

        r["IslandFill"] = B(fill);
        r["Fg"] = B(ink);
        r["FgDim"] = B(Mix(fill, ink, 0.55));
        r["Card"] = B(Mix(fill, pure, Math.Min(0.6, (lightIsland ? 0.06 : 0.11) * contrast)));
        r["CardHover"] = B(Mix(fill, pure, Math.Min(0.65, (lightIsland ? 0.11 : 0.17) * contrast)));
        r["Card3"] = B(Mix(fill, pure, Math.Min(0.7, (lightIsland ? 0.16 : 0.23) * contrast)));
        var panel = Mix(fill, pure, lightIsland ? 0.04 : 0.085);
        r["Panel"] = B(Color.FromArgb(0xF7, panel.R, panel.G, panel.B));
        r["Ink"] = B(lightIsland ? Color.FromRgb(0x1C, 0x1C, 0x1E) : Colors.White);
        r["InkInv"] = B(lightIsland ? Colors.White : Colors.Black);
        foreach (var a in Alphas)
        {
            byte al = Convert.ToByte(a, 16);
            r["Ink" + a] = B(Color.FromArgb(al, pure.R, pure.G, pure.B));
        }
    }

    /// <summary>Hue 0..360 → a deep, island-friendly colour.</summary>
    public static string FromHue(double hue)
    {
        double s = 0.55, v = 0.36;
        double c = v * s, x = c * (1 - Math.Abs(hue / 60 % 2 - 1)), m = v - c;
        (double r, double g, double b) = hue switch
        {
            < 60 => (c, x, 0d), < 120 => (x, c, 0d), < 180 => (0d, c, x),
            < 240 => (0d, x, c), < 300 => (x, 0d, c), _ => (c, 0d, x)
        };
        return $"#{(int)((r + m) * 255):X2}{(int)((g + m) * 255):X2}{(int)((b + m) * 255):X2}";
    }
}
