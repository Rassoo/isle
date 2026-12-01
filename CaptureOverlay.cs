using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Isle.Core;

namespace Isle;

/// <summary>Full-screen frozen snapshot: drag to select an area, or (picker mode) move to read a colour.</summary>
public class CaptureOverlay : Window
{
    private readonly BitmapSource _shot;
    private readonly byte[] _px;
    private readonly bool _picker;
    private readonly Action<BitmapSource> _onArea;
    private readonly Action<Color> _onColor;
    private readonly Int32Rect _vs;

    private readonly Canvas _canvas = new();
    private readonly System.Windows.Shapes.Path _dim = new() { Fill = new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0)) };
    private readonly Rectangle _sel = new() { Stroke = Brushes.White, StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 4, 3 } };
    private readonly Border _sizeTag = new() { Background = new SolidColorBrush(Color.FromArgb(0xE6, 0, 0, 0)), CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 3, 7, 3) };
    private readonly TextBlock _sizeText = new() { Foreground = Brushes.White, FontSize = 12 };
    private readonly Border _hint = new() { Background = new SolidColorBrush(Color.FromArgb(0xE6, 0, 0, 0)), CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 8, 14, 8) };

    // picker
    private readonly Border _lens = new() { Width = 132, Height = 160, CornerRadius = new CornerRadius(14), Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1E)), BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255)), BorderThickness = new Thickness(1) };
    private readonly Image _lensImg = new() { Width = 110, Height = 110, Stretch = Stretch.Fill };
    private readonly TextBlock _lensText = new() { Foreground = Brushes.White, FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Border _swatch = new() { Width = 14, Height = 14, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 6, 0) };

    private Point? _start;

    public static bool IsOpen { get; private set; }

    private CaptureOverlay(BitmapSource shot, bool picker, string hint, Action<BitmapSource> onArea, Action<Color> onColor)
    {
        IsOpen = true;
        Closed += (_, _) => IsOpen = false;
        _shot = shot;
        _picker = picker;
        _onArea = onArea;
        _onColor = onColor;
        _vs = ScreenCapture.VirtualScreen;
        if (picker) _px = ScreenCapture.Pixels(shot);

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Cursor = Cursors.Cross;
        Background = Brushes.Black;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");

        var root = new Grid();
        root.Children.Add(new Image { Source = shot, Stretch = Stretch.Fill });
        root.Children.Add(_canvas);
        Content = root;

        if (!picker)
        {
            _dim.Data = new RectangleGeometry(new Rect(0, 0, 10000, 10000));
            _canvas.Children.Add(_dim);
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
            Canvas.SetLeft(_hint, Math.Max(10, (ActualWidth - 330) / 2));
            Canvas.SetTop(_hint, 24);
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        MouseRightButtonUp += (_, _) => Close();
        MouseLeftButtonDown += OnDown;
        MouseMove += OnMove;
        MouseLeftButtonUp += OnUp;
    }

    public static void SelectArea(string hint, Action<BitmapSource> done)
    {
        var shot = ScreenCapture.CaptureAll();
        new CaptureOverlay(shot, false, hint, done, null).Show();
    }

    public static void PickColor(Action<Color> done)
    {
        var shot = ScreenCapture.CaptureAll();
        new CaptureOverlay(shot, true, "Click to copy the colour · Esc to cancel", null, done).Show();
    }

    private double Sx => _shot.PixelWidth / Math.Max(1, ActualWidth);
    private double Sy => _shot.PixelHeight / Math.Max(1, ActualHeight);

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (_picker)
        {
            var c = ColorAt(e.GetPosition(this));
            Close();
            _onColor?.Invoke(c);
            return;
        }
        _start = e.GetPosition(this);
        CaptureMouse();
        _hint.Visibility = Visibility.Collapsed;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_picker) { UpdateLens(p); return; }
        if (_start == null) return;
        var r = new Rect(_start.Value, p);
        Canvas.SetLeft(_sel, r.X); Canvas.SetTop(_sel, r.Y);
        _sel.Width = r.Width; _sel.Height = r.Height;
        _sel.Visibility = _sizeTag.Visibility = Visibility.Visible;
        _dim.Data = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight)), new RectangleGeometry(r));
        _sizeText.Text = $"{Math.Round(r.Width * Sx)} × {Math.Round(r.Height * Sy)}";
        Canvas.SetLeft(_sizeTag, r.X);
        Canvas.SetTop(_sizeTag, r.Y > 30 ? r.Y - 28 : r.Bottom + 6);
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (_picker || _start == null) return;
        ReleaseMouseCapture();
        var r = new Rect(_start.Value, e.GetPosition(this));
        _start = null;
        Close();
        int x = (int)Math.Round(r.X * Sx), y = (int)Math.Round(r.Y * Sy);
        int w = (int)Math.Round(r.Width * Sx), h = (int)Math.Round(r.Height * Sy);
        x = Math.Clamp(x, 0, _shot.PixelWidth - 1); y = Math.Clamp(y, 0, _shot.PixelHeight - 1);
        w = Math.Clamp(w, 0, _shot.PixelWidth - x); h = Math.Clamp(h, 0, _shot.PixelHeight - y);
        if (w < 4 || h < 4) return;   // a click, not a selection
        var crop = new CroppedBitmap(_shot, new Int32Rect(x, y, w, h));
        crop.Freeze();
        _onArea?.Invoke(crop);
    }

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
