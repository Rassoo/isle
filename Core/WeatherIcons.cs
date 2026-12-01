using System.Windows;
using System.Windows.Media;

namespace Isle.Core;

/// <summary>
/// Clean vector weather icons (drawn here, not emoji): sun, moon, cloud, sun behind a cloud,
/// rain, snow, sleet, thunder, fog. Same look at every size and in every theme.
/// </summary>
public static class WeatherIcons
{
    private static readonly Dictionary<string, DrawingImage> Cache = new();

    private static readonly Brush Sun = Frozen(Color.FromRgb(0xFF, 0xCC, 0x2E));
    private static readonly Brush Moon = Frozen(Color.FromRgb(0xE8, 0xE6, 0xF0));
    private static readonly Brush Cloud = Frozen(Color.FromRgb(0xF2, 0xF2, 0xF7));
    private static readonly Brush CloudDark = Frozen(Color.FromRgb(0xC7, 0xC9, 0xD1));
    private static readonly Brush Rain = Frozen(Color.FromRgb(0x5A, 0xC8, 0xFA));
    private static readonly Brush Snow = Frozen(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly Brush Fog = Frozen(Color.FromRgb(0xC7, 0xC9, 0xD1));

    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    /// <summary>The kind of picture for a MET Norway symbol code ("partlycloudy_night", "lightrain", …).</summary>
    public static string Kind(string sym)
    {
        sym ??= "";
        bool night = sym.EndsWith("_night") || sym.EndsWith("_polartwilight");
        if (sym.Contains("thunder")) return "thunder";
        if (sym.Contains("sleet")) return "sleet";
        if (sym.Contains("snow")) return "snow";
        if (sym.Contains("rain") || sym.Contains("drizzle")) return "rain";
        if (sym.Contains("fog")) return "fog";
        if (sym.StartsWith("clearsky")) return night ? "moon" : "sun";
        if (sym.StartsWith("fair") || sym.StartsWith("partlycloudy")) return night ? "mooncloud" : "suncloud";
        if (sym.StartsWith("cloudy")) return "cloud";
        return "cloud";
    }

    public static ImageSource Get(string sym)
    {
        var kind = Kind(sym);
        if (Cache.TryGetValue(kind, out var img)) return img;
        var g = new DrawingGroup();
        switch (kind)
        {
            case "sun": DrawSun(g, 12, 12, 1.0); break;
            case "moon": DrawMoon(g, 12, 12, 1.0); break;
            case "suncloud": DrawSun(g, 8.5, 8.5, 0.68); DrawCloud(g, 2.5, 3, 0.85, Cloud); break;
            case "mooncloud": DrawMoon(g, 8.5, 8.5, 0.62); DrawCloud(g, 2.5, 3, 0.85, Cloud); break;
            case "cloud": DrawCloud(g, 0, 0, 1.0, Cloud); break;
            case "rain": DrawCloud(g, 0, -3.5, 1.0, CloudDark); Drops(g, Rain); break;
            case "snow": DrawCloud(g, 0, -3.5, 1.0, CloudDark); Flakes(g); break;
            case "sleet": DrawCloud(g, 0, -3.5, 1.0, CloudDark); Drops(g, Rain, only: 2); Flakes(g, only: 1); break;
            case "thunder":
                DrawCloud(g, 0, -3.5, 1.0, CloudDark);
                g.Children.Add(new GeometryDrawing(Sun, null, Geometry.Parse("M 12.6,14.2 L 9.2,19.4 L 11.6,19.4 L 10.6,23.4 L 14.8,17.6 L 12.3,17.6 L 13.6,14.2 Z")));
                break;
            case "fog":
                var pen = new Pen(Fog, 1.8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                for (int i = 0; i < 4; i++)
                {
                    double y = 6 + i * 4, off = i % 2 == 0 ? 0 : 2;
                    g.Children.Add(new GeometryDrawing(null, pen, new LineGeometry(new Point(3 + off, y), new Point(21 - (2 - off), y))));
                }
                break;
        }
        // fixed 24×24 box so every icon lines up the same
        g.Children.Insert(0, new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));
        g.Freeze();
        img = new DrawingImage(g);
        img.Freeze();
        Cache[kind] = img;
        return img;
    }

    private static void DrawSun(DrawingGroup g, double cx, double cy, double s)
    {
        g.Children.Add(new GeometryDrawing(Sun, null, new EllipseGeometry(new Point(cx, cy), 4.3 * s, 4.3 * s)));
        var pen = new Pen(Sun, 1.9 * s) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        for (int i = 0; i < 8; i++)
        {
            double a = i * Math.PI / 4, c = Math.Cos(a), n = Math.Sin(a);
            g.Children.Add(new GeometryDrawing(null, pen,
                new LineGeometry(new Point(cx + c * 6.9 * s, cy + n * 6.9 * s), new Point(cx + c * 9.3 * s, cy + n * 9.3 * s))));
        }
    }

    private static void DrawMoon(DrawingGroup g, double cx, double cy, double s)
    {
        var moon = new CombinedGeometry(GeometryCombineMode.Exclude,
            new EllipseGeometry(new Point(cx, cy), 8 * s, 8 * s),
            new EllipseGeometry(new Point(cx + 4.6 * s, cy - 3.4 * s), 6.8 * s, 6.8 * s));
        g.Children.Add(new GeometryDrawing(Moon, null, moon));
    }

    private static void DrawCloud(DrawingGroup g, double dx, double dy, double s, Brush fill)
    {
        Geometry E(double x, double y, double r) => new EllipseGeometry(new Point(dx + x * s + (1 - s) * 12, dy + y * s + (1 - s) * 16), r * s, r * s);
        var body = new RectangleGeometry(new Rect(dx + 4 * s + (1 - s) * 12, dy + 13 * s + (1 - s) * 16, 16 * s, 6.5 * s), 3.25 * s, 3.25 * s);
        Geometry cloud = new CombinedGeometry(GeometryCombineMode.Union, body, E(9, 13.5, 4.4));
        cloud = new CombinedGeometry(GeometryCombineMode.Union, cloud, E(14, 11.6, 5.6));
        g.Children.Add(new GeometryDrawing(fill, null, cloud));
    }

    private static void Drops(DrawingGroup g, Brush b, int only = 3)
    {
        var pen = new Pen(b, 1.8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        double[] xs = { 8.5, 12.5, 16.5 };
        for (int i = 0; i < only; i++)
            g.Children.Add(new GeometryDrawing(null, pen, new LineGeometry(new Point(xs[i] + 1, 18), new Point(xs[i] - 0.6, 21.8))));
    }

    private static void Flakes(DrawingGroup g, int only = 3)
    {
        double[] xs = { 8.5, 12.5, 16.5 };
        int start = 3 - only;
        for (int i = start; i < 3; i++)
            g.Children.Add(new GeometryDrawing(Snow, null, new EllipseGeometry(new Point(xs[i], 19.5 + (i % 2) * 1.8), 1.35, 1.35)));
    }
}
