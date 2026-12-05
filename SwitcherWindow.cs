using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Isle.Core;
using Isle.Services;
using Ellipse = System.Windows.Shapes.Ellipse;

namespace Isle;

/// <summary>
/// A second, small island on another monitor (the DELL) that switches the inputs of the monitors:
/// e.g. VG27A → PC (DisplayPort) or PS5 (HDMI 1). Uses DDC/CI (VCP 0x60), the same channel as brightness.
/// </summary>
public class SwitcherWindow : Window
{
    private const double Ear = 10, CompactW = 230, CompactH = 30, OpenW = 430;

    private readonly IslandWindow _island;
    private readonly Settings _s;
    private readonly SystemControl _sys = new();
    private readonly System.Windows.Shapes.Path _shape = new() { Fill = Brushes.Black };
    private readonly Grid _pill = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Width = CompactW, Height = CompactH, Cursor = Cursors.Hand };
    private readonly Grid _compact = new() { Margin = new Thickness(Ear + 10, 0, Ear + 12, 0) };
    private readonly StackPanel _open = new() { Margin = new Thickness(Ear + 14, 12, Ear + 14, 14), Visibility = Visibility.Collapsed, Opacity = 0 };
    private readonly TextBlock _compactText = new() { FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Ellipse _stateDot = new() { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0) };
    private readonly DispatcherTimer _collapse = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(12) };

    private List<Mon> _mons = new();
    private static readonly Dictionary<string, string> CapsCache = new();
    private IntPtr _hwnd;
    private bool _expanded, _busy;
    private string _message;


    private sealed class Mon
    {
        public MonitorBrightness M;
        public string Name;
        public List<int> Inputs = new();
        public int? Current;
        public bool Lost;          // Windows no longer sees it (it is showing another device)
    }

    public SwitcherWindow(IslandWindow island, Settings settings)
    {
        _island = island;
        _s = settings;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Width = OpenW + 40;
        Height = 480;
        FontFamily = (FontFamily)FindResource("UiFont");
        Foreground = (Brush)FindResource("Fg");
        Title = "Isle monitors";

        _shape.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Direction = 270, Opacity = 0.45 };
        _pill.Children.Add(_shape);

        // compact: ● monitor · PC
        _compact.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _compact.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _compact.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var glyph = new TextBlock { Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) };
        _compact.Children.Add(glyph);
        Grid.SetColumn(_compactText, 1);
        _compact.Children.Add(_compactText);
        Grid.SetColumn(_stateDot, 2);
        _compact.Children.Add(_stateDot);
        _pill.Children.Add(_compact);
        _pill.Children.Add(_open);

        Content = new Grid { Children = { _pill } };
        _pill.SizeChanged += (_, _) => Shape();
        _pill.MouseEnter += (_, _) => { _collapse.Stop(); Expand(); };
        _pill.MouseLeave += (_, _) => _collapse.Start();
        // right-click: choose the screen it sits on (handy with three or more monitors)
        _pill.MouseRightButtonUp += (_, e) => { e.Handled = true; PlaceMenu(); };
        _collapse.Tick += (_, _) => { _collapse.Stop(); if (!_pill.IsMouseOver) Collapse(); };
        _poll.Tick += async (_, _) => await Refresh(readOnly: true);

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Native.MakeToolWindow(_hwnd, noActivate: true);
        };
        Loaded += async (_, _) =>
        {
            ApplyLook();
            Place();
            await Refresh(readOnly: false);
            _poll.Start();
        };
    }

    // ---------------- look: always the same as the main island ----------------

    private bool Capsule => _s.IslandShape == "Capsule";

    /// <summary>Copies the island's colour, theme, shape and transparency. Called whenever settings change.</summary>
    public void ApplyLook()
    {
        Theme.Install(Resources, Theme.IslandFill(_s.IslandTheme, _s.IslandColor));
        _shape.Fill = (Brush)Resources["IslandFill"];
        Native.HideFromCapture(_hwnd, _s.HideFromCapture);
        Foreground = (Brush)Resources["Fg"];
        _pill.Margin = new Thickness(0, Capsule ? 6 : 0, 0, 0);
        double sc = Math.Clamp(_s.Scale, 0.7, 1.6);           // same size as the main island
        _pill.LayoutTransform = Math.Abs(sc - 1) < 0.001 ? Transform.Identity : new ScaleTransform(sc, sc);
        Width = (OpenW + 40) * sc;
        Height = (_expanded ? 480 : 64) * sc;
        _pill.Opacity = _expanded ? 1 - Math.Clamp(_s.ExpandedTransparency, 0, 0.6) : 1 - Math.Clamp(_s.CollapsedTransparency, 0, 0.9);
        Shape();
        Render();
    }

    // ---------------- placement ----------------

    /// <summary>Top centre of the chosen monitor (the DELL by default: the one without the main island).</summary>
    private void PlaceMenu()
    {
        var menu = new ContextMenu { PlacementTarget = _pill, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.Items.Add(new MenuItem { Header = Loc.T("Show the switcher on"), IsEnabled = false });
        var mons = Native.Monitors();
        var names = DisplayLayout.FriendlyNames();
        void Item(string label, string value)
        {
            var mi = new MenuItem { Header = label, IsCheckable = true, IsChecked = (_s.SwitcherMonitor ?? "") == value };
            mi.Click += (_, _) => { _s.SwitcherMonitor = value; _island.SaveSettings(); Collapse(); Place(); };
            menu.Items.Add(mi);
        }
        Item(Loc.T("The other monitor"), "");
        for (int i = 0; i < mons.Count; i++)
        {
            names.TryGetValue(@"\\.\" + mons[i].Name, out var fn);
            var name = string.IsNullOrWhiteSpace(fn) ? $"{Loc.T("Monitor")} {i + 1}" : fn;
            Item($"{name} · {mons[i].Right - mons[i].Left}×{mons[i].Bottom - mons[i].Top}" + (mons[i].Primary ? " " + Loc.T("(main)") : ""), mons[i].Name);
        }
        menu.Items.Add(new Separator());
        var off = new MenuItem { Header = Loc.T("Hide the switcher") };
        off.Click += (_, _) => { _s.MonitorSwitcher = false; _island.SaveSettings(); _island.ApplySettings(); };
        menu.Items.Add(off);
        menu.IsOpen = true;
    }

    public void Place()
    {
        if (_hwnd == IntPtr.Zero) return;
        var mons = Native.Monitors();
        if (mons.Count == 0) return;
        Native.MonitorInfo host = null;
        if (!string.IsNullOrEmpty(_s.SwitcherMonitor)) host = mons.FirstOrDefault(m => m.Name == _s.SwitcherMonitor);
        if (host == null)
        {
            // default: the left-most monitor that is not the island's own
            var islandMon = _s.MonitorIndex >= 0 && _s.MonitorIndex < mons.Count ? mons[_s.MonitorIndex] : mons.FirstOrDefault(m => m.Primary) ?? mons[0];
            host = mons.Where(m => m != islandMon).OrderBy(m => m.Left).FirstOrDefault() ?? islandMon;
        }
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int winW = (int)Math.Round(Width * dpi);
        int x = host.Left + (host.Right - host.Left - winW) / 2;
        // the main island moved to this screen (that monitor shows a console): sit right next to it, on its left
        bool docked = _island.IslandMonitorLeft() == host.Left;
        _pill.HorizontalAlignment = docked ? HorizontalAlignment.Right : HorizontalAlignment.Center;
        if (docked) x = _island.PillLeftPx() - (int)Math.Round(4 * dpi) - winW;
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, host.Top, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    private bool _fullHidden;

    /// <summary>A video or game full screen on the switcher's monitor: step out of the way, like the island does.</summary>
    public void CheckFullscreen(bool allowed)
    {
        if (_hwnd == IntPtr.Zero) return;
        bool hide = allowed && !_expanded && Native.ForegroundIsFullscreen(_hwnd);
        if (hide == _fullHidden) return;
        _fullHidden = hide;
        BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(hide ? 0 : 1, TimeSpan.FromMilliseconds(200)));
        IsHitTestVisible = !hide;
        if (hide) Native.SetClickThrough(_hwnd, true); else Native.SetClickThrough(_hwnd, false);
    }

    public void KeepOnTop()
    {
        if (_hwnd == IntPtr.Zero || _fullHidden) return;
        Native.HideFromCapture(_hwnd, _s.HideFromCapture);
        if (!_expanded) Native.KeepOnTop(_hwnd);
    }

    // ---------------- data ----------------

    private async Task Refresh(bool readOnly)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var known = _mons;
            var fresh = await Task.Run(() =>
            {
                var list = new List<Mon>();
                foreach (var m in _sys.Monitors())
                {
                    var mon = new Mon { M = m, Name = m.Name };
                    if (!CapsCache.TryGetValue(m.Name, out var caps) || caps.Length == 0) CapsCache[m.Name] = caps = SystemControl.Capabilities(m);
                    var mt = Regex.Match(caps, @"\b60\(([^)]*)\)");
                    if (mt.Success)
                        foreach (var hex in mt.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                            if (int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int v)) mon.Inputs.Add(v);
                    mon.Current = SystemControl.CurrentInput(m);
                    if (mon.Inputs.Count > 1) list.Add(mon);
                }
                return list;
            });

            // a monitor that switched to the PS5 may vanish from Windows: keep showing it, marked as away
            foreach (var old in known)
                if (!fresh.Any(f => f.Name == old.Name))
                {
                    old.Lost = true;
                    fresh.Add(old);
                }
            _mons = fresh.OrderBy(m => m.M.Left).ToList();
            SeedLabels();
            ReportAway();
        }
        catch (Exception ex) { App.Log(ex); }
        finally { _busy = false; }
        Render();
    }

    /// <summary>First time we see a monitor: the input it shows Isle on is "PC". Other inputs get their names from the user.</summary>
    private void SeedLabels()
    {
        bool changed = false;
        foreach (var m in _mons.Where(x => !x.Lost && x.Current != null))
        {
            string pcKey = Key(m.Name, m.Current.Value);
            if (!_s.MonitorPcInput.ContainsKey(m.Name)) { _s.MonitorPcInput[m.Name] = m.Current.Value; changed = true; }
            if (!_s.InputLabels.ContainsKey(pcKey) && _s.MonitorPcInput[m.Name] == m.Current.Value) { _s.InputLabels[pcKey] = "PC"; changed = true; }
        }
        if (changed) _island.SaveSettings();
    }

    /// <summary>Tells the main island which screens are showing another device, so it can move to one you can see.</summary>
    private void ReportAway()
    {
        foreach (var m in _mons)
        {
            if (!_s.MonitorPcInput.TryGetValue(m.Name, out var pc)) continue;
            bool away = m.Lost || (m.Current != null && m.Current != pc);
            _island.SetMonitorAway(m.M.Left, away);
        }
    }

    private static string Key(string mon, int input) => $"{mon}|{input:X2}";

    private string Label(string mon, int input) =>
        _s.InputLabels.TryGetValue(Key(mon, input), out var l) && !string.IsNullOrWhiteSpace(l) ? l : SystemControl.InputName(input);

    // ---------------- switching ----------------

    private async void SwitchTo(Mon m, int input)
    {
        if (m.Current == input && !m.Lost) return;
        _message = $"{m.Name} → {Label(m.Name, input)}…";
        Render();
        bool ok = await Task.Run(() => SystemControl.SetInput(m.M, input));
        if (ok) { m.Current = input; _message = null; ReportAway(); }
        else _message = m.Lost
            ? Loc.T("Windows can't reach this monitor while it shows another device. Use its own buttons to come back once.")
            : Loc.T("The monitor didn't accept the command");
        Render();
        await Task.Delay(2500);       // the monitor needs a moment, and Windows may add/remove the display
        await Refresh(readOnly: true);
    }

    // ---------------- drawing ----------------

    private void Render()
    {
        var main = _mons.FirstOrDefault(m => _s.MonitorPcInput.ContainsKey(m.Name) && m.Current != _s.MonitorPcInput[m.Name])
                   ?? _mons.FirstOrDefault(m => !m.Lost && m.Inputs?.Count > 1)
                   ?? _mons.LastOrDefault();
        if (main == null)
        {
            _compactText.Text = Loc.T("Monitors");
            _stateDot.Fill = Brushes.Gray;
        }
        else
        {
            bool onPc = _s.MonitorPcInput.TryGetValue(main.Name, out var pc) && main.Current == pc;
            _compactText.Text = $"{Short(main.Name)} · {(main.Current is int c ? Label(main.Name, c) : "?")}";
            _stateDot.Fill = new SolidColorBrush(onPc ? Color.FromRgb(0x30, 0xD1, 0x58) : Color.FromRgb(0x0A, 0x84, 0xFF));
        }

        _open.Children.Clear();
        var head = new DockPanel { Margin = new Thickness(2, 0, 0, 10) };
        var gear = new Button { Style = (Style)FindResource("GlyphButton"), Content = "", FontSize = 11, ToolTip = Loc.T("Rename: right-click an input") };
        DockPanel.SetDock(gear, Dock.Right);
        head.Children.Add(gear);
        head.Children.Add(new TextBlock { Text = Loc.T("Monitors"), FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        _open.Children.Add(head);

        if (_mons.Count == 0)
            _open.Children.Add(new TextBlock { Text = Loc.T("No monitor answers over DDC/CI. Turn on DDC/CI in the monitor's menu."), TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("FgDim"), FontSize = 12 });

        foreach (var m in _mons)
        {
            var card = new Border { Background = (Brush)FindResource("Card"), CornerRadius = new CornerRadius(16), Padding = new Thickness(12, 9, 12, 10), Margin = new Thickness(0, 0, 0, 8) };
            var sp = new StackPanel();
            var title = new DockPanel();
            var now = new TextBlock
            {
                Text = m.Lost ? Loc.T("away") : m.Current is int c ? Label(m.Name, c) : "",
                FontSize = 11.5, Foreground = (Brush)FindResource("FgDim"), VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(now, Dock.Right);
            title.Children.Add(now);
            title.Children.Add(new TextBlock { Text = m.Name, FontSize = 13, FontWeight = FontWeights.SemiBold });
            sp.Children.Add(title);

            var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            var pcInput = _s.MonitorPcInput.TryGetValue(m.Name, out var pcv) ? pcv : -1;
            foreach (var input in m.Inputs.OrderBy(i => i == pcInput ? 0 : 1).ThenBy(i => i))
            {
                bool active = m.Current == input && !m.Lost;
                var b = new Button
                {
                    Style = (Style)FindResource("IsleButton"),
                    Padding = new Thickness(12, 6, 12, 6),
                    Margin = new Thickness(0, 0, 6, 6),
                    Background = active ? new SolidColorBrush(Color.FromRgb(0x7C, 0x83, 0xF5)) : (Brush)FindResource("CardHover"),
                    ToolTip = SystemControl.InputName(input) + " · " + Loc.T("right-click to rename"),
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children =
                        {
                            new TextBlock { Text = input == pcInput ? "" : InputGlyph(input), FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) },
                            new TextBlock { Text = Label(m.Name, input), FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }
                        }
                    }
                };
                var mm = m; int inp = input;
                b.Click += (_, _) => SwitchTo(mm, inp);
                b.MouseRightButtonUp += (_, e) => { e.Handled = true; Rename(b, mm, inp); };
                row.Children.Add(b);
            }
            sp.Children.Add(row);
            card.Child = sp;
            _open.Children.Add(card);
        }

        if (_message != null)
            _open.Children.Add(new TextBlock { Text = _message, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xB3, 0x40)), Margin = new Thickness(2, 2, 0, 0) });

        if (_expanded) Dispatcher.InvokeAsync(() => Animate(OpenW, OpenHeight()), DispatcherPriority.Loaded);
        else Animate(Math.Clamp(120 + Measure(_compactText.Text), CompactW, 320), CompactH);
    }

    private static string InputGlyph(int input) => input switch
    {
        0x11 or 0x12 => "",     // game console / HDMI
        0x0F or 0x10 => "",
        _ => ""
    };

    private static string Short(string name) => name.Replace("DELL ", "Dell ");

    private void Rename(Button b, Mon m, int input)
    {
        Native.MakeToolWindow(_hwnd, noActivate: false);
        Activate();
        var tb = new TextBox { Style = (Style)FindResource("IsleTextBox"), Text = Label(m.Name, input), MinWidth = 90, FontSize = 12 };
        var host = (Panel)b.Parent;
        int idx = host.Children.IndexOf(b);
        host.Children.RemoveAt(idx);
        host.Children.Insert(idx, tb);
        tb.Focus();
        tb.SelectAll();
        void Done(bool save)
        {
            if (save)
            {
                var t = tb.Text.Trim();
                if (t.Length == 0) _s.InputLabels.Remove(Key(m.Name, input)); else _s.InputLabels[Key(m.Name, input)] = t;
                _island.SaveSettings();
            }
            Native.MakeToolWindow(_hwnd, noActivate: true);
            Render();
        }
        tb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) Done(true); else if (e.Key == System.Windows.Input.Key.Escape) Done(false); };
        tb.LostFocus += (_, _) => Done(true);
    }

    private double OpenHeight()
    {
        _open.Measure(new Size(OpenW, double.PositiveInfinity));      // DesiredSize already includes the margins
        return Math.Min(_open.DesiredSize.Height + 4, Height - 20);
    }

    private double Measure(string s)
    {
        var ft = new FormattedText(s ?? "", System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), 12.5, Brushes.White,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        return ft.WidthIncludingTrailingWhitespace;
    }

    private void Expand()
    {
        if (_expanded) return;
        _expanded = true;
        Height = 480 * Math.Clamp(_s.Scale, 0.7, 1.6);
        _poll.Interval = TimeSpan.FromSeconds(3);
        _pill.Opacity = 1 - Math.Clamp(_s.ExpandedTransparency, 0, 0.6);
        _compact.Visibility = Visibility.Collapsed;
        _open.Visibility = Visibility.Visible;
        _open.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { BeginTime = TimeSpan.FromMilliseconds(90) });
        Render();
        _ = Refresh(readOnly: true);
    }

    private void Collapse()
    {
        if (!_expanded) return;
        _expanded = false;
        _poll.Interval = TimeSpan.FromSeconds(12);     // monitors rarely change on their own: ask them less often
        _ = ShrinkLater();
        _pill.Opacity = 1 - Math.Clamp(_s.CollapsedTransparency, 0, 0.9);
        _open.BeginAnimation(OpacityProperty, null);
        _open.Opacity = 0;
        _open.Visibility = Visibility.Collapsed;
        _compact.Visibility = Visibility.Visible;
        _message = null;
        Render();
    }

    private async Task ShrinkLater()
    {
        await Task.Delay(450);
        if (!_expanded) Height = 64 * Math.Clamp(_s.Scale, 0.7, 1.6);
    }

    private void Animate(double w, double h)
    {
        var ease = new BackEase { Amplitude = 0.2, EasingMode = EasingMode.EaseOut };
        var d = TimeSpan.FromMilliseconds(340);
        _pill.BeginAnimation(WidthProperty, new DoubleAnimation(w, d) { EasingFunction = ease });
        _pill.BeginAnimation(HeightProperty, new DoubleAnimation(h, d) { EasingFunction = ease });
    }

    /// <summary>Same shape as the main island: notch with concave ears, or a floating capsule.</summary>
    private void Shape()
    {
        double w = _pill.ActualWidth, h = _pill.ActualHeight;
        if (w < 2 * Ear + 4 || h < 4) return;
        double l = Ear, rg = w - Ear;
        double r = Capsule ? Math.Min(h / 2, _expanded ? 28 : h / 2) : Math.Min(h / 2, 24);
        r = Math.Min(r, (rg - l) / 2);
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            if (Capsule)
            {
                c.BeginFigure(new Point(l + r, 0), true, true);
                c.LineTo(new Point(rg - r, 0), true, false);
                c.ArcTo(new Point(rg, r), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
                c.LineTo(new Point(rg, h - r), true, false);
                c.ArcTo(new Point(rg - r, h), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
                c.LineTo(new Point(l + r, h), true, false);
                c.ArcTo(new Point(l, h - r), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
                c.LineTo(new Point(l, r), true, false);
                c.ArcTo(new Point(l + r, 0), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
            }
            else
            {
                c.BeginFigure(new Point(0, 0), true, true);
                c.LineTo(new Point(w, 0), false, false);
                c.QuadraticBezierTo(new Point(rg, 0), new Point(rg, Ear), false, true);
                c.LineTo(new Point(rg, h - r), false, false);
                c.ArcTo(new Point(rg - r, h), new Size(r, r), 0, false, SweepDirection.Clockwise, false, true);
                c.LineTo(new Point(l + r, h), false, false);
                c.ArcTo(new Point(l, h - r), new Size(r, r), 0, false, SweepDirection.Clockwise, false, true);
                c.LineTo(new Point(l, Ear), false, false);
                c.QuadraticBezierTo(new Point(l, 0), new Point(0, 0), false, true);
            }
        }
        g.Freeze();
        _shape.Data = g;
    }
}
