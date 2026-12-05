using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Isle.Core;

namespace Isle;

/// <summary>
/// Full-screen frozen snapshot: drag to select an area, or (picker mode) move to read a colour.
/// After selecting, the area can be marked up right where it is (arrow, box, pen, highlighter, blur, text, numbered steps).
///
/// Speed: Isle renders in software (so NVIDIA doesn't take it for a game), so the overlay is built to redraw as
/// little as possible: a dimmed copy of the screen that never changes, and a bright copy clipped to the selection —
/// moving the mouse only repaints the selection's edges, not the whole screen.
/// </summary>
public class CaptureOverlay : Window
{
    private readonly BitmapSource _shot;
    private readonly byte[] _px;
    private readonly bool _picker;
    private readonly Action<BitmapSource> _onArea;
    private readonly Action<Color> _onColor;
    private readonly Int32Rect _vs;

    private readonly Canvas _canvas = new();
    private readonly Image _bright = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly RectangleGeometry _brightClip = new(new Rect(0, 0, 0, 0));
    private readonly Rectangle _sel = new() { Stroke = Brushes.White, StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 4, 3 }, IsHitTestVisible = false };
    private readonly Border _sizeTag = new() { Background = new SolidColorBrush(Color.FromArgb(0xE6, 0, 0, 0)), CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 3, 7, 3), IsHitTestVisible = false };
    private readonly TextBlock _sizeText = new() { Foreground = Brushes.White, FontSize = 12 };
    private readonly Border _hint = new() { Background = new SolidColorBrush(Color.FromArgb(0xE6, 0, 0, 0)), CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 8, 14, 8), IsHitTestVisible = false };
    private readonly Rectangle _cross = new() { Width = 1, Fill = new SolidColorBrush(Color.FromArgb(0x55, 255, 255, 255)), IsHitTestVisible = false };
    private readonly Rectangle _crossH = new() { Height = 1, Fill = new SolidColorBrush(Color.FromArgb(0x55, 255, 255, 255)), IsHitTestVisible = false };

    // picker
    private readonly Border _lens = new() { Width = 132, Height = 160, CornerRadius = new CornerRadius(14), Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1E)), BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255)), BorderThickness = new Thickness(1) };
    private readonly Image _lensImg = new() { Width = 110, Height = 110, Stretch = Stretch.Fill };
    private readonly TextBlock _lensText = new() { Foreground = Brushes.White, FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Border _swatch = new() { Width = 14, Height = 14, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 6, 0) };

    private Point? _start;

    public static bool IsOpen { get; private set; }

    private CaptureOverlay(BitmapSource shot, byte[] px, bool picker, string hint, Action<BitmapSource> onArea, Action<Color> onColor, bool annotate = false)
    {
        IsOpen = true;
        Closed += (_, _) => IsOpen = false;
        _annotate = annotate;
        _shot = shot;
        _px = px;
        _picker = picker;
        _onArea = onArea;
        _onColor = onColor;
        _vs = ScreenCapture.VirtualScreen;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Cursor = Cursors.Cross;
        Background = Brushes.Black;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        UseLayoutRounding = true;

        var root = new Grid();
        // the dimmed screen is made once, as a picture: before, a see-through black layer was blended over the whole
        // screenshot again on every move — slow with big or several screens (laggy selection, freezes)
        var baseImg = new Image { Source = picker || px == null ? shot : Dimmed(shot, px), Stretch = Stretch.Fill, IsHitTestVisible = false };
        RenderOptions.SetBitmapScalingMode(baseImg, BitmapScalingMode.LowQuality);
        root.Children.Add(baseImg);
        if (!picker)
        {
            // the bright selection on top of the dimmed screen
            _bright.Source = shot;
            _bright.Clip = _brightClip;
            RenderOptions.SetBitmapScalingMode(_bright, BitmapScalingMode.LowQuality);
            root.Children.Add(_bright);
        }
        root.Children.Add(_canvas);
        Content = root;

        if (!picker)
        {
            _canvas.Children.Add(_cross);
            _canvas.Children.Add(_crossH);
            _canvas.Children.Add(_sel);
            _sizeTag.Child = _sizeText;
            _canvas.Children.Add(_sizeTag);
            _sel.Visibility = _sizeTag.Visibility = Visibility.Collapsed;
        }
        else
        {
            RenderOptions.SetBitmapScalingMode(_lensImg, BitmapScalingMode.NearestNeighbor);
            var st = new StackPanel { Margin = new Thickness(10) };
            var frame = new Grid { Width = 110, Height = 110 };
            frame.Children.Add(_lensImg);
            frame.Children.Add(new Rectangle { Width = 10, Height = 10, Stroke = Brushes.White, StrokeThickness = 1.5 });
            frame.Clip = new RectangleGeometry(new Rect(0, 0, 110, 110), 8, 8);
            st.Children.Add(frame);
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
            row.Children.Add(_swatch);
            row.Children.Add(_lensText);
            st.Children.Add(row);
            _lens.Child = st;
            _canvas.Children.Add(_lens);
        }

        _hint.Child = new TextBlock { Text = hint, Foreground = Brushes.White, FontSize = 13 };
        _canvas.Children.Add(_hint);

        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            Native.HideFromCapture(h, true);
            Native.SetWindowPos(h, Native.HWND_TOPMOST, _vs.X, _vs.Y, _vs.Width, _vs.Height, 0x0040 /*SWP_SHOWWINDOW*/);
        };
        Loaded += (_, _) =>
        {
            Activate();
            Focus();
            Keyboard.Focus(this);
            _hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var p = Mouse.GetPosition(this);
            // hint on the monitor the mouse is on
            double cx = p.X;
            foreach (var m in Native.Monitors())
            {
                double l = (m.Left - _vs.X) / Sx, r = (m.Right - _vs.X) / Sx;
                if (p.X >= l && p.X < r) { cx = (l + r) / 2; Canvas.SetTop(_hint, (m.Top - _vs.Y) / Sy + 52); break; }
            }
            Canvas.SetLeft(_hint, Math.Max(10, cx - _hint.DesiredSize.Width / 2));
            if (!_picker) MoveCross(p);
        };
        PreviewKeyDown += OnKey;
        MouseRightButtonUp += (_, _) => { if (!_annotating) Close(); };
        MouseLeftButtonDown += OnDown;
        MouseMove += OnMove;
        MouseLeftButtonUp += OnUp;
    }

    public static void SelectArea(string hint, Action<BitmapSource> done, bool annotate = false, Action<BitmapSource> copyText = null)
    {
        var shot = ScreenCapture.Capture(ScreenCapture.VirtualScreen, out var px);
        var o = new CaptureOverlay(shot, px, false, hint, done, null, annotate) { _copyText = copyText };
        o.Show();
    }

    private Action<BitmapSource> _copyText;

    /// <summary>Choose an area (or click for a whole monitor) and get it back in screen pixels — for recording.</summary>
    /// <summary>
    /// Choosing what to record: drag an area, or press "This screen" / "All screens" on the bar; the bar also picks the sound.
    /// </summary>
    public static void SelectRegion(string hint, Action<Int32Rect> done, string audio = null, Action<string> audioChanged = null,
                                    List<(string Name, string Id)> mics = null, string mic = null, Action<string> micChanged = null)
    {
        var shot = ScreenCapture.Capture(ScreenCapture.VirtualScreen, out var px);
        var o = new CaptureOverlay(shot, px, false, hint, null, null, false);
        o._onRegion = done;
        o._audio = audio;
        o._audioChanged = audioChanged;
        o._mics = mics; o._mic = mic ?? ""; o._micChanged = micChanged;
        o.Loaded += (_, _) => o.RecordBar();
        o.Show();
    }

    private string _audio;
    private Action<string> _audioChanged;
    private List<(string Name, string Id)> _mics;
    private string _mic;
    private Action<string> _micChanged;

    private void RecordBar()
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        Border Chip(string glyph, string text, Action click, bool on = false)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            if (glyph != null) row.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) });
            row.Children.Add(new TextBlock { Text = Loc.T(text), Foreground = Brushes.White, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
            var b = new Border
            {
                Child = row, Padding = new Thickness(12, 7, 12, 7), CornerRadius = new CornerRadius(10), Margin = new Thickness(2, 0, 2, 0), Cursor = Cursors.Hand,
                Background = on ? new SolidColorBrush(Color.FromArgb(0x4D, 255, 255, 255)) : new SolidColorBrush(Color.FromArgb(0x1A, 255, 255, 255))
            };
            b.MouseLeftButtonDown += (_, e) => e.Handled = true;
            b.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
            return b;
        }
        sp.Children.Add(Chip("\uE7F4", "This screen", () => RecordMonitor(false)));
        sp.Children.Add(Chip("\uE7F8", "All screens", () => RecordMonitor(true)));
        sp.Children.Add(new Border { Width = 1, Height = 22, Background = new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255)), Margin = new Thickness(8, 0, 8, 0) });
        sp.Children.Add(new TextBlock { Text = Loc.T("Sound") + ":", Foreground = new SolidColorBrush(Color.FromArgb(0xAA, 255, 255, 255)), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
        var sound = new StackPanel { Orientation = Orientation.Horizontal };
        void Sounds()
        {
            sound.Children.Clear();
            foreach (var (label, val, g) in new[] { ("None", "none", "\uE74F"), ("PC", "pc", "\uE7F5"), ("Microphone", "mic", "\uE720"), ("PC + mic", "pcmic", "\uE767") })
            {
                var v = val;
                sound.Children.Add(Chip(g, label, () => { _audio = v; _audioChanged?.Invoke(v); Sounds(); }, _audio == v));
            }
        }
        Sounds();
        sp.Children.Add(sound);
        // which microphone: a small chip with a menu, shown while the sound includes the microphone
        if (_mics is { Count: > 0 })
        {
            Border micChip = null;
            List<string> Chosen() => (_mic ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries).ToList();
            string MicName()
            {
                var ch = Chosen().Select(id => _mics.FirstOrDefault(m => m.Id == id).Name).Where(n => n != null).ToList();
                return ch.Count == 0 ? Loc.T("Default microphone") : ch.Count == 1 ? ch[0] : string.Format(Loc.T("{0} microphones"), ch.Count);
            }
            void Paint()
            {
                var nm = MicName();
                ((TextBlock)((StackPanel)micChip.Child).Children[1]).Text = nm.Length > 26 ? nm[..25] + "…" : nm;
                micChip.Visibility = _audio is "mic" or "pcmic" ? Visibility.Visible : Visibility.Collapsed;
            }
            micChip = Chip("\uE720", "Default microphone", () =>
            {
                var menu = new ContextMenu { PlacementTarget = micChip, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
                // several can be ticked: they're all recorded together
                var def = new MenuItem { Header = Loc.T("Default microphone"), IsCheckable = true, IsChecked = Chosen().Count == 0, StaysOpenOnClick = true };
                var items = new List<MenuItem>();
                void Save() { _micChanged?.Invoke(_mic); Paint(); def.IsChecked = Chosen().Count == 0; foreach (var it in items) it.IsChecked = Chosen().Contains((string)it.Tag); }
                def.Click += (_, _) => { _mic = ""; Save(); };
                menu.Items.Add(def);
                foreach (var m in _mics)
                {
                    var mi = new MenuItem { Header = m.Name, IsCheckable = true, IsChecked = Chosen().Contains(m.Id), StaysOpenOnClick = true, Tag = m.Id };
                    mi.Click += (_, _) =>
                    {
                        var set = Chosen();
                        if (!set.Remove((string)mi.Tag)) set.Add((string)mi.Tag);
                        _mic = string.Join("|", set);
                        Save();
                    };
                    items.Add(mi);
                    menu.Items.Add(mi);
                }
                menu.IsOpen = true;
            });
            ((StackPanel)micChip.Child).Children.Add(new TextBlock { Text = "\uE70D", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 8, Foreground = Brushes.White, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) });
            sp.Children.Add(micChip);
            var oldChanged = _audioChanged;
            _audioChanged = v => { oldChanged?.Invoke(v); Paint(); };
            Paint();
        }
        var bar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1C, 0x1C, 0x1E)), CornerRadius = new CornerRadius(14), Padding = new Thickness(6),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255)), BorderThickness = new Thickness(1), Child = sp, Cursor = Cursors.Arrow
        };
        bar.MouseLeftButtonDown += (_, e) => e.Handled = true;
        bar.MouseLeftButtonUp += (_, e) => e.Handled = true;
        _recBar = bar;
        _canvas.Children.Add(bar);
        bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(bar, Canvas.GetLeft(_hint) + _hint.DesiredSize.Width / 2 - bar.DesiredSize.Width / 2);
        Canvas.SetTop(bar, Canvas.GetTop(_hint) + 48);
    }

    private Border _recBar;

    private void RecordMonitor(bool all)
    {
        Int32Rect r;
        if (all) r = _vs;
        else
        {
            var p = Mouse.GetPosition(this);
            var m = Native.Monitors().FirstOrDefault(mm => p.X >= (mm.Left - _vs.X) / Sx && p.X < (mm.Right - _vs.X) / Sx && p.Y >= (mm.Top - _vs.Y) / Sy && p.Y < (mm.Bottom - _vs.Y) / Sy)
                    ?? Native.Monitors().FirstOrDefault(mm => mm.Primary);
            if (m == null) { Close(); return; }
            r = new Int32Rect(m.Left, m.Top, m.Right - m.Left, m.Bottom - m.Top);
        }
        var cb = _onRegion;
        Close();
        cb?.Invoke(r);
    }

    private Action<Int32Rect> _onRegion;

    public static void PickColor(Action<Color> done)
    {
        var shot = ScreenCapture.Capture(ScreenCapture.VirtualScreen, out var px);
        new CaptureOverlay(shot, px, true, Loc.T("Click to copy the colour · Esc to cancel"), null, done).Show();
    }

    private double Sx => _shot.PixelWidth / Math.Max(1, ActualWidth);
    private double Sy => _shot.PixelHeight / Math.Max(1, ActualHeight);

    private void MoveCross(Point p)
    {
        Canvas.SetLeft(_cross, Math.Round(p.X)); _cross.Height = ActualHeight;
        Canvas.SetTop(_crossH, Math.Round(p.Y)); _crossH.Width = ActualWidth;
    }

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (_annotating) { MarkDown(e); return; }
        if (_picker)
        {
            var c = ColorAt(e.GetPosition(this));
            Close();
            _onColor?.Invoke(c);
            return;
        }
        _start = e.GetPosition(this);
        CaptureMouse();
        _hint.Visibility = _cross.Visibility = _crossH.Visibility = Visibility.Collapsed;
        if (_recBar != null) _recBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>The screenshot at half brightness, computed in parallel straight from the pixels.</summary>
    private static BitmapSource Dimmed(BitmapSource shot, byte[] px)
    {
        var dim = new byte[px.Length];
        int stride = shot.PixelWidth * 4, rows = shot.PixelHeight;
        System.Threading.Tasks.Parallel.For(0, (rows + 63) / 64, chunk =>
        {
            int from = chunk * 64 * stride, to = Math.Min(rows, (chunk + 1) * 64) * stride;
            var a = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(px.AsSpan(from, to - from));
            var b = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(dim.AsSpan(from, to - from));
            for (int i = 0; i < a.Length; i++) b[i] = (a[i] >> 1) & 0x7F7F7F7Fu;
        });
        var bs = BitmapSource.Create(shot.PixelWidth, rows, 96, 96, PixelFormats.Bgr32, null, dim, stride);
        bs.Freeze();
        return bs;
    }

    // mouse moves come much faster than the screen redraws (1000+ a second with a gaming mouse): only the latest
    // position is used, once per frame
    private Point _movePt;
    private bool _moveQueued;

    private void OnMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_annotating) { MarkMove(p); return; }
        _movePt = p;
        if (_moveQueued) return;
        _moveQueued = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() => { _moveQueued = false; MoveTo(_movePt); }));
    }

    private void MoveTo(Point p)
    {
        if (!IsLoaded || _annotating || !IsMouseCaptured && _start != null) return;
        if (_picker) { UpdateLens(p); return; }
        if (_start == null) { MoveCross(p); return; }
        var sel = new Rect(_start.Value, p);
        if (sel.Width < 3 && sel.Height < 3) return;          // not a drag yet: no "0 × 0"
        ShowSelection(sel);
    }

    private void ShowSelection(Rect r)
    {
        r = new Rect(Math.Round(r.X), Math.Round(r.Y), Math.Round(r.Width), Math.Round(r.Height));
        Canvas.SetLeft(_sel, r.X); Canvas.SetTop(_sel, r.Y);
        _sel.Width = r.Width; _sel.Height = r.Height;
        _sel.Visibility = _sizeTag.Visibility = Visibility.Visible;
        _brightClip.Rect = r;
        _sizeText.Text = $"{Math.Round(r.Width * Sx)} × {Math.Round(r.Height * Sy)}";
        Canvas.SetLeft(_sizeTag, r.X);
        Canvas.SetTop(_sizeTag, r.Y > 30 ? r.Y - 28 : r.Bottom + 6);
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (_annotating) { MarkUp(e.GetPosition(this)); return; }
        if (_picker || _start == null) return;
        ReleaseMouseCapture();
        var r = new Rect(_start.Value, e.GetPosition(this));
        _start = null;
        if (r.Width * Sx < 4 || r.Height * Sy < 4)
        {
            // a click, not a drag: take the whole monitor under the mouse
            var p = e.GetPosition(this);
            var m = Native.Monitors().FirstOrDefault(mm => p.X >= (mm.Left - _vs.X) / Sx && p.X < (mm.Right - _vs.X) / Sx && p.Y >= (mm.Top - _vs.Y) / Sy && p.Y < (mm.Bottom - _vs.Y) / Sy);
            if (m == null) { Close(); return; }
            r = new Rect((m.Left - _vs.X) / Sx, (m.Top - _vs.Y) / Sy, (m.Right - m.Left) / Sx, (m.Bottom - m.Top) / Sy);
            if (_onRegion != null) { RecordMonitor(false); return; }
            ShowSelection(r);
        }
        if (_annotate) { StartMarkup(new Rect(Math.Round(r.X), Math.Round(r.Y), Math.Round(r.Width), Math.Round(r.Height))); return; }
        Close();
        Deliver(r, false);
    }

    private Int32Rect PixelRect(Rect r)
    {
        int x = (int)Math.Round(r.X * Sx), y = (int)Math.Round(r.Y * Sy);
        int w = (int)Math.Round(r.Width * Sx), h = (int)Math.Round(r.Height * Sy);
        x = Math.Clamp(x, 0, _shot.PixelWidth - 1); y = Math.Clamp(y, 0, _shot.PixelHeight - 1);
        w = Math.Clamp(w, 1, _shot.PixelWidth - x); h = Math.Clamp(h, 1, _shot.PixelHeight - y);
        return new Int32Rect(x, y, w, h);
    }

    private void Deliver(Rect r, bool withMarks)
    {
        var pr = PixelRect(r);
        if (pr.Width < 4 || pr.Height < 4) return;
        if (_onRegion != null) { _onRegion(new Int32Rect(pr.X + _vs.X, pr.Y + _vs.Y, pr.Width, pr.Height)); return; }
        BitmapSource result = new CroppedBitmap(_shot, pr);
        if (withMarks && _marks != null && _marks.Children.Count > 0)
        {
            // the marks layer is exactly the selection, in DIPs: render it at the screen's pixel density on top of the crop
            var marks = new RenderTargetBitmap(pr.Width, pr.Height, 96 * Sx, 96 * Sy, PixelFormats.Pbgra32);
            marks.Render(_marks);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawImage(result, new Rect(0, 0, pr.Width, pr.Height));
                dc.DrawImage(marks, new Rect(0, 0, pr.Width, pr.Height));
            }
            var rtb = new RenderTargetBitmap(pr.Width, pr.Height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            result = rtb;
        }
        result.Freeze();
        _onArea?.Invoke(result);
    }

    // =====================================================================
    //  Mark-up (Island-style): right on the frozen selection
    // =====================================================================

    private readonly bool _annotate;
    private bool _annotating;
    private Rect _selRect;
    private Canvas _marks;              // selection-sized layer; everything drawn lives here, in selection coordinates
    private Border _marksHost;
    private Border _toolbar;
    private string _tool = "arrow";
    private Color _color = Color.FromRgb(0xFF, 0x45, 0x3A);
    private double _thick = 4;
    private int _step;
    private readonly Dictionary<string, Border> _toolBtns = new();
    private readonly List<Border> _dots = new();
    private readonly List<Border> _sizes = new();
    private readonly Stack<UIElement> _undo = new();

    // the shape being drawn
    private Point _p0;
    private bool _dragging;
    private System.Windows.Shapes.Path _livePath;
    private PolyLineSegment _livePoly;
    private Rectangle _liveRect;
    private Border _liveBlur;
    private TextBox _editing;

    private static readonly Color[] Palette =
    {
        Color.FromRgb(0xFF, 0x45, 0x3A), Color.FromRgb(0xFF, 0x9F, 0x0A), Color.FromRgb(0xFF, 0xD6, 0x0A),
        Color.FromRgb(0x30, 0xD1, 0x58), Color.FromRgb(0x0A, 0x84, 0xFF), Color.FromRgb(0xBF, 0x5A, 0xF2), Colors.White, Color.FromRgb(0x1C, 0x1C, 0x1E)
    };

    private static readonly (string Key, string Glyph, string Tip)[] Tools =
    {
        ("arrow", "", "Arrow (A)"), ("rect", "", "Box (R)"), ("pen", "", "Pen (P)"),
        ("marker", "", "Highlighter (H)"), ("blur", "", "Blur (B) — hides text, faces, numbers"),
        ("text", "", "Text (T)"), ("step", "", "Numbered steps (N): 1, 2, 3…"),
    };

    private void StartMarkup(Rect r)
    {
        _annotating = true;
        _selRect = r;
        _hint.Visibility = Visibility.Collapsed;
        _marks = new Canvas { Width = r.Width, Height = r.Height, Background = Brushes.Transparent, ClipToBounds = true };
        _marksHost = new Border { Child = _marks, Width = r.Width, Height = r.Height, Cursor = Cursors.Cross };
        Canvas.SetLeft(_marksHost, r.X); Canvas.SetTop(_marksHost, r.Y);
        _canvas.Children.Add(_marksHost);
        Cursor = Cursors.Arrow;

        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        Border Btn(string glyph, string tip, Action click, string key = null, Brush bg = null)
        {
            var b = new Border
            {
                Width = 32, Height = 32, CornerRadius = new CornerRadius(9), Margin = new Thickness(1, 0, 1, 0), Cursor = Cursors.Hand,
                Background = bg ?? Brushes.Transparent, ToolTip = Loc.T(tip),
                Child = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14, Foreground = Brushes.White,
                                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            b.MouseLeftButtonDown += (_, e) => e.Handled = true;
            b.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
            if (key != null)
            {
                _toolBtns[key] = b;
                b.MouseEnter += (_, _) => { if (_tool != key) b.Background = new SolidColorBrush(Color.FromArgb(0x22, 255, 255, 255)); };
                b.MouseLeave += (_, _) => { if (_tool != key) b.Background = Brushes.Transparent; };
            }
            return b;
        }
        Border Sep() => new() { Width = 1, Height = 20, Background = new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255)), Margin = new Thickness(5, 0, 5, 0) };

        foreach (var (key, glyph, tip) in Tools)
        {
            var k = key;
            sp.Children.Add(Btn(glyph, tip, () => SetTool(k), k));
        }
        sp.Children.Add(Sep());
        foreach (var c in Palette)
        {
            var cc = c;
            var dot = new Border
            {
                Width = 16, Height = 16, CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(c), Margin = new Thickness(3, 0, 3, 0), Cursor = Cursors.Hand,
                BorderBrush = Brushes.White, BorderThickness = new Thickness(c == _color ? 2 : (c.R + c.G + c.B < 120 ? 1 : 0))
            };
            dot.MouseLeftButtonDown += (_, e) => e.Handled = true;
            dot.MouseLeftButtonUp += (_, e) => { e.Handled = true; _color = cc; PaintDots(); if (_editing != null) _editing.Foreground = new SolidColorBrush(cc); };
            dot.Tag = c;
            _dots.Add(dot);
            sp.Children.Add(dot);
        }
        sp.Children.Add(Sep());
        foreach (var (sz, tip) in new[] { (2.5, "Thin"), (4.0, "Medium"), (7.0, "Thick") })
        {
            var s = sz;
            var b = new Border
            {
                Width = 24, Height = 32, Cursor = Cursors.Hand, Background = Brushes.Transparent, ToolTip = Loc.T(tip), Tag = s, CornerRadius = new CornerRadius(8),
                Child = new Border { Width = s + 3, Height = s + 3, CornerRadius = new CornerRadius((s + 3) / 2), Background = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            b.MouseLeftButtonDown += (_, e) => e.Handled = true;
            b.MouseLeftButtonUp += (_, e) => { e.Handled = true; _thick = s; PaintSizes(); };
            _sizes.Add(b);
            sp.Children.Add(b);
        }
        sp.Children.Add(Sep());
        if (_copyText != null)
            sp.Children.Add(Btn("\uE8C8", "Copy the text in this area", CopyTextAndClose));
        sp.Children.Add(Btn("\uE7A7", "Undo (Ctrl+Z)", Undo));
        sp.Children.Add(Btn("", "Cancel (Esc)", Close));
        sp.Children.Add(Btn("", "Save (Enter)", Finish, null, new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF))));

        _toolbar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1C, 0x1C, 0x1E)), CornerRadius = new CornerRadius(14), Padding = new Thickness(6, 5, 6, 5),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255)), BorderThickness = new Thickness(1), Child = sp,
            Cursor = Cursors.Arrow
        };
        _toolbar.MouseLeftButtonDown += (_, e) => e.Handled = true;
        _toolbar.MouseLeftButtonUp += (_, e) => e.Handled = true;
        _canvas.Children.Add(_toolbar);
        _toolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double tw = _toolbar.DesiredSize.Width, th = _toolbar.DesiredSize.Height;
        double tx = Math.Clamp(r.X + r.Width / 2 - tw / 2, 8, Math.Max(8, ActualWidth - tw - 8));
        // under the selection, else above it, else inside at the bottom
        double ty = r.Bottom + 10 + th < ActualHeight ? r.Bottom + 10 : r.Y - th - 10 > 0 ? r.Y - th - 10 : r.Bottom - th - 10;
        Canvas.SetLeft(_toolbar, tx); Canvas.SetTop(_toolbar, ty);
        PaintSizes();
        SetTool("arrow");
    }

    private void PaintDots()
    {
        foreach (var d in _dots)
        {
            var c = (Color)d.Tag;
            d.BorderThickness = new Thickness(c == _color ? 2 : (c.R + c.G + c.B < 120 ? 1 : 0));
        }
    }

    private void PaintSizes()
    {
        foreach (var b in _sizes) b.Background = (double)b.Tag == _thick ? new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255)) : Brushes.Transparent;
    }

    private void SetTool(string t)
    {
        CommitText();
        _tool = t;
        foreach (var (k, b) in _toolBtns) b.Background = k == t ? new SolidColorBrush(Color.FromArgb(0x4D, 255, 255, 255)) : Brushes.Transparent;
        if (_marksHost != null) _marksHost.Cursor = t == "text" ? Cursors.IBeam : t == "step" ? Cursors.Hand : Cursors.Cross;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (_editing != null)
        {
            // typing a label: Enter / Esc finish the label (Shift+Enter = new line)
            if (e.Key == Key.Escape || (e.Key == Key.Enter && Keyboard.Modifiers != ModifierKeys.Shift)) { CommitText(); e.Handled = true; }
            return;
        }
        if (e.Key == Key.Escape) { Close(); e.Handled = true; return; }
        if (!_annotating) return;
        if (e.Key == Key.Enter) { Finish(); e.Handled = true; }
        else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) { Undo(); e.Handled = true; }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { Finish(); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.None)
        {
            string t = e.Key switch { Key.A => "arrow", Key.R => "rect", Key.P => "pen", Key.H => "marker", Key.B => "blur", Key.T => "text", Key.N => "step", _ => null };
            if (t != null) { SetTool(t); e.Handled = true; }
        }
    }

    private Point Local(Point window) => new(window.X - _selRect.X, window.Y - _selRect.Y);
    private bool Inside(Point window) => _selRect.Contains(window);

    private void MarkDown(MouseButtonEventArgs e)
    {
        var w = e.GetPosition(this);
        if (!Inside(w)) { CommitText(); return; }
        var p = Local(w);
        if (_editing != null) { CommitText(); if (_tool == "text") return; }
        var brush = new SolidColorBrush(_color);
        switch (_tool)
        {
            case "text":
                StartText(p);
                return;
            case "step":
                AddStep(p);
                return;
            case "arrow":
                _livePath = new System.Windows.Shapes.Path { Fill = brush, Stroke = brush, StrokeThickness = _thick, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                Add(_livePath);
                break;
            case "pen":
            case "marker":
            {
                bool marker = _tool == "marker";
                _livePoly = new PolyLineSegment { IsSmoothJoin = true };
                var fig = new PathFigure { StartPoint = p, IsFilled = false };
                fig.Segments.Add(_livePoly);
                var geo = new PathGeometry(); geo.Figures.Add(fig);
                _livePath = new System.Windows.Shapes.Path
                {
                    Data = geo, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                    Stroke = marker ? new SolidColorBrush(Color.FromArgb(0x70, _color.R, _color.G, _color.B)) : brush,
                    StrokeThickness = marker ? _thick * 4.5 : _thick
                };
                if (marker) _livePath.StrokeStartLineCap = _livePath.StrokeEndLineCap = PenLineCap.Flat;
                Add(_livePath);
                break;
            }
            case "rect":
                _liveRect = new Rectangle { Stroke = brush, StrokeThickness = _thick, RadiusX = 3, RadiusY = 3 };
                Add(_liveRect);
                break;
            case "blur":
                _liveBlur = new Border { ClipToBounds = true, BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 255, 255, 255)), BorderThickness = new Thickness(1) };
                Add(_liveBlur);
                break;
        }
        _p0 = p;
        _dragging = true;
        Mouse.Capture(this);
        MarkMove(w);
    }

    private void MarkMove(Point w)
    {
        if (!_dragging) return;
        var p = Local(w);
        p = new Point(Math.Clamp(p.X, 0, _selRect.Width), Math.Clamp(p.Y, 0, _selRect.Height));
        var box = new Rect(_p0, p);
        // Shift: straight lines / squares
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        switch (_tool)
        {
            case "arrow":
                if (shift) p = Snap45(_p0, p);
                _livePath.Data = ArrowGeometry(_p0, p, _thick);
                break;
            case "pen":
            case "marker":
                if (shift && _tool == "marker") { _livePoly.Points.Clear(); _livePoly.Points.Add(new Point(p.X, _p0.Y)); }
                else _livePoly.Points.Add(p);
                break;
            case "rect":
                if (shift) box = new Rect(_p0, new Point(_p0.X + Math.Sign(p.X - _p0.X) * Math.Max(Math.Abs(p.X - _p0.X), Math.Abs(p.Y - _p0.Y)), _p0.Y + Math.Sign(p.Y - _p0.Y) * Math.Max(Math.Abs(p.X - _p0.X), Math.Abs(p.Y - _p0.Y))));
                Canvas.SetLeft(_liveRect, box.X); Canvas.SetTop(_liveRect, box.Y);
                _liveRect.Width = box.Width; _liveRect.Height = box.Height;
                break;
            case "blur":
                Canvas.SetLeft(_liveBlur, box.X); Canvas.SetTop(_liveBlur, box.Y);
                _liveBlur.Width = box.Width; _liveBlur.Height = box.Height;
                break;
        }
    }

    private void MarkUp(Point w)
    {
        if (!_dragging) return;
        _dragging = false;
        Mouse.Capture(null);
        var p = Local(w);
        switch (_tool)
        {
            case "arrow":
                if ((p - _p0).Length < 6) Remove(_livePath);
                break;
            case "pen":
            case "marker":
                if (_livePoly.Points.Count == 0) Remove(_livePath);
                break;
            case "rect":
                if (_liveRect.Width < 4 || _liveRect.Height < 4) Remove(_liveRect);
                break;
            case "blur":
                if (_liveBlur.Width < 6 || _liveBlur.Height < 6) { Remove(_liveBlur); break; }
                FillBlur(_liveBlur);
                break;
        }
        _livePath = null; _livePoly = null; _liveRect = null; _liveBlur = null;
    }

    private static Point Snap45(Point a, Point b)
    {
        var v = b - a;
        double ang = Math.Round(Math.Atan2(v.Y, v.X) / (Math.PI / 4)) * (Math.PI / 4);
        return a + new Vector(Math.Cos(ang), Math.Sin(ang)) * v.Length;
    }

    /// <summary>A clean arrow: a line and a filled head that grows with the thickness.</summary>
    private static Geometry ArrowGeometry(Point a, Point b, double thick)
    {
        var v = b - a;
        double len = v.Length;
        var g = new StreamGeometry();
        if (len < 1) return g;
        v /= len;
        double head = Math.Min(len * 0.6, 10 + thick * 3.2);
        var n = new Vector(-v.Y, v.X);
        Point baseC = b - v * head * 0.85;
        using (var c = g.Open())
        {
            c.BeginFigure(a, false, false);
            c.LineTo(baseC, true, true);
            c.BeginFigure(b, true, true);
            c.LineTo(b - v * head + n * head * 0.5, true, true);
            c.LineTo(b - v * head * 0.8, true, true);
            c.LineTo(b - v * head - n * head * 0.5, true, true);
        }
        g.Freeze();
        return g;
    }

    /// <summary>Blur: the pixels under the box, shrunk and blurred, so text inside can't be read back.</summary>
    private void FillBlur(Border b)
    {
        var r = new Rect(Canvas.GetLeft(b) + _selRect.X, Canvas.GetTop(b) + _selRect.Y, b.Width, b.Height);
        var pr = PixelRect(r);
        BitmapSource src = new CroppedBitmap(_shot, pr);
        // shrink hard first: what isn't there can't be un-blurred
        double k = Math.Clamp(14.0 / Math.Max(1, Math.Min(pr.Width, pr.Height)) * 3, 0.03, 0.25);
        src = new TransformedBitmap(src, new ScaleTransform(k, k));
        src.Freeze();
        // blurred once into a still picture: a live blur was worked out again every time anything near it redrew
        int bw = Math.Max(1, (int)Math.Ceiling(b.Width)), bh = Math.Max(1, (int)Math.Ceiling(b.Height));
        var img = new Image { Source = src, Stretch = Stretch.Fill, Width = bw + 24, Height = bh + 24,
                              Effect = new BlurEffect { Radius = 14, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance } };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        var host = new Canvas { Width = bw, Height = bh, ClipToBounds = true };
        Canvas.SetLeft(img, -12); Canvas.SetTop(img, -12);
        host.Children.Add(img);
        host.Measure(new Size(bw, bh)); host.Arrange(new Rect(0, 0, bw, bh)); host.UpdateLayout();
        var rtb = new RenderTargetBitmap(bw, bh, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(host);
        rtb.Freeze();
        b.BorderThickness = new Thickness(0);
        b.Child = new Image { Source = rtb, Stretch = Stretch.Fill };
    }

    private void StartText(Point p)
    {
        _editing = new TextBox
        {
            MinWidth = 60, FontSize = 18 + _thick * 1.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(_color),
            Background = new SolidColorBrush(Color.FromArgb(0x33, 0, 0, 0)), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromArgb(0x88, 255, 255, 255)),
            CaretBrush = Brushes.White, Padding = new Thickness(2, 0, 2, 0), AcceptsReturn = true, FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI")
        };
        Canvas.SetLeft(_editing, p.X); Canvas.SetTop(_editing, p.Y - (18 + _thick * 1.5) * 0.7);
        _marks.Children.Add(_editing);
        Dispatcher.InvokeAsync(() => { _editing?.Focus(); Keyboard.Focus(_editing); }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void CommitText()
    {
        var tb = _editing;
        if (tb == null) return;
        _editing = null;
        _marks.Children.Remove(tb);
        if (string.IsNullOrWhiteSpace(tb.Text)) { Keyboard.Focus(this); return; }
        var label = new TextBlock
        {
            Text = tb.Text, FontSize = tb.FontSize, FontWeight = tb.FontWeight, Foreground = tb.Foreground, FontFamily = tb.FontFamily,
            Padding = new Thickness(3, 1, 3, 1),
            // readable on any background: a soft dark halo
            Effect = new DropShadowEffect { Color = _color.R + _color.G + _color.B > 380 ? Colors.Black : Colors.White, BlurRadius = 6, ShadowDepth = 0, Opacity = 0.9 }
        };
        Canvas.SetLeft(label, Canvas.GetLeft(tb)); Canvas.SetTop(label, Canvas.GetTop(tb));
        Add(label);
        Keyboard.Focus(this);
    }

    private void AddStep(Point p)
    {
        _step++;
        double d = 22 + _thick * 2;
        bool light = _color.R * 0.3 + _color.G * 0.59 + _color.B * 0.11 > 170;
        var badge = new Border
        {
            Width = d, Height = d, CornerRadius = new CornerRadius(d / 2), Background = new SolidColorBrush(_color),
            BorderBrush = Brushes.White, BorderThickness = new Thickness(2),
            Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.45 },
            Child = new TextBlock { Text = _step.ToString(), Foreground = light ? Brushes.Black : Brushes.White, FontWeight = FontWeights.Bold, FontSize = d * 0.5,
                                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            Tag = "step"
        };
        Canvas.SetLeft(badge, p.X - d / 2); Canvas.SetTop(badge, p.Y - d / 2);
        Add(badge);
    }

    private void Add(UIElement el)
    {
        _marks.Children.Add(el);
        _undo.Push(el);
    }

    private void Remove(UIElement el)
    {
        _marks.Children.Remove(el);
        if (_undo.Count > 0 && _undo.Peek() == el) _undo.Pop();
    }

    private void Undo()
    {
        if (_editing != null) { _marks.Children.Remove(_editing); _editing = null; Keyboard.Focus(this); return; }
        if (_undo.Count == 0) return;
        var el = _undo.Pop();
        _marks.Children.Remove(el);
        if (el is Border { Tag: "step" }) _step = Math.Max(0, _step - 1);
    }

    /// <summary>Reads the text in the selection (Windows' own text recognition) and puts it on the clipboard.</summary>
    private void CopyTextAndClose()
    {
        var pr = PixelRect(_selRect);
        var crop = new CroppedBitmap(_shot, pr);
        crop.Freeze();
        var cb = _copyText;
        Close();
        cb?.Invoke(crop);
    }

    private void Finish()
    {
        CommitText();
        _toolbar.Visibility = Visibility.Collapsed;
        _marks.UpdateLayout();
        var r = _selRect;
        bool marks = _marks.Children.Count > 0;
        // render before closing: the marks layer must still be on screen
        var pr = PixelRect(r);
        if (pr.Width < 4 || pr.Height < 4) { Close(); return; }
        Deliver(r, marks);
        Close();
    }

    // =====================================================================

    private Color ColorAt(Point p)
    {
        int x = Math.Clamp((int)(p.X * Sx), 0, _shot.PixelWidth - 1);
        int y = Math.Clamp((int)(p.Y * Sy), 0, _shot.PixelHeight - 1);
        int i = (y * _shot.PixelWidth + x) * 4;
        return Color.FromRgb(_px[i + 2], _px[i + 1], _px[i]);
    }

    private void UpdateLens(Point p)
    {
        _hint.Visibility = Visibility.Collapsed;
        int cx = (int)(p.X * Sx), cy = (int)(p.Y * Sy);
        int x = Math.Clamp(cx - 5, 0, _shot.PixelWidth - 11), y = Math.Clamp(cy - 5, 0, _shot.PixelHeight - 11);
        _lensImg.Source = new CroppedBitmap(_shot, new Int32Rect(x, y, 11, 11));
        var c = ColorAt(p);
        _lensText.Text = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        _swatch.Background = new SolidColorBrush(c);
        double lx = p.X + 24, ly = p.Y + 24;
        if (lx + 140 > ActualWidth) lx = p.X - 156;
        if (ly + 170 > ActualHeight) ly = p.Y - 184;
        Canvas.SetLeft(_lens, lx);
        Canvas.SetTop(_lens, ly);
    }
}
