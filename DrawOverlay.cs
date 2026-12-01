using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Isle.Core;

namespace Isle;

/// <summary>
/// Draw on top of everything: pen, highlighter, arrow, box, ellipse; a wobbly line drawn with the pen snaps into a clean
/// arrow, a rough loop into a box or an ellipse ("Smart shapes"). Ctrl+Z undoes, Esc closes,
/// "Copy" puts the screen with the drawing on the clipboard.
/// </summary>
public class DrawOverlay : Window
{
    public static bool IsOpen { get; private set; }
    private static DrawOverlay _current;

    private readonly InkCanvas _ink = new() { Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), Cursor = Cursors.Pen, UseCustomCursor = true };
    private readonly Int32Rect _vs = ScreenCapture.VirtualScreen;
    private readonly Action<BitmapSource> _onCopy;
    private readonly Border _bar;
    private string _tool = "pen";
    private Color _color = Color.FromRgb(0xFF, 0x45, 0x3A);
    private double _size = 4;
    private bool _smart = true;

    private static readonly Color[] Palette =
    {
        Color.FromRgb(0xFF, 0x45, 0x3A), Color.FromRgb(0xFF, 0x9F, 0x0A), Color.FromRgb(0xFF, 0xD6, 0x0A),
        Color.FromRgb(0x30, 0xD1, 0x58), Color.FromRgb(0x0A, 0x84, 0xFF), Color.FromRgb(0xBF, 0x5A, 0xF2),
        Colors.White, Color.FromRgb(0x1C, 0x1C, 0x1E)
    };

    public static void Toggle(Action<BitmapSource> onCopy)
    {
        if (_current != null) { _current.Close(); return; }
        _current = new DrawOverlay(onCopy);
        _current.Show();
    }

    private DrawOverlay(Action<BitmapSource> onCopy)
    {
        _onCopy = onCopy;
        IsOpen = true;
        Closed += (_, _) => { IsOpen = false; _current = null; };
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");

        var root = new Grid();
        root.Children.Add(_ink);
        // a thin frame so it's clear you're in drawing mode
        root.Children.Add(new Border { BorderBrush = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0x45, 0x3A)), BorderThickness = new Thickness(2), IsHitTestVisible = false });
        _bar = BuildBar();
        var barHost = new Canvas();
        barHost.Children.Add(_bar);
        root.Children.Add(barHost);
        Content = root;

        _ink.StrokeCollected += OnStroke;
        ApplyTool();

        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            Native.SetWindowPos(h, Native.HWND_TOPMOST, _vs.X, _vs.Y, _vs.Width, _vs.Height, 0x0040);
        };
        Loaded += (_, _) =>
        {
            // toolbar on top of the monitor the mouse is on
            var p = Mouse.GetPosition(this);
            _bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double x = p.X - _bar.DesiredSize.Width / 2;
            var mons = Native.Monitors();
            var src = PresentationSource.FromVisual(this);
            double k = src?.CompositionTarget?.TransformFromDevice.M11 ?? 1;
            var m = mons.FirstOrDefault(mm => (p.X / k + _vs.X) >= mm.Left && (p.X / k + _vs.X) < mm.Right);
            if (m != null) x = ((m.Left + m.Right) / 2.0 - _vs.X) * k - _bar.DesiredSize.Width / 2;
            Canvas.SetLeft(_bar, Math.Max(10, x));
            Canvas.SetTop(_bar, ((m?.WorkTop ?? 0) - _vs.Y) * k + 60);
            Activate();
            Focus();
        };
        PreviewKeyDown += OnKey;
    }

    // ---------------- toolbar ----------------

    private readonly Dictionary<string, Border> _toolButtons = new();
    private readonly List<Border> _colorDots = new();

    private Border BuildBar()
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        Border Btn(string glyph, string tip, Action click, string toolKey = null)
        {
            var b = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(10), Margin = new Thickness(2, 0, 2, 0), Cursor = Cursors.Hand,
                                 Background = Brushes.Transparent, ToolTip = Loc.T(tip),
                                 Child = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 15, Foreground = Brushes.White,
                                                         HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            b.MouseEnter += (_, _) => { if (toolKey != _tool) b.Background = new SolidColorBrush(Color.FromArgb(0x26, 255, 255, 255)); };
            b.MouseLeave += (_, _) => { if (toolKey != _tool) b.Background = Brushes.Transparent; };
            b.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
            if (toolKey != null) _toolButtons[toolKey] = b;
            return b;
        }
        Border Sep() => new() { Width = 1, Height = 22, Background = new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255)), Margin = new Thickness(6, 0, 6, 0) };

        sp.Children.Add(Btn("", "Pen", () => SetTool("pen"), "pen"));
        sp.Children.Add(Btn("", "Highlighter", () => SetTool("marker"), "marker"));
        sp.Children.Add(Btn("", "Arrow", () => SetTool("arrow"), "arrow"));
        sp.Children.Add(Btn("", "Box", () => SetTool("rect"), "rect"));
        sp.Children.Add(Btn("", "Ellipse", () => SetTool("ellipse"), "ellipse"));
        sp.Children.Add(Btn("", "Eraser", () => SetTool("erase"), "erase"));
        sp.Children.Add(Sep());
        foreach (var c in Palette)
        {
            var cc = c;
            var dot = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Background = new SolidColorBrush(c), Margin = new Thickness(3, 0, 3, 0),
                                   Cursor = Cursors.Hand, BorderBrush = Brushes.White, BorderThickness = new Thickness(c == _color ? 2 : 0) };
            dot.MouseLeftButtonUp += (_, e) => { e.Handled = true; _color = cc; foreach (var d in _colorDots) d.BorderThickness = new Thickness(0); dot.BorderThickness = new Thickness(2); ApplyTool(); };
            _colorDots.Add(dot);
            sp.Children.Add(dot);
        }
        sp.Children.Add(Sep());
        var sizes = new[] { (2.5, "Thin"), (4.0, "Medium"), (8.0, "Thick") };
        foreach (var (sz, tip) in sizes)
        {
            var s = sz;
            var b = new Border { Width = 26, Height = 34, Cursor = Cursors.Hand, Background = Brushes.Transparent, ToolTip = Loc.T(tip),
                                 Child = new Border { Width = s + 4, Height = s + 4, CornerRadius = new CornerRadius((s + 4) / 2), Background = Brushes.White,
                                                      HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            b.MouseLeftButtonUp += (_, e) => { e.Handled = true; _size = s; ApplyTool(); };
            sp.Children.Add(b);
        }
        sp.Children.Add(Sep());
        var smart = Btn("", "Smart shapes: a rough line becomes a clean arrow, a rough loop a box or an ellipse", () => { }, null);
        void PaintSmart() => smart.Background = _smart ? new SolidColorBrush(Color.FromArgb(0x66, 0x8E, 0x8C, 0xF8)) : Brushes.Transparent;
        smart.MouseLeftButtonUp += (_, _) => { _smart = !_smart; PaintSmart(); };
        smart.MouseLeave += (_, _) => PaintSmart();
        PaintSmart();
        sp.Children.Add(smart);
        sp.Children.Add(Btn("", "Undo (Ctrl+Z)", Undo));
        sp.Children.Add(Btn("", "Clear", () => _ink.Strokes.Clear()));
        sp.Children.Add(Btn("", "Copy the screen with the drawing", CopyShot));
        sp.Children.Add(Btn("", "Close (Esc)", Close));

        var bar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1C, 0x1C, 0x1E)), CornerRadius = new CornerRadius(16), Padding = new Thickness(8, 6, 8, 6),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255)), BorderThickness = new Thickness(1), Child = sp,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.5 }
        };
        // the bar can be dragged by its empty edges
        bar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource != bar) return;
            var start = e.GetPosition(this);
            double l = Canvas.GetLeft(bar), t = Canvas.GetTop(bar);
            bar.CaptureMouse();
            MouseEventHandler move = null;
            move = (_, me) => { var p = me.GetPosition(this); Canvas.SetLeft(bar, l + p.X - start.X); Canvas.SetTop(bar, t + p.Y - start.Y); };
            bar.MouseMove += move;
            bar.MouseLeftButtonUp += (_, _) => { bar.MouseMove -= move; bar.ReleaseMouseCapture(); };
        };
        return bar;
    }

    private void SetTool(string t) { _tool = t; ApplyTool(); }

    private void ApplyTool()
    {
        foreach (var (k, b) in _toolButtons)
            b.Background = k == _tool ? new SolidColorBrush(Color.FromArgb(0x4D, 255, 255, 255)) : Brushes.Transparent;
        if (_tool == "erase") { _ink.EditingMode = InkCanvasEditingMode.EraseByStroke; _ink.Cursor = Cursors.Cross; return; }
        _ink.EditingMode = InkCanvasEditingMode.Ink;
        _ink.Cursor = Cursors.Pen;
        bool marker = _tool == "marker";
        _ink.DefaultDrawingAttributes = new DrawingAttributes
        {
            Color = marker ? Color.FromArgb(0xFF, _color.R, _color.G, _color.B) : _color,
            Width = marker ? _size * 4 : _size, Height = marker ? _size * 4 : _size,
            IsHighlighter = marker, FitToCurve = !marker, StylusTip = marker ? StylusTip.Rectangle : StylusTip.Ellipse,
            IgnorePressure = true
        };
    }

    // ---------------- shapes ----------------

    private void OnStroke(object sender, InkCanvasStrokeCollectedEventArgs e)
    {
        var pts = e.Stroke.StylusPoints.Select(p => new Point(p.X, p.Y)).ToList();
        if (pts.Count < 2) return;
        string shape = _tool switch { "arrow" => "arrow", "rect" => "rect", "ellipse" => "ellipse", _ => null };
        if (shape == null && _smart && _tool == "pen") shape = Recognize(pts);
        if (shape == null) return;
        var built = Build(shape, pts, e.Stroke.DrawingAttributes);
        if (built == null) return;
        _ink.Strokes.Remove(e.Stroke);
        _ink.Strokes.Add(built);      // one undo step for the whole shape
    }

    /// <summary>Straight-ish line → arrow, closed loop → box or ellipse, anything else stays a free line.</summary>
    internal static string Recognize(List<Point> p)
    {
        double len = 0;
        for (int i = 1; i < p.Count; i++) len += (p[i] - p[i - 1]).Length;
        double chord = (p[^1] - p[0]).Length;
        var b = Bounds(p);
        double size = Math.Max(b.Width, b.Height);
        if (len < 30) return null;
        if (chord / len > 0.9) return "arrow";                                // nearly straight
        if (chord < size * 0.25 && b.Width > 20 && b.Height > 20)            // ends near the start: a loop
        {
            // corners: points close to the bounding box corners → box, otherwise ellipse
            var corners = new[] { b.TopLeft, b.TopRight, b.BottomLeft, b.BottomRight };
            double near = corners.Average(c => p.Min(q => (q - c).Length)) / size;
            return near < 0.12 ? "rect" : "ellipse";
        }
        return null;
    }

    private static Rect Bounds(List<Point> p) =>
        new(new Point(p.Min(q => q.X), p.Min(q => q.Y)), new Point(p.Max(q => q.X), p.Max(q => q.Y)));

    internal static Stroke Build(string shape, List<Point> p, DrawingAttributes da)
    {
        var a = da.Clone();
        a.FitToCurve = false;
        var pts = new StylusPointCollection();
        void Add(Point q) => pts.Add(new StylusPoint(q.X, q.Y));
        switch (shape)
        {
            case "arrow":
            {
                Point s = p[0], e = p[^1];
                var v = e - s;
                if (v.Length < 8) return null;
                v.Normalize();
                double head = Math.Max(14, a.Width * 4);
                var n = new Vector(-v.Y, v.X);
                Point h1 = e - v * head + n * head * 0.55, h2 = e - v * head - n * head * 0.55;
                Add(s); Add(e); Add(h1); Add(e); Add(h2);
                a.StylusTip = StylusTip.Ellipse;
                break;
            }
            case "rect":
            {
                var b = Bounds(p);
                Add(b.TopLeft); Add(b.TopRight); Add(b.BottomRight); Add(b.BottomLeft); Add(b.TopLeft);
                break;
            }
            case "ellipse":
            {
                var b = Bounds(p);
                var c = new Point(b.X + b.Width / 2, b.Y + b.Height / 2);
                for (int i = 0; i <= 72; i++)
                {
                    double t = i * Math.PI * 2 / 72;
                    Add(new Point(c.X + Math.Cos(t) * b.Width / 2, c.Y + Math.Sin(t) * b.Height / 2));
                }
                break;
            }
        }
        return new Stroke(pts, a);
    }

    // ---------------- keys, undo, copy ----------------

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) { Undo(); e.Handled = true; }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { CopyShot(); e.Handled = true; }
        else if (e.Key == Key.Delete) { _ink.Strokes.Clear(); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.None)
        {
            switch (e.Key)
            {
                case Key.P: SetTool("pen"); break;
                case Key.H: SetTool("marker"); break;
                case Key.A: SetTool("arrow"); break;
                case Key.R: SetTool("rect"); break;
                case Key.O: SetTool("ellipse"); break;
                case Key.E: SetTool("erase"); break;
            }
        }
    }

    private void Undo()
    {
        if (_ink.Strokes.Count == 0) return;
        // simplest reliable undo: take back the newest stroke (shapes are a single stroke)
        _ink.Strokes.RemoveAt(_ink.Strokes.Count - 1);
    }

    /// <summary>The screen as it is now, with the drawing on top, to the clipboard.</summary>
    private void CopyShot()
    {
        _bar.Visibility = Visibility.Hidden;
        Opacity = 0;
        Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(120);
            var screen = ScreenCapture.Capture(_vs);
            Opacity = 1;
            _bar.Visibility = Visibility.Visible;
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawImage(screen, new Rect(0, 0, screen.PixelWidth, screen.PixelHeight));
                // ink is in this window's units; the screenshot is in pixels
                double sx = screen.PixelWidth / Math.Max(1, ActualWidth), sy = screen.PixelHeight / Math.Max(1, ActualHeight);
                dc.PushTransform(new ScaleTransform(sx, sy));
                _ink.Strokes.Draw(dc);
                dc.Pop();
            }
            var rtb = new RenderTargetBitmap(screen.PixelWidth, screen.PixelHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            _onCopy?.Invoke(rtb);
        });
    }
}
