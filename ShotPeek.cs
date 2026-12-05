using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Isle.Core;

namespace Isle;

/// <summary>
/// A second, tiny island that pops up next to the main one after a screenshot or a recording: drag the picture straight
/// into a chat or a folder, click it to open, or just let it go away by itself. Hovering keeps it.
/// </summary>
public class ShotPeek : Window
{
    private static ShotPeek _current;
    private readonly DispatcherTimer _life = new();
    private readonly string _path;

    public static void Show(string path, BitmapSource thumb, string title, string sub, Rect besideIsland, int seconds, string side = "right", double size = 1)
    {
        _current?.Close();
        _current = new ShotPeek(path, thumb, title, sub, besideIsland, seconds, side, size);
        _current.Show();
    }

    public static void CloseCurrent() => _current?.Close();

    private Border _body;
    private ScaleTransform _scale;
    private TranslateTransform _move;
    private string _side = "right";
    private bool _leaving;

    private void Appear()
    {
        var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.45 };
        var glide = new CubicEase { EasingMode = EasingMode.EaseOut };
        var t = TimeSpan.FromMilliseconds(460);
        _body.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.35, 1, t) { EasingFunction = spring });
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.35, 1, t) { EasingFunction = spring });
        _move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(380)) { EasingFunction = glide });
        _move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(380)) { EasingFunction = glide });
    }

    /// <summary>Goes back into the big island, then closes.</summary>
    private void Dismiss()
    {
        if (_leaving) return;
        _leaving = true;
        _life.Stop();
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var t = TimeSpan.FromMilliseconds(220);
        var fade = new DoubleAnimation(0, t) { EasingFunction = ease };
        fade.Completed += (_, _) => Close();
        _body.BeginAnimation(OpacityProperty, fade);
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.4, t) { EasingFunction = ease });
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.4, t) { EasingFunction = ease });
        _move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(_side == "left" ? 30 : _side == "below" ? 0 : -30, t) { EasingFunction = ease });
        _move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(_side == "below" ? -18 : 0, t) { EasingFunction = ease });
    }

    private ShotPeek(string path, BitmapSource thumb, string title, string sub, Rect island, int seconds, string side, double size)
    {
        _path = path;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        Closed += (_, _) => { _life.Stop(); if (_current == this) _current = null; };

        var pic = new Border
        {
            Width = 84, Height = 52, CornerRadius = new CornerRadius(11), Cursor = Cursors.Hand,
            Background = thumb != null ? new ImageBrush(thumb) { Stretch = Stretch.UniformToFill } : new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2E)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255)), BorderThickness = new Thickness(1),
            ToolTip = Loc.T("Drag into a chat or a folder · click to open")
        };
        Point? down = null;
        pic.MouseLeftButtonDown += (_, e) => { down = e.GetPosition(pic); pic.CaptureMouse(); e.Handled = true; };
        pic.MouseMove += (_, e) =>
        {
            if (down == null || e.LeftButton != MouseButtonState.Pressed || (e.GetPosition(pic) - down.Value).Length < 5) return;
            down = null;
            pic.ReleaseMouseCapture();
            try { DragDrop.DoDragDrop(pic, new DataObject(DataFormats.FileDrop, new[] { _path }), DragDropEffects.Copy); } catch { }
        };
        pic.MouseLeftButtonUp += (_, _) =>
        {
            pic.ReleaseMouseCapture();
            if (down == null) return;
            down = null;
            Services.LauncherService.Open(_path);
            Dismiss();
        };

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 6, 0), MaxWidth = 170 };
        text.Children.Add(new TextBlock { Text = title, Foreground = Brushes.White, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = sub, Foreground = new SolidColorBrush(Color.FromArgb(0x99, 255, 255, 255)), FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis });

        Button Glyph(string g, string tip, Action a)
        {
            var b = new Button
            {
                Content = new TextBlock { Text = g, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 11, Foreground = Brushes.White },
                Width = 28, Height = 28, Margin = new Thickness(2, 0, 0, 0), Cursor = Cursors.Hand, ToolTip = Loc.T(tip), Focusable = false,
                Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
                    "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Button'>" +
                    "<Border x:Name='b' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' CornerRadius='14' Background='#26FFFFFF'><ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/></Border>" +
                    "<ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Background' Value='#40FFFFFF'/></Trigger></ControlTemplate.Triggers></ControlTemplate>")
            };
            b.Click += (_, _) => a();
            return b;
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(pic);
        row.Children.Add(text);
        row.Children.Add(Glyph("", "Show in folder", () => { try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{_path}\""); } catch { }; Dismiss(); }));
        row.Children.Add(Glyph("", "Close", Dismiss));

        var body = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0, 0, 0)), CornerRadius = new CornerRadius(20), Padding = new Thickness(6, 6, 8, 6), Child = row,
            Margin = new Thickness(10), RenderTransformOrigin = new Point(0, 0.5), Opacity = 0,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.45 }
        };
        if (Math.Abs(size - 1) > 0.01) body.LayoutTransform = new ScaleTransform(size, size);
        // dragging the black part moves the little island itself
        body.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource == body || e.OriginalSource is TextBlock) try { DragMove(); } catch { } };
        Content = body;
        _body = body;
        _scale = new ScaleTransform(0.35, 0.35);
        _move = new TranslateTransform();
        var tg = new TransformGroup(); tg.Children.Add(_scale); tg.Children.Add(_move);
        body.RenderTransform = tg;
        Left = -32000;      // off screen until it's placed: no flash in the corner

        Loaded += (_, _) =>
        {
            // next to the main island: on its right, on its left, or just under it
            var src = PresentationSource.FromVisual(this);
            double k = src?.CompositionTarget?.TransformFromDevice.M11 ?? 1;
            switch (side)
            {
                case "left":
                    Left = island.Left * k - ActualWidth - 2;
                    Top = island.Top * k - 10 + Math.Max(0, (island.Height * k - (ActualHeight - 20)) / 2);
                    body.RenderTransformOrigin = new Point(1, 0.5);
                    break;
                case "below":
                    Left = (island.Left + island.Width / 2) * k - ActualWidth / 2;
                    Top = island.Bottom * k - 4;
                    body.RenderTransformOrigin = new Point(0.5, 0);
                    break;
                default:
                    Left = island.Right * k + 2;
                    Top = island.Top * k - 10 + Math.Max(0, (island.Height * k - (ActualHeight - 20)) / 2);
                    break;
            }
            _side = side;
            // it starts small, tucked against the big island, then springs out of it
            _move.X = side == "left" ? 40 : side == "below" ? 0 : -40;
            _move.Y = side == "below" ? -24 : 0;
            // the first frames go out only once the window is really on screen — before, the animation ran unseen
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(Appear));
        };
        SourceInitialized += (_, _) => Native.HideFromCapture(new WindowInteropHelper(this).Handle, true);

        if (seconds > 0)
        {
            _life.Interval = TimeSpan.FromSeconds(seconds);
            _life.Tick += (_, _) => { if (!IsMouseOver) Dismiss(); };
            _life.Start();
            MouseLeave += (_, _) => { _life.Stop(); _life.Interval = TimeSpan.FromSeconds(Math.Min(seconds, 3)); _life.Start(); };
        }
    }
}
