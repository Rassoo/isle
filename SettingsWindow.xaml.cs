using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Isle.Core;
using Isle.Services;

namespace Isle;

/// <summary>Island-style settings: sidebar of sections (+ search), cards grouped by topic, everything applied immediately.</summary>
public partial class SettingsWindow : Window
{
    private readonly IslandWindow _island;
    private Settings S => _island.Settings;

    // page building state
    private StackPanel _card;
    private string _pendingHeader, _pendingSub, _pendingGroup;
    private string _filter;          // search text, null = normal section view
    private string _searchSection;   // section title shown above search hits
    private bool _sectionShown;
    private int _group;
    private string _section = "Appearance";

    // hotkey recording
    private string _recordingAction;
    private Button _recordingButton;

    private static readonly Brush Dim = new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93));
    private static readonly Brush CardBg = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1F));
    private static readonly Brush Line = new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
    private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(0x7C, 0x83, 0xF5));
    private static readonly Brush Field = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));

    private (string Key, string Title, string Glyph, Action Build, string Group)[] _sections;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public SettingsWindow(IslandWindow island, string section = null)
    {
        _island = island;
        if (section != null) _section = section;
        InitializeComponent();
        Loc.Apply(this);
        Title = "Isle — " + L("Settings");
        VersionText.Text = L("Version") + " " + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1");

        SourceInitialized += (_, _) =>
        {
            int on = 1;   // dark title bar
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref on, 4);
            // draw without Direct3D: a big D3D window makes NVIDIA's overlay think Settings is a game
            if (PresentationSource.FromVisual(this) is System.Windows.Interop.HwndSource src)
                src.CompositionTarget.RenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        };

        _sections = new (string, string, string, Action, string)[]
        {
            ("Behaviour", "General", "\uE713", Behaviour, "General"),
            ("Hotkeys", "Hotkeys", "\uE765", Hotkeys, "General"),
            ("Appearance", "Appearance", "\uE790", Appearance, "Look"),
            ("Pill", "Collapsed pill", "\uE7F4", PillSection, "Look"),
            ("Panel", "Open panel", "\uE8A1", PanelSection, "Look"),
            ("Modules", "Tabs & modules", "\uECA5", Modules, "Look"),
            ("Position", "Size & position", "\uE740", PositionSection, "Look"),
            ("Live", "Notifications & cards", "\uE7E7", Live, "Notifications"),
            ("Downloads", "Downloads", "\uE896", DownloadsSection, "Notifications"),
            ("Sound", "Sound & music", "\uE767", Sound, "Features"),
            ("Voice", "Voice", "\uE720", VoiceSection, "Features"),
            ("Screenshots", "Screenshots & recording", "\uE722", ScreenshotsSection, "Features"),
            ("Clipboard", "Clipboard", "\uE77F", ClipboardSection, "Features"),
            ("Calendar", "Calendar", "\uE787", CalendarSection, "Features"),
            ("Weather", "Weather", "\uE706", Weather, "Features"),
            ("Devices", "Devices & batteries", "\uE7FC", DevicesSection, "Features"),
            ("Focus", "Focus", "\uE916", FocusSection, "Features"),
            ("Monitors", "Monitors", "\uE7F8", MonitorsSection, "Screens"),
            ("Layouts", "Window layouts", "\uF0E2", WindowLayouts, "Screens"),
            ("About", "Updates & about", "\uE946", About, "System"),
        };
        if (!_sections.Any(x => x.Key == _section)) _section = "Appearance";

        string lastGroup = null;
        foreach (var (key, title, glyph, _, grp) in _sections)
        {
            if (grp != lastGroup)
            {
                lastGroup = grp;
                Nav.Children.Add(new TextBlock { Text = L(grp).ToUpperInvariant(), Tag = "caption:" + grp, FontSize = 10.5, FontWeight = FontWeights.SemiBold,
                                                 Foreground = Dim, Margin = new Thickness(12, Nav.Children.Count == 0 ? 0 : 10, 0, 3) });
            }
            var rb = new RadioButton { Style = (Style)FindResource("NavButton"), Tag = key, IsChecked = key == _section };
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14, Width = 26, VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = L(title), VerticalAlignment = VerticalAlignment.Center });
            rb.Content = sp;
            rb.Checked += (s, _) =>
            {
                if (SearchBox.Text.Length > 0) SearchBox.Text = "";
                Show((string)((RadioButton)s).Tag);
            };
            Nav.Children.Add(rb);
        }
        Show(_section);
    }

    // =====================================================================
    //  Navigation + search
    // =====================================================================

    /// <summary>Jumps to a section (from the island).</summary>
    public void Open(string key)
    {
        foreach (var rb in Nav.Children.OfType<RadioButton>())
            if ((string)rb.Tag == key) { rb.IsChecked = true; return; }
    }

    // pages already built are kept: going back to one is instant instead of building every row again
    private readonly Dictionary<string, StackPanel> _pages = new();
    private static readonly HashSet<string> LivePages = new() { "About", "Monitors", "Layouts", "Calendar" };   // always fresh

    private void Show(string key)
    {
        if (key == _section && _filter == null) _pages.Remove(key);   // asked to show the page it's already on = rebuild it
        _section = key;
        _filter = null;
        if (!LivePages.Contains(key) && _pages.TryGetValue(key, out var page))
        {
            _card = null;
            Body.Children.Clear();
            Body.Children.Add(page);
            Scroller.ScrollToTop();
            return;
        }
        Reset();
        _sections.First(s => s.Key == key).Build();
        // move what was built into one panel that can be shown again later
        var kids = Body.Children.Cast<UIElement>().ToList();
        Body.Children.Clear();
        var built = new StackPanel();
        foreach (var k in kids) built.Children.Add(k);
        Body.Children.Add(built);
        _pages[key] = built;
    }

    private void Reset()
    {
        _card = null;
        _pendingHeader = _pendingSub = _pendingGroup = null;
        Body.Children.Clear();
        Scroller.ScrollToTop();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var q = SearchBox.Text.Trim();
        if (q.Length == 0) { Show(_section); return; }

        _filter = q;
        Reset();
        Body.Children.Add(new TextBlock { Text = $"{L("Results for")} “{q}”", FontSize = 21, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 14) });
        int before = Body.Children.Count;
        foreach (var (_, title, _, build, _) in _sections)
        {
            if (title == "About") continue;
            _searchSection = title;
            _sectionShown = false;
            _card = null;
            _pendingGroup = null;
            build();
        }
        if (Body.Children.Count == before)
            Body.Children.Add(new TextBlock { Text = L("Nothing found. Try another word: size, music, battery, shortcut…"), Foreground = Dim, FontSize = 13, Margin = new Thickness(2, 0, 0, 0) });
    }

    private bool Matches(params string[] texts) =>
        _filter == null || texts.Any(t => t != null && (t.Contains(_filter, StringComparison.OrdinalIgnoreCase)
                                                     || L(t).Contains(_filter, StringComparison.OrdinalIgnoreCase)));

    // =====================================================================
    //  Building blocks
    // =====================================================================

    private System.Windows.Threading.DispatcherTimer _apply;

    /// <summary>
    /// A setting changed. Saving and applying it to the island waits for a short pause, so dragging a slider doesn't
    /// re-apply everything dozens of times a second. Other pages may show something that depends on it: they're rebuilt.
    /// </summary>
    private void Changed()
    {
        // changed from the search results: every kept page may now show an old value
        if (_filter != null) _pages.Clear();
        else foreach (var k in _pages.Keys.Where(k => k != _section).ToList()) _pages.Remove(k);
        if (_apply == null)
        {
            _apply = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
            _apply.Tick += (_, _) => { _apply.Stop(); _island.SaveSettings(); _island.ApplySettings(); };
            Closed += (_, _) => { if (_apply.IsEnabled) { _apply.Stop(); _island.SaveSettings(); _island.ApplySettings(); } };
        }
        _apply.Stop();
        _apply.Start();
    }

    private void Header(string text, string sub = null)
    {
        if (_filter != null) return;   // search view prints section names itself
        text = L(text); sub = sub == null ? null : L(sub);
        Body.Children.Add(new TextBlock { Text = text, FontSize = 21, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, sub == null ? 16 : 4) });
        if (sub != null)
            Body.Children.Add(new TextBlock { Text = sub, FontSize = 12, Foreground = Dim, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 0, 16) });
    }

    /// <summary>Starts a new card, optionally with a small caption above it.</summary>
    private void Group(string caption = null)
    {
        _card = null;
        _pendingGroup = caption ?? "";
    }

    private void EnsureCard()
    {
        if (_filter != null && !_sectionShown)
        {
            _sectionShown = true;
            Body.Children.Add(new TextBlock { Text = L(_searchSection), FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Accent, Margin = new Thickness(2, 6, 0, 8) });
        }
        if (_card != null) return;
        if (!string.IsNullOrEmpty(_pendingGroup))
            Body.Children.Add(new TextBlock { Text = L(_pendingGroup).ToUpperInvariant(), FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Dim, Margin = new Thickness(4, 4, 0, 6) });
        _card = new StackPanel();
        Body.Children.Add(new Border { Background = CardBg, CornerRadius = new CornerRadius(14), Margin = new Thickness(0, 0, 0, 18), Child = _card });
    }

    private void Row(string title, string desc, UIElement right, UIElement below = null)
    {
        if (!Matches(title, desc, _pendingGroup)) return;
        EnsureCard();
        if (_card.Children.Count > 0)
            _card.Children.Add(new Border { Height = 1, Background = Line, Margin = new Thickness(16, 0, 16, 0) });

        var g = new Grid { Margin = new Thickness(16, 13, 16, 13) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        title = L(title); desc = desc == null ? null : L(desc);
        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 18, 0) };
        left.Children.Add(new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(desc))
            left.Children.Add(new TextBlock { Text = desc, FontSize = 11.5, Foreground = Dim, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        if (below is FrameworkElement fe) { fe.Margin = new Thickness(0, 10, 0, 0); left.Children.Add(fe); }
        g.Children.Add(left);

        if (right is FrameworkElement r)
        {
            r.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(r, 1);
            g.Children.Add(r);
        }
        _card.Children.Add(g);
    }

    private void Toggle(string title, string desc, Func<bool> get, Action<bool> set, Action after = null)
    {
        var cb = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = get() };
        cb.Click += (_, _) => { set(cb.IsChecked == true); Changed(); after?.Invoke(); };
        Row(title, desc, cb);
    }

    private FrameworkElement SegControl((string Label, string Value)[] options, Func<string> get, Action<string> set)
    {
        string group = "g" + (++_group);
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (label, value) in options)
        {
            var rb = new RadioButton { Style = (Style)FindResource("Seg"), GroupName = group, Content = L(label), IsChecked = get() == value };
            rb.Checked += (_, _) => { if (get() != value) { set(value); Changed(); } };
            sp.Children.Add(rb);
        }
        return new Border { Background = Field, CornerRadius = new CornerRadius(9), Padding = new Thickness(2), Child = sp, HorizontalAlignment = HorizontalAlignment.Left };
    }

    private void Seg(string title, string desc, (string, string)[] options, Func<string> get, Action<string> set, bool below = false)
    {
        if (!Matches(title, desc, _pendingGroup)) return;
        var c = SegControl(options, get, set);
        if (below) Row(title, desc, null, c); else Row(title, desc, c);
    }

    private void SliderRow(string title, string desc, double min, double max, Func<double> get, Action<double> set, Func<double, string> fmt)
    {
        if (!Matches(title, desc, _pendingGroup)) return;
        var sl = new Slider { Style = (Style)FindResource("SettingsSlider"), Minimum = min, Maximum = max, Value = get(), Width = 150, VerticalAlignment = VerticalAlignment.Center };
        var val = new TextBlock { Text = fmt(get()), FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(0xE5, 0xE5, 0xEA)), MinWidth = 52, TextAlignment = TextAlignment.Right, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var pill = val;
        sl.ValueChanged += (_, e) => { set(e.NewValue); val.Text = fmt(e.NewValue); Changed(); };
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(sl);
        sp.Children.Add(pill);
        Row(title, desc, sp);
    }

    private TextBox Input(string text, bool multiline, string placeholder)
    {
        var tb = new TextBox
        {
            Style = (Style)FindResource("IsleTextBox"),
            Background = Field,
            Text = text ?? "",
            AcceptsReturn = multiline,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Height = multiline ? 96 : double.NaN,
            VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center,
            FontFamily = multiline ? new FontFamily("Cascadia Mono, Consolas") : (FontFamily)FindResource("UiFont"),
            FontSize = multiline ? 12 : 13,
            ToolTip = placeholder
        };
        if (!string.IsNullOrEmpty(placeholder))
        {
            // grey hint text inside the box while it's empty (not just a tooltip)
            // a big box with the field colour, so the brush fills the whole field and the hint sits where text would
            var box = new Border
            {
                Background = Field, Width = 2400, Height = multiline ? 400 : 60, Padding = new Thickness(10, multiline ? 8 : 0, 0, 0),
                Child = new TextBlock { Text = L(placeholder), FontSize = tb.FontSize, FontFamily = tb.FontFamily,
                                        VerticalAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center,
                                        Foreground = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)) }
            };
            box.Measure(new Size(box.Width, box.Height));      // not in the window, so lay it out by hand
            box.Arrange(new Rect(0, 0, box.Width, box.Height));
            var hint = new VisualBrush
            {
                Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = multiline ? AlignmentY.Top : AlignmentY.Center,
                Visual = box
            };
            void Paint() => tb.Background = tb.Text.Length == 0 && !tb.IsKeyboardFocused ? hint : Field;
            tb.TextChanged += (_, _) => Paint();
            tb.GotKeyboardFocus += (_, _) => Paint();
            tb.LostKeyboardFocus += (_, _) => Paint();
            Paint();
        }
        return tb;
    }

    private void TextRow(string title, string desc, Func<string> get, Action<string> set, bool multiline = false, string placeholder = null, Action after = null)
    {
        if (!Matches(title, desc, _pendingGroup)) return;
        var tb = Input(get(), multiline, placeholder);
        void Commit()
        {
            var v = multiline ? tb.Text.Replace("\r", "") : tb.Text.Trim();
            if (v == get()) return;
            set(v);
            Changed();
            after?.Invoke();
        }
        tb.LostFocus += (_, _) => Commit();
        if (!multiline) tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) Commit(); };
        Row(title, desc, null, tb);
    }

    private void Dropdown(string title, string desc, Func<List<(string Label, string Value)>> options, Func<string> get, Action<string> set)
    {
        if (!Matches(title, desc, _pendingGroup)) return;
        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 230, TextTrimming = TextTrimming.CharacterEllipsis };
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(label);
        sp.Children.Add(new TextBlock { Text = "\uE70D", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 9, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        var btn = new Button { Style = (Style)FindResource("IsleButton"), Background = Field, Padding = new Thickness(12, 7, 12, 7), Content = sp, MinWidth = 190 };

        void Refresh()
        {
            var opts = options();
            label.Text = L(opts.FirstOrDefault(o => o.Value == get()).Label ?? opts.FirstOrDefault().Label ?? "");
        }
        Refresh();

        btn.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = btn, Placement = PlacementMode.Bottom };
            foreach (var (l, v) in options())
            {
                var mi = new MenuItem { Header = (v == get() ? "✓  " : "     ") + L(l) };
                mi.Click += (_, _) => { set(v); Changed(); Refresh(); };
                menu.Items.Add(mi);
            }
            menu.IsOpen = true;
        };
        Row(title, desc, btn);
    }

    private Button SmallButton(string text, Action click)
    {
        var b = new Button { Style = (Style)FindResource("IsleButton"), Background = Field, Content = L(text), Padding = new Thickness(12, 6, 12, 6) };
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>Island colour: a row of round swatches like Island, the last one opens a hue slider.</summary>
    /// <summary>
    /// The real island, mirrored live at the top of the page: every change below shows up here at once —
    /// colour, shape, size, what the pill shows, even the music waves.
    /// </summary>
    private void LivePreview()
    {
        if (_filter != null) return;
        var pill = _island.PillElement;
        // a fixed window onto the pill, centred on it: the brush must not follow the pill's changing outline
        // (waves, glow), or the preview jumps around with every frame
        const double W = 620, H = 100;
        var brush = new VisualBrush(pill) { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.Absolute, AutoLayoutContent = false };
        double shownCx = double.NaN;
        TextBlock openNote = null;
        System.Windows.Shapes.Rectangle mirrorRef = null;
        void Frame()
        {
            // while the island is open, the mirror would show a piece of the big panel: say so instead
            bool open = _island.IsExpanded;
            if (mirrorRef != null) mirrorRef.Visibility = open ? Visibility.Hidden : Visibility.Visible;
            if (openNote != null) openNote.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (open) { shownCx = double.NaN; return; }
            double w = pill.RenderSize.Width;
            if (w < 4) return;
            // the brush draws the pill where it sits inside its window, so its own offset counts
            var off = VisualTreeHelper.GetOffset(pill);
            double cx = Math.Round(off.X + w / 2);
            if (Math.Abs(cx - shownCx) < 1) return;              // only when the pill really changed size
            shownCx = cx;
            brush.Viewbox = new Rect(cx - W / 2, off.Y - 2, W, H);
        }
        Frame();
        // the pill can change size without telling this window; a light check keeps the frame on it
        var tick = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        tick.Tick += (_, _) => Frame();
        SizeChangedEventHandler follow = (_, _) => Frame();
        pill.SizeChanged += follow;
        var mirror = new System.Windows.Shapes.Rectangle
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Width = W, Height = H, Fill = brush,
            SnapsToDevicePixels = true
        };
        // a kept page comes and goes: the preview follows the pill only while it's on screen
        mirror.Loaded += (_, _) => { pill.SizeChanged -= follow; pill.SizeChanged += follow; tick.Start(); shownCx = double.NaN; Frame(); };
        mirror.Unloaded += (_, _) => { pill.SizeChanged -= follow; tick.Stop(); };
        mirrorRef = mirror;
        var wall = new LinearGradientBrush(Color.FromRgb(0x1E, 0x2A, 0x5A), Color.FromRgb(0x6B, 0x2E, 0x7A), new Point(0, 0), new Point(1, 1));
        var grid = new Grid { Height = 112 };
        grid.Children.Add(mirror);
        openNote = new TextBlock
        {
            Text = L("The island is open — the preview shows the small pill once it closes"), Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 255, 255, 255)),
            FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
        };
        grid.Children.Add(openNote);
        Frame();
        grid.Children.Add(new TextBlock
        {
            Text = L("Live preview"), FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(0xAA, 255, 255, 255)),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12, 0, 0, 8)
        });
        var box = new Border { Background = wall, CornerRadius = new CornerRadius(16), ClipToBounds = true, Child = grid, Margin = new Thickness(0, 0, 0, 14) };
        Body.Children.Add(box);
    }

    private sealed class PlusConverter : System.Windows.Data.IValueConverter
    {
        private readonly double _add;
        public PlusConverter(double add) => _add = add;
        public object Convert(object v, Type t, object p, System.Globalization.CultureInfo c) => v is double d ? d + _add : v;
        public object ConvertBack(object v, Type t, object p, System.Globalization.CultureInfo c) => v;
    }

    private void ColorRow()
    {
        const string title = "Island colour", desc = "Your own colour instead of the theme's. Text on the island turns light or dark by itself.";
        if (!Matches(title, desc, _pendingGroup)) return;
        var wrap = new WrapPanel();
        var dots = new List<(Border Dot, string Value)>();
        var hue = new Slider { Style = (Style)FindResource("SettingsSlider"), Minimum = 0, Maximum = 359, Width = 260, Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        bool custom = !string.IsNullOrEmpty(S.IslandColor) && !Theme.Swatches.Contains(S.IslandColor);
        hue.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        hue.ValueChanged += (_, e) => { S.IslandColor = Theme.FromHue(e.NewValue); Changed(); Mark(); };

        void Mark()
        {
            foreach (var (dot, value) in dots)
            {
                bool sel = value == "*" ? !string.IsNullOrEmpty(S.IslandColor) && !Theme.Swatches.Contains(S.IslandColor) : value == S.IslandColor;
                dot.BorderBrush = sel ? Accent : Brushes.Transparent;
            }
        }

        foreach (var value in Theme.Swatches.Append("*"))
        {
            Brush fill = value switch
            {
                "" => new LinearGradientBrush(new GradientStopCollection { new(Colors.Black, 0.5), new(Colors.White, 0.5) }, new Point(0, 0), new Point(1, 1)),
                "*" => new LinearGradientBrush(new GradientStopCollection
                {
                    new(Color.FromRgb(0xFF, 0x5F, 0x57), 0), new(Color.FromRgb(0xFF, 0xD6, 0x0A), 0.25), new(Color.FromRgb(0x30, 0xD1, 0x58), 0.5),
                    new(Color.FromRgb(0x0A, 0x84, 0xFF), 0.75), new(Color.FromRgb(0xBF, 0x5A, 0xF2), 1)
                }, new Point(0, 0), new Point(1, 1)),
                _ => new SolidColorBrush(Theme.Parse(value, Colors.Black))
            };
            var inner = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Background = fill, BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255)), BorderThickness = new Thickness(1) };
            var dot = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(17), BorderThickness = new Thickness(2), Padding = new Thickness(2), Margin = new Thickness(0, 0, 4, 4), Child = inner, Cursor = Cursors.Hand, Background = Brushes.Transparent };
            dot.ToolTip = value switch { "" => L("Like the theme"), "*" => L("Any colour"), _ => value };
            var v = value;
            dot.MouseLeftButtonUp += (_, _) =>
            {
                if (v == "*") { hue.Visibility = Visibility.Visible; S.IslandColor = Theme.FromHue(hue.Value); }
                else { hue.Visibility = Visibility.Collapsed; S.IslandColor = v; }
                Changed();
                Mark();
            };
            dots.Add((dot, value));
            wrap.Children.Add(dot);
        }
        Mark();
        var below = new StackPanel();
        below.Children.Add(wrap);
        below.Children.Add(hue);
        Row(title, desc, null, below);
    }

    /// <summary>Re-draws the window in the newly chosen language.</summary>
    private void Relocalize()
    {
        Title = "Isle — " + L("Settings");
        Loc.Apply(this);
        foreach (var cap in Nav.Children.OfType<TextBlock>())
            if (cap.Tag is string t && t.StartsWith("caption:")) cap.Text = L(t[8..]).ToUpperInvariant();
        foreach (RadioButton rb in Nav.Children.OfType<RadioButton>())
        {
            var sec = _sections.First(x => x.Key == (string)rb.Tag);
            if (rb.Content is StackPanel sp && sp.Children.Count > 1 && sp.Children[1] is TextBlock tb) tb.Text = L(sec.Title);
        }
        _pages.Clear();
        Show(_section);
    }

    private static string L(string s) => Loc.T(s);

    // =====================================================================
    //  Sections
    // =====================================================================

    // ---------------- LOOK ----------------

    private void Appearance()
    {
        Header("Appearance", "The island's shape and colours.");
        LivePreview();
        Group("Island");
        Seg("Island shape", "Notch: fused to the top edge. Capsule: floats just below it.", new[] { ("Notch", "Notch"), ("Capsule", "Capsule") }, () => S.IslandShape, v => S.IslandShape = v);
        Seg("Island theme", "Colours of the island itself", new[] { ("Dark", "Dark"), ("Light", "Light"), ("Like Windows", "System") },
            () => S.IslandTheme, v => S.IslandTheme = v);
        ColorRow();

        Seg("Christmas lights", "Little coloured bulbs twinkling under the island. Auto: in December and until 6 January",
            new[] { ("Auto", "auto"), ("On", "on"), ("Off", "off") }, () => S.ChristmasLights, v => S.ChristmasLights = v);
        Group("Music effects");
        Toggle("Liquid edge", "While music plays the bottom edge moves with the sound: higher when it's loud, a punch on every bass hit",
            () => S.LiquidEdge, v => S.LiquidEdge = v);
        Toggle("Colours from the album cover", "While music plays the pill glows in the cover's colour", () => S.AlbumColors, v => S.AlbumColors = v);

        Group("Transparency");
        SliderRow("Collapsed island", "The pill and its cards", 0, 80,
            () => S.CollapsedTransparency * 100, v => S.CollapsedTransparency = Math.Round(v) / 100, v => $"{Math.Round(v)} %");
        SliderRow("Open panel", null, 0, 50,
            () => S.ExpandedTransparency * 100, v => S.ExpandedTransparency = Math.Round(v) / 100, v => $"{Math.Round(v)} %");
    }

    private void PillSection()
    {
        Header("Collapsed pill", "What the small island shows.");
        LivePreview();
        Group("When nothing is happening");
        Toggle("Clock", null, () => S.ShowClock, v => S.ShowClock = v);
        Toggle("Seconds", "21:05:09 instead of 21:05", () => S.ShowSeconds, v => S.ShowSeconds = v);
        // the choices show today, in the island's language
        var lc = Loc.Culture; var today = DateTime.Now;
        string dd = lc.TextInfo.ToTitleCase(today.ToString("ddd", lc).TrimEnd('.')), dm = today.ToString("d MMM", lc).TrimEnd('.');
        Seg("Date", "Before the clock: the day of the week, the date, or both",
            new[] { ("Off", "off"), (dd, "day"), (dm, "date"), (dd + " " + dm, "both"), (lc.TextInfo.ToTitleCase(today.ToString("dddd", lc)) + " " + dm, "full") },
            () => S.PillDate, v => S.PillDate = v, below: true);
        Seg("Time format", null, new[] { ("Auto", "Auto"), ("24 h", "24"), ("12 h", "12") }, () => S.TimeFormat, v => S.TimeFormat = v);
        Toggle("Temperature", null, () => S.TempInPill, v => S.TempInPill = v);
        Toggle("Battery", "On computers with a battery", () => S.ShowBattery, v => S.ShowBattery = v);
        Toggle("Keyboard layout", "EN, UK… of the window you're typing in", () => S.LayoutInPill, v => S.LayoutInPill = v);
        if (_filter == null)
            Row("More in the pill", "A device's battery: Devices & batteries. Your next meeting: Calendar.", null);

        Group("While music plays");
        Seg("Pill while music plays", "Song: cover, song, artist, weather, time and a thin progress line. Lyrics: the line being sung. Normal: time and weather.",
            new[] { ("Song", "TitleTime"), ("Lyrics", "Lyrics"), ("Normal", "Normal"), ("Song only", "Title") },
            () => S.MusicPill, v => S.MusicPill = v, below: true);
        Seg("Time in the music pill", null, new[] { ("Song time", "song"), ("Clock", "clock") },
            () => S.PillSongTime ? "song" : "clock", v => S.PillSongTime = v == "song");
    }

    private void PanelSection()
    {
        Header("Open panel", "How the island looks when it opens. Changes show right away — hover the island to see them.");

        Group("Shape");
        Seg("Width", null, new[] { ("Narrow", "620"), ("Normal", "688"), ("Wide", "760"), ("Extra wide", "830") },
            () => S.PanelWidth.ToString(), v => S.PanelWidth = int.Parse(v));
        SliderRow("Panel corners", "How round the open island's corners are", 10, 44,
            () => S.PanelRadius, v => S.PanelRadius = Math.Round(v), v => $"{Math.Round(v)} px");

        Group("Cards");
        SliderRow("Card roundness", "Player, weather, tiles and the other blocks inside", 20, 160,
            () => S.CardRoundness * 100, v => S.CardRoundness = Math.Round(v) / 100, v => $"{Math.Round(v)} %");
        SliderRow("Card contrast", "How much the blocks stand out from the panel", 30, 250,
            () => S.CardContrast * 100, v => S.CardContrast = Math.Round(v) / 100, v => $"{Math.Round(v)} %");

        Group("Top bar");
        Seg("Tab names", "Only the open tab like Island, every tab, or just icons",
            new[] { ("Open tab", "Active"), ("All tabs", "All"), ("Icons only", "None") }, () => S.TabLabels, v => S.TabLabels = v);
        Toggle("Clock in the top bar", null, () => S.HeaderClock, v => S.HeaderClock = v);
        Toggle("Microphone button", "Mutes and unmutes the microphone", () => S.HeaderMic, v => S.HeaderMic = v);
        Toggle("Camera button", "Turns the camera off for every app and back on", () => S.HeaderCam, v => S.HeaderCam = v);

        Group("Home");
        Seg("Player on Home", "Soft mirror: cover in the centre with its blurred reflection on the sides. Fill: the whole player in the cover's colours. Compact: cover on the left.",
            new[] { ("Soft mirror", "Mirror"), ("Fill", "Fill"), ("Compact", "Compact") }, () => S.HomePlayer, v => S.HomePlayer = v, below: true);
        Toggle("Media player", "Cover, controls and equalizer", () => S.MediaPlayer, v => S.MediaPlayer = v);
        Toggle("Launcher", "Program, folder and file shortcuts at the bottom", () => S.Launcher, v => S.Launcher = v);

        Group("Motion");
        Seg("Opening animation", "Smooth: glides open. Springy: a small bounce. Fast: quicker. Off: no animation.",
            new[] { ("Smooth", "Smooth"), ("Springy", "Springy"), ("Fast", "Fast"), ("Off", "Off") }, () => S.PanelAnimation, v => S.PanelAnimation = v);
        Row("Reset the panel look", null, SmallButton("Reset", () =>
        {
            S.PanelWidth = 688; S.PanelRadius = 26; S.CardRoundness = 1; S.CardContrast = 1; S.TabLabels = "Active";
            S.PanelAnimation = "Smooth"; S.HeaderClock = true; S.HeaderMic = true; S.HeaderCam = true; S.ExpandedTransparency = 0;
            Changed(); Show("Panel");
        }));
    }

    private void PositionSection()
    {
        Header("Size & position");
        Group("Size");
        SliderRow("Island size", "Make it bigger on a large monitor", 70, 160,
            () => S.Scale * 100, v => S.Scale = Math.Round(v) / 100, v => $"{Math.Round(v)} %");
        Group("Position");
        Dropdown("Monitor", "If it gets disconnected the island moves to the main monitor",
            () =>
            {
                var list = new List<(string, string)> { (L("Main monitor"), "") };
                var mons = Native.Monitors();
                for (int i = 0; i < mons.Count; i++) list.Add((MonLabel(mons[i], i), mons[i].Name));
                return list;
            },
            () => S.MonitorDevice ?? "", v => { S.MonitorDevice = v; S.MonitorIndex = -1; });
        SliderRow("Position along the top edge", "0 is the centre; minus moves left, plus moves right", -100, 100,
            () => S.Offset, v => S.Offset = (int)Math.Round(v), v => $"{Math.Round(v)} %");
        Toggle("Below the taskbar if it's at the top", "The island sits under the taskbar instead of covering its buttons",
            () => S.BelowTopTaskbar, v => S.BelowTopTaskbar = v);
    }

    // ---------------- BEHAVIOUR ----------------

    private void Behaviour()
    {
        Header("General");
        Group("Language");
        Seg("Language", "Isle and its settings", new[] { ("English", "en"), ("Русский", "ru"), ("Українська", "uk"), ("Français", "fr") },
            () => Loc.Lang, v => { S.Language = v; Loc.Set(v); _island.Relocalize(); Dispatcher.InvokeAsync(() => Relocalize()); });

        Group("Startup");
        Toggle("Start with Windows", null, () => S.StartWithWindows, v => { S.StartWithWindows = v; AutoStart.Set(v); });
        Toggle("Show Isle in screenshots and recordings", "Off: only you see it — screenshots, screen sharing and recordings leave it out",
            () => !S.HideFromCapture, v => S.HideFromCapture = !v);
        Toggle("Hide in fullscreen apps", "Games, videos, presentations — it comes back when you leave them",
            () => S.HideOnFullscreen, v => S.HideOnFullscreen = v);
        Seg("Drawing", "Processor: the NVIDIA overlay never mistakes Isle for a game. Island on the graphics card (test): smoother waves and animations, everything else stays on the processor. Applies after restarting Isle.",
            new[] { ("Processor", "cpu"), ("Island on the graphics card", "pill"), ("Everything on the graphics card", "all") },
            () => S.GpuDrawing ? "all" : S.PillGpu ? "pill" : "cpu",
            v => { S.GpuDrawing = v == "all"; S.PillGpu = v == "pill"; }, below: true);

        Group("Opening and closing");
        SliderRow("Open delay", "How long to hold the cursor on the island before it opens", 0, 800,
            () => S.OpenDelayMs, v => S.OpenDelayMs = (int)Math.Round(v / 10) * 10, v => $"{Math.Round(v / 10) * 10} ms");
        SliderRow("Close delay", "How long it waits after the cursor leaves", 100, 1500,
            () => S.CloseDelayMs, v => S.CloseDelayMs = (int)Math.Round(v / 10) * 10, v => $"{Math.Round(v / 10) * 10} ms");

        Group("Click-through mode");
        Toggle("Click-through mode", "The collapsed island lets clicks pass through and doesn't open on hover. Open it with a hotkey.",
            () => S.ClickThrough, v => S.ClickThrough = v);
        SliderRow("Transparency in click-through mode", null, 0, 90,
            () => S.ClickThroughTransparency * 100, v => S.ClickThroughTransparency = Math.Round(v) / 100, v => $"{Math.Round(v)} %");
    }

    // ---------------- SYSTEM ----------------

    private void MonitorsSection()
    {
        Header("Monitors", "Brightness of each screen is on the Control tab.");
        Group("Arrangement");
        MonitorArrangement();
        Toggle("Smooth mouse between screens", "Screens of different sizes: the pointer crosses by proportion — top to top, bottom to bottom — instead of jumping or getting stuck where the smaller screen ends",
            () => S.SmoothMouse, v => S.SmoothMouse = v);
        if (Native.Monitors().Count < 2) return;      // the switcher needs a second screen
        Group("Input switcher");
        Toggle("Monitor switcher", "A small second island on the other screen that switches a monitor between the PC and another device — a console, a laptop (HDMI / DisplayPort). Right-click an input to rename it.",
            () => S.MonitorSwitcher, v => S.MonitorSwitcher = v);
        Dropdown("Switcher sits on", "With three or more screens, pick one — or right-click the switcher itself",
            () =>
            {
                var list = new List<(string, string)> { ("The other monitor", "") };
                var mons = Native.Monitors();
                for (int i = 0; i < mons.Count; i++) list.Add((MonLabel(mons[i], i), mons[i].Name));
                return list;
            },
            () => S.SwitcherMonitor, v => S.SwitcherMonitor = v);
    }

    /// <summary>"VG27A · 2560×1440 (main)" — the monitor's own name when Windows knows it.</summary>
    private string MonLabel(Native.MonitorInfo m, int i)
    {
        DisplayLayout.FriendlyNames().TryGetValue(@"\\.\" + m.Name, out var fn);
        var name = string.IsNullOrWhiteSpace(fn) ? $"{L("Monitor")} {i + 1}" : fn;
        return $"{name} · {m.Right - m.Left}×{m.Bottom - m.Top}" + (m.Primary ? " " + L("(main)") : "");
    }

    private List<DisplayLayout.Display> _arr;

    /// <summary>
    /// The screens as blocks, like Windows' own arrangement but easier: drag a screen, it snaps to the edges and lines up
    /// (tops, centres or bottoms) with its neighbours. Apply moves the real screens.
    /// </summary>
    private void MonitorArrangement()
    {
        if (!Matches("Arrangement", "screens monitors position drag align")) return;
        _arr ??= DisplayLayout.Get();
        if (_arr.Count < 2)
        {
            Row("Arrangement", "One screen is connected — nothing to arrange. With a second one, its place shows here.", null);
            return;
        }
        const double CW = 560, CH = 210;
        var canvas = new Canvas { Width = CW, Height = CH, ClipToBounds = true, Background = Brushes.Transparent };
        double scale = 1, ox = 0, oy = 0;

        void Layout()
        {
            int minX = _arr.Min(d => d.X), minY = _arr.Min(d => d.Y), maxX = _arr.Max(d => d.X + d.W), maxY = _arr.Max(d => d.Y + d.H);
            scale = Math.Min((CW - 40) / Math.Max(1, maxX - minX), (CH - 30) / Math.Max(1, maxY - minY));
            ox = (CW - (maxX - minX) * scale) / 2 - minX * scale;
            oy = (CH - (maxY - minY) * scale) / 2 - minY * scale;
        }

        void Draw()
        {
            canvas.Children.Clear();
            for (int i = 0; i < _arr.Count; i++)
            {
                var d = _arr[i];
                var info = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock { Text = (i + 1).ToString(), FontSize = 20, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center });
                info.Children.Add(new TextBlock { Text = d.Name, FontSize = 11.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
                info.Children.Add(new TextBlock { Text = $"{d.W}×{d.H}" + (d.Primary ? " · " + L("main") : ""), FontSize = 10.5, Foreground = Dim, HorizontalAlignment = HorizontalAlignment.Center });
                var b = new Border
                {
                    Width = d.W * scale - 4, Height = d.H * scale - 4, CornerRadius = new CornerRadius(8), Cursor = Cursors.SizeAll,
                    Background = new SolidColorBrush(Color.FromArgb(0x30, 0x7C, 0x83, 0xF5)), BorderBrush = d.Primary ? Accent : new SolidColorBrush(Color.FromArgb(0x55, 255, 255, 255)),
                    BorderThickness = new Thickness(d.Primary ? 2 : 1), Child = new Viewbox { Child = info, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(6) }
                };
                Canvas.SetLeft(b, ox + d.X * scale + 2); Canvas.SetTop(b, oy + d.Y * scale + 2);
                var dd = d;
                Point start = default; int sx = 0, sy = 0;
                b.MouseLeftButtonDown += (_, e) => { start = e.GetPosition(canvas); sx = dd.X; sy = dd.Y; b.CaptureMouse(); e.Handled = true; };
                b.MouseMove += (_, e) =>
                {
                    if (!b.IsMouseCaptured) return;
                    var p = e.GetPosition(canvas);
                    dd.X = sx + (int)Math.Round((p.X - start.X) / scale);
                    dd.Y = sy + (int)Math.Round((p.Y - start.Y) / scale);
                    Canvas.SetLeft(b, ox + dd.X * scale + 2); Canvas.SetTop(b, oy + dd.Y * scale + 2);
                };
                b.MouseLeftButtonUp += (_, _) =>
                {
                    if (!b.IsMouseCaptured) return;
                    b.ReleaseMouseCapture();
                    Snap(dd);
                    Layout(); Draw();
                };
                canvas.Children.Add(b);
            }
        }

        // a dropped screen touches its nearest neighbour and lines up with it when it's close
        void Snap(DisplayLayout.Display d)
        {
            var others = _arr.Where(o => o != d).ToList();
            var near = others.OrderBy(o => Gap(d, o)).First();
            double cx = d.X + d.W / 2.0, cy = d.Y + d.H / 2.0, ncx = near.X + near.W / 2.0, ncy = near.Y + near.H / 2.0;
            int pull = (int)(28 / scale);
            if (Math.Abs(cx - ncx) / (d.W + near.W) > Math.Abs(cy - ncy) / (d.H + near.H))
            {
                d.X = cx < ncx ? near.X - d.W : near.X + near.W;           // side by side
                foreach (var t in new[] { near.Y, near.Y + near.H - d.H, near.Y + (near.H - d.H) / 2 })
                    if (Math.Abs(d.Y - t) <= pull) { d.Y = t; break; }
                d.Y = Math.Clamp(d.Y, near.Y - d.H + 1, near.Y + near.H - 1);
            }
            else
            {
                d.Y = cy < ncy ? near.Y - d.H : near.Y + near.H;           // one above the other
                foreach (var t in new[] { near.X, near.X + near.W - d.W, near.X + (near.W - d.W) / 2 })
                    if (Math.Abs(d.X - t) <= pull) { d.X = t; break; }
                d.X = Math.Clamp(d.X, near.X - d.W + 1, near.X + near.W - 1);
            }
        }
        static double Gap(DisplayLayout.Display a, DisplayLayout.Display b)
        {
            double dx = Math.Max(0, Math.Max(a.X - (b.X + b.W), b.X - (a.X + a.W)));
            double dy = Math.Max(0, Math.Max(a.Y - (b.Y + b.H), b.Y - (a.Y + a.H)));
            return dx + dy + Math.Abs(a.X + a.W / 2.0 - b.X - b.W / 2.0) * 0.001;
        }

        void Align(string how)
        {
            var main = _arr.FirstOrDefault(d => d.Primary) ?? _arr[0];
            foreach (var d in _arr.Where(d => d != main))
            {
                bool sideBySide = d.X >= main.X + main.W - 2 || d.X + d.W <= main.X + 2;
                if (!sideBySide) continue;
                d.Y = how switch { "top" => main.Y, "bottom" => main.Y + main.H - d.H, _ => main.Y + (main.H - d.H) / 2 };
            }
            Layout(); Draw();
        }

        Layout(); Draw();
        var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        Button B(string t, Action a, bool primary = false)
        {
            var b = SmallButton(t, a);
            b.Margin = new Thickness(0, 0, 6, 0);
            if (primary) b.Background = Accent;
            return b;
        }
        buttons.Children.Add(B("Line up tops", () => Align("top")));
        buttons.Children.Add(B("Centres", () => Align("centre")));
        buttons.Children.Add(B("Bottoms", () => Align("bottom")));
        buttons.Children.Add(B("Undo changes", () => { _arr = DisplayLayout.Get(); Layout(); Draw(); }));
        buttons.Children.Add(B("Apply", () =>
        {
            bool ok = DisplayLayout.Apply(_arr);
            _arr = DisplayLayout.Get();
            Layout(); Draw();
            _island.Notify(ok ? "ok" : "error", ok ? L("Screens arranged") : L("Windows didn't accept this arrangement"), null);
        }, true));
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = L("Drag the screens where they stand on your desk. They snap together and line up."), Foreground = Dim, FontSize = 12, Margin = new Thickness(2, 0, 0, 8), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(0x12, 255, 255, 255)), CornerRadius = new CornerRadius(12), Child = canvas, HorizontalAlignment = HorizontalAlignment.Left });
        panel.Children.Add(buttons);
        Block(panel);
    }

    private static readonly (string Action, string Title, string Desc, string Group)[] HotkeyRows =
    {
        ("ToggleIsland", "Open / close the island", null, "Island"),
        ("CommandBar", "Command bar", "Programs, files, calculator, currency converter", "Island"),
        ("Clipboard", "Clipboard history", null, "Island"),
        ("ScreenshotArea", "Screenshot of an area", null, "Screen"),
        ("ScreenshotFull", "Screenshot of the whole screen", null, "Screen"),
        ("ScreenText", "Text from the screen (OCR)", null, "Screen"),
        ("QrCode", "QR code from the screen", null, "Screen"),
        ("ColorPicker", "Colour picker", null, "Screen"),
        ("RecordScreen", "Record the screen", "An area or a whole monitor to MP4 · press again to stop", "Screen"),
        ("DrawOnScreen", "Draw on the screen", "Pen, arrows, boxes on top of everything · Esc closes", "Screen"),
        ("Dictate", "Dictation", "Speak — the text is typed where you are · stops when you're quiet", "Voice"),
        ("VoiceCommand", "Voice command", "\"Next song\", \"timer 5 minutes\", \"open Spotify\"…", "Voice"),
        ("WhatSong", "What's this song?", "Listens and names the song", "Voice"),
        ("PastePlain", "Paste without formatting", "Text from Word or a website without fonts and colours", "Other"),
        ("MicMute", "Microphone: mute / unmute", "The microphone chosen in Sound, or all of them", "Other"),
        ("ClickThrough", "Click-through mode: on / off", null, "Other"),
        ("NextPillStyle", "Music pill: next style", "Song & time → time & weather → song only", "Other"),
    };

    private void Hotkeys()
    {
        Header("Hotkeys", "Click a shortcut and press the new keys. Backspace clears it, Esc cancels.");
        string lastGroup = null;
        foreach (var (action, title, desc, group) in HotkeyRows)
        {
            if (group != lastGroup) { Group(group); lastGroup = group; }
            if (!Matches(title, desc, "hotkey shortcut keys " + group)) continue;
            var btn = new Button { Style = (Style)FindResource("IsleButton"), Background = Field, MinWidth = 160, Padding = new Thickness(8, 5, 8, 5), Tag = action };
            RenderKeys(btn, action);
            btn.Click += (_, _) => StartRecording(btn, action);
            var saved = _filter; _filter = null;     // row already matched above
            Row(title, desc, btn);
            _filter = saved;
        }
    }

    private void RenderKeys(Button btn, string action)
    {
        S.Hotkeys.TryGetValue(action, out var combo);
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        if (string.IsNullOrEmpty(combo))
            sp.Children.Add(new TextBlock { Text = L("not assigned"), Foreground = Dim, FontSize = 12 });
        else
        {
            foreach (var k in combo.Split('+'))
                sp.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
                    CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 2, 7, 3), Margin = new Thickness(2, 0, 2, 0),
                    Child = new TextBlock { Text = k == "Shift" ? "⇧" : k, FontSize = 11.5 }
                });
            if (!_island.HotkeyWorks(action))
                sp.Children.Add(new TextBlock { Text = "  " + L("taken"), Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A)), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, ToolTip = L("Another program already uses this shortcut") });
        }
        btn.Content = sp;
    }

    private void StartRecording(Button btn, string action)
    {
        if (_recordingButton != null) RenderKeys(_recordingButton, _recordingAction);
        _recordingAction = action;
        _recordingButton = btn;
        btn.Content = new TextBlock { Text = L("Press keys…"), Foreground = Accent, FontSize = 12 };
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_recordingAction == null) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape) { RenderKeys(_recordingButton, _recordingAction); _recordingAction = null; return; }
        if (key is Key.Back or Key.Delete) S.Hotkeys[_recordingAction] = "";
        else
        {
            if (Hotkey.IsModifier(key)) return;          // wait for the real key
            var mods = Keyboard.Modifiers;
            bool fKey = (int)key >= (int)Key.F1 && (int)key <= (int)Key.F24;
            if (mods == ModifierKeys.None && !fKey) return; // need a modifier
            S.Hotkeys[_recordingAction] = Hotkey.Format(mods, key);
        }
        _island.SaveSettings();
        _island.RegisterHotkeys();
        RenderKeys(_recordingButton, _recordingAction);
        _recordingAction = null;
        _recordingButton = null;
    }

    private void VoiceSection()
    {
        Header("Voice", "Dictation, voice commands and song recognition. Speech is understood on this PC and never leaves it. To name a song, only its fingerprint goes to Shazam.");
        Group("Speech");
        Seg("Quality", "Fast: a 142 MB model, quick on any PC. Accurate: 466 MB, better with accents and Ukrainian / Russian — a little slower",
            new[] { ("Fast", "base"), ("Accurate", "small") }, () => S.VoiceModel, v => S.VoiceModel = v);
        Seg("Language", "Auto works for most; choosing yours helps with short phrases",
            new[] { ("Auto", "auto"), ("English", "en"), ("Українська", "uk"), ("Русский", "ru"), ("Français", "fr") },
            () => S.VoiceLanguage, v => S.VoiceLanguage = v, below: true);
        Dropdown("Microphone", null,
            () => new List<(string, string)> { (L("Windows' default microphone"), "") }.Concat(_island.Audio.Microphones().Select(d => (d.Name, d.Id))).ToList(),
            () => S.VoiceMic, v => S.VoiceMic = v);
        Row("How to use", string.Format(L("Dictation: {0} — speak, and the text is typed where your cursor is. Voice command: {1} — \"next song\", \"volume 30\", \"timer 10 minutes\", \"remind me in 20 minutes to call mum\", \"plan gym tomorrow 18:00\", \"screenshot\", \"open Telegram\", \"search …\". Both stop by themselves when you're quiet."),
            HotkeyText("Dictate"), HotkeyText("VoiceCommand")), null);

        Group("What's this song?");
        Seg("Listen to", "Found with Shazam, free. What this PC plays (a video, a stream), or the room around you through the microphone",
            new[] { ("This PC", "pc"), ("Microphone", "mic") }, () => S.SongSource, v => S.SongSource = v);
        TextRow("Backup: AudD key", "Optional. Songs are found with Shazam, free. If Shazam can't be reached or doesn't know the song, AudD is asked too — sign up at dashboard.audd.io (300 searches free) and paste your API token here.",
            () => S.AudDToken, v => S.AudDToken = v.Trim(), placeholder: "api_token");
        Row("Shortcut", string.Format(L("{0}, or say \"what's this song\" as a voice command."), HotkeyText("WhatSong")), null);

    }

    private string HotkeyText(string action) => S.Hotkeys.TryGetValue(action, out var k) && !string.IsNullOrEmpty(k) ? k : L("no shortcut");

    private void Sound()
    {
        Header("Sound & music");
        Group("Music");
        Toggle("Song lyrics", "Lines in time with the music on Home and in the \"Lyrics\" pill. Taken from the open LRCLIB database (lrclib.net), only for the song that is playing.",
            () => S.Lyrics, v => S.Lyrics = v);
        Toggle("Show when music plays on another device", "Spotify Connect, a speaker, casting: a device icon instead of the bars, and a tag in the player", () => S.ElsewhereBadge, v => S.ElsewhereBadge = v);
        Group("Volume");
        Seg("The volume slider controls", "The whole system, or only the player shown on Home (e.g. just Spotify)",
            new[] { ("System", "System"), ("Selected player", "Player") },
            () => S.VolumeControlsPlayer ? "Player" : "System", v => S.VolumeControlsPlayer = v == "Player", below: true);
        Dropdown("Device the island controls", "Sound isn't re-routed: this only picks which device the slider and wheel change. Where sound plays is chosen next to the slider on Home.",
            () => new List<(string, string)> { ("As in Windows", "") }.Concat(_island.Audio.Outputs().Select(d => (d.Name, d.Id))).ToList(),
            () => S.VolumeDevice, v => S.VolumeDevice = v);
        Toggle("Volume bar in the pill", "Shown when the volume changes; the mouse wheel over the island changes it", () => S.VolumeOsd, v => S.VolumeOsd = v);

        Group("Microphone");
        Dropdown("Microphone the island mutes", "Until one is chosen, the mute hotkey silences all microphones",
            () => new List<(string, string)> { ("All microphones", "") }.Concat(_island.Audio.Microphones().Select(d => (d.Name, d.Id))).ToList(),
            () => S.MicDevice, v => S.MicDevice = v);

        Group("Players");
        HiddenPlayersRow();
    }

    private void HiddenPlayersRow()
    {
        const string title = "Don't show these players", desc = "Their music and video never appear on the island — e.g. a browser where you only watch videos.";
        if (!Matches(title, desc, "music players hidden")) return;
        var wrap = new WrapPanel();
        void Rebuild()
        {
            wrap.Children.Clear();
            foreach (var name in S.HiddenPlayers.ToList())
            {
                var chip = new StackPanel { Orientation = Orientation.Horizontal };
                chip.Children.Add(new TextBlock { Text = name, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
                var x = new Button { Style = (Style)FindResource("GlyphButton"), Content = "\uE711", FontSize = 8, Padding = new Thickness(6, 3, 2, 3), Margin = new Thickness(4, 0, 0, 0) };
                x.Click += (_, _) => { S.HiddenPlayers.Remove(name); Changed(); Rebuild(); };
                chip.Children.Add(x);
                wrap.Children.Add(new Border { Background = Field, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 3, 4, 3), Margin = new Thickness(0, 0, 6, 6), Child = chip });
            }
            var pick = SmallButton("Pick from open players", () => { });
            pick.Margin = new Thickness(0, 0, 0, 6);
            pick.Click += (_, _) =>
            {
                var menu = new ContextMenu { PlacementTarget = pick, Placement = PlacementMode.Bottom };
                foreach (var p in _island.Media.Players.Where(p => !S.HiddenPlayers.Contains(p.Name)))
                {
                    var mi = new MenuItem { Header = p.Name + (string.IsNullOrEmpty(p.Title) ? "" : " — " + p.Title) };
                    var n = p.Name;
                    mi.Click += (_, _) => { S.HiddenPlayers.Add(n); Changed(); Rebuild(); };
                    menu.Items.Add(mi);
                }
                if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = L("No other players open"), IsEnabled = false });
                menu.IsOpen = true;
            };
            wrap.Children.Add(pick);
        }
        Rebuild();
        var saved = _filter; _filter = null;
        Row(title, desc, null, wrap);
        _filter = saved;
    }

    private void Live()
    {
        Header("Notifications & cards", "Messages and calls from apps, and the small cards the pill shows when something happens.");
        Group("Notifications from apps");
        Toggle("Show notifications in the island", "Telegram, Discord, WhatsApp, Outlook… as a card in the pill, with the sender's picture. Click the card to open the app.",
            () => S.Notifications, v => S.Notifications = v);
        Toggle("Calls as a card that waits", "Telegram, WhatsApp, Teams… — a green card until you answer in the app. Discord and Telegram show calls this way only when they use Windows notifications (see below).",
            () => S.CallCards, v => S.CallCards = v);
        Toggle("Hide the message text", "Only \"Telegram · new notification\" — nothing private on screen", () => S.NotifyHideText, v => S.NotifyHideText = v);
        SliderRow("How long a notification stays", null, 2, 15, () => S.NotifySeconds, v => S.NotifySeconds = (int)Math.Round(v), v => $"{Math.Round(v)} s");
        TextRow("Apps that stay quiet in the island", "One app name per line, e.g. Discord. The 🔕 button on a card adds the app here.",
            () => string.Join("\n", S.NotifyMuted ?? new()), v => S.NotifyMuted = v.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(), multiline: true);
        if (_filter == null && S.Notifications && _island.NotificationsStatus is { } st && st != "ok")
            Row("⚠ " + L("Can't read notifications"), st, null);
        if (_filter == null)
            Row("Telegram", "In Telegram: Settings → Notifications and sounds → turn on \"Use Windows notifications\". Otherwise Telegram draws its own pop-ups, which Isle can't see.", null);
        if (_filter == null)
            Row("Tip", "Windows still shows its own banner too. To see a message only in the island: Windows Settings → Notifications → the app → turn off \"Show notification banners\" and keep \"Show in notification centre\" on.", null);
        Group("Cards in the pill");
        Seg("How long cards stay", "Timers and reminders always wait for you", new[] { ("Shorter", "Short"), ("Normal", "Normal"), ("Longer", "Long") },
            () => S.CardDuration, v => S.CardDuration = v);
        Toggle("Microphone in use", "An orange dot in the pill while an app listens", () => S.MicDot, v => S.MicDot = v);
        Toggle("The microphone dot follows your voice", "It grows and glows when the microphone hears you",
            () => S.MicActivity, v => S.MicActivity = v);
        Toggle("Camera in use", "A green dot in the pill while an app films", () => S.CamDot, v => S.CamDot = v);
        Toggle("Keyboard layout change", "A card with the new language", () => S.LayoutChange, v => S.LayoutChange = v);
        Toggle("Caps Lock", "A card when it turns on or off", () => S.CapsLock, v => S.CapsLock = v);

    }

    private void DownloadsSection()
    {
        Header("Downloads", "Files from the browser, Steam games and torrents: progress in the pill and a card when they're done.");
        Group("What to follow");
        Toggle("Downloads", "Progress and a card with the finished file", () => S.Downloads, v => S.Downloads = v);
        Toggle("Steam games", "Install and update progress with percent, and a card when the game is ready", () => S.SteamDownloads, v => S.SteamDownloads = v,
            after: _island.CreateDownloadsWatcher);
        TextRow("Torrents and other apps", "Folders they download into, one per line — e.g. your uTorrent or qBittorrent folder. Isle shows a file while it grows and a card when it's done.",
            () => S.ExtraDownloadFolders, v => S.ExtraDownloadFolders = v, multiline: true, placeholder: @"D:\Torrents", after: _island.CreateDownloadsWatcher);
        Group("How it looks");
        Seg("Download in the collapsed pill", "Pill: name and speed. Icon: a small ring next to the clock.",
            new[] { ("Pill", "Pill"), ("Icon", "Icon") }, () => S.DownloadStyle, v => S.DownloadStyle = v);
        Group("Files");
        TextRow("Don't show these files", "Name masks, one per line: *.crdownload, setup-*.exe",
            () => S.IgnoreFiles, v => S.IgnoreFiles = v, multiline: true, after: _island.CreateDownloadsWatcher);
        TextRow("Downloads folder", "Empty — the system Downloads folder",
            () => S.DownloadsFolder, v => S.DownloadsFolder = v, after: _island.CreateDownloadsWatcher);

    }

    private void Weather()
    {
        Header("Weather", "Forecast by MET Norway, city search by Open-Meteo. No account needed; the city is stored only on this computer.");
        Group();
        if (Matches("City", "weather location search town"))
        {
            var cityLabel = new TextBlock { Text = _island.Weather.City ?? S.City, FontSize = 12, Foreground = Dim, Margin = new Thickness(0, 0, 0, 8) };
            var search = Input("", false, "Geneva, Kyiv, Berlin…");
            var find = SmallButton("Find", () => { });
            find.Margin = new Thickness(6, 0, 0, 0);
            async void Find()
            {
                var q = search.Text.Trim();
                if (q.Length == 0) return;
                cityLabel.Text = L("Searching…");
                S.City = q;
                _island.SaveSettings();
                await _island.Weather.RefreshAsync(q);
                cityLabel.Text = _island.Weather.Error != null ? "⚠ " + _island.Weather.Error : L("Now:") + " " + _island.Weather.City;
                search.Text = "";
            }
            find.Click += (_, _) => Find();
            search.KeyDown += (_, e) => { if (e.Key == Key.Enter) Find(); };
            var dock = new DockPanel();
            DockPanel.SetDock(find, Dock.Right);
            dock.Children.Add(find);
            dock.Children.Add(search);
            var stack = new StackPanel();
            stack.Children.Add(cityLabel);
            stack.Children.Add(dock);
            var saved = _filter; _filter = null;
            Row("City", null, null, stack);
            _filter = saved;
        }
        Seg("Units", null, new[] { ("°C · m/s", "C"), ("°F · mph", "F") }, () => S.UseFahrenheit ? "F" : "C", v => S.UseFahrenheit = v == "F");
        Group("Warnings");
        Toggle("Rain and snow warning", "About an hour before it starts", () => S.RainWarning, v => S.RainWarning = v);
    }

    private void ClipboardSection()
    {
        Header("Clipboard");
        Group("Clipboard history");
        Toggle("Clicking an entry pastes it", "Otherwise it is only copied. Shift+click always only copies.", () => S.ClickPastes, v => S.ClickPastes = v);
        Seg("History size", "Pinned entries don't count", new[] { ("50", "50"), ("200", "200"), ("500", "500"), ("1000", "1000") },
            () => S.ClipboardLimit.ToString(), v => S.ClipboardLimit = int.Parse(v));
        TextRow("Don't record copies from these programs", "One process name per line. Password managers that mark copies as private are always skipped.",
            () => S.ClipboardIgnoreApps, v => S.ClipboardIgnoreApps = v, multiline: true);
    }

    private void ScreenshotsSection()
    {
        Header("Screenshots & recording", "Ctrl+Alt+S — an area, Ctrl+Alt+R — recording. Shortcuts can be changed in Hotkeys.");
        Group("Screenshots");
        TextRow("Screenshot folder", @"Full path, e.g. C:\Users\Name\Desktop. Empty — Pictures\Screenshots\Isle.",
            () => S.ScreenshotFolder, v => S.ScreenshotFolder = v);
        Toggle("Mark up the selection", "After selecting an area: arrow, box, pen, highlighter, blur, text and numbered steps right on it. Enter or ✓ saves; a click without dragging takes the whole monitor.", () => S.AnnotateScreenshots, v => S.AnnotateScreenshots = v);
        Seg("Little island after a screenshot", "A small island next to the big one: drag the picture into a chat, click to open. Hover keeps it.",
            new[] { ("Off", "0"), ("5 s", "5"), ("8 s", "8"), ("15 s", "15"), ("30 s", "30"), ("Until closed", "-1") },
            () => S.ShotPeekSeconds.ToString(), v => S.ShotPeekSeconds = int.Parse(v), below: true);
        Seg("Where it appears", null, new[] { ("Right of the island", "right"), ("Left of the island", "left"), ("Under the island", "below") },
            () => S.ShotPeekSide, v => S.ShotPeekSide = v, below: true);
        Seg("Its size", null, new[] { ("Small", "S"), ("Medium", "M"), ("Large", "L") }, () => S.ShotPeekSize, v => S.ShotPeekSize = v);
        Toggle("Also for other screenshot apps", "Print Screen, Win+Shift+S, Snipping Tool, Lightshot, ShareX, Greenshot and others",
            () => S.PeekWindowsShots, v => S.PeekWindowsShots = v);
        Toggle("Recent screenshots on the Shelf", "The last 8 screenshots and recordings: drag one into a chat, click to open, right-click to copy", () => S.RecentShots, v => S.RecentShots = v);
        Group("Screen recording");
        Seg("Frames per second", "60 is smoother for games and animations, 30 makes smaller files", new[] { ("30", "30"), ("60", "60") },
            () => S.RecordFps.ToString(), v => S.RecordFps = int.Parse(v));
        Seg("Sound", "What the PC plays (music, videos, calls) and/or your microphone",
            new[] { ("None", "none"), ("PC sound", "pc"), ("Microphone", "mic"), ("PC + microphone", "pcmic") },
            () => S.RecordAudio, v => S.RecordAudio = v, below: true);
        // one or more microphones, recorded together; none ticked = Windows' default one
        var micList = new StackPanel();
        foreach (var mic in _island.Audio.Microphones())
        {
            var id = mic.Id;
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var cb = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = S.RecordMic.Split('|').Contains(id), VerticalAlignment = VerticalAlignment.Center };
            cb.Click += (_, _) =>
            {
                var set = S.RecordMic.Split('|', StringSplitOptions.RemoveEmptyEntries).ToList();
                set.Remove(id);
                if (cb.IsChecked == true) set.Add(id);
                S.RecordMic = string.Join("|", set);
                Changed();
            };
            DockPanel.SetDock(cb, Dock.Right);
            row.Children.Add(cb);
            row.Children.Add(new TextBlock { Text = mic.Name, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            micList.Children.Add(row);
        }
        Row("Microphones for recordings", "Tick one or more — they're recorded together. None ticked: Windows' default microphone. Also on the recording bar.", null, micList);
        Toggle("Show the mouse pointer", null, () => S.RecordCursor, v => S.RecordCursor = v);
        Toggle("Use the Windows Snipping Tool recorder instead", "Opens Windows' own recorder in its window", () => S.RecordWithSnippingTool, v => S.RecordWithSnippingTool = v);
    }

    // ---------------- building blocks for the visual sections ----------------

    /// <summary>A free-form block inside a card (previews, chip groups).</summary>
    private void Block(UIElement content, params string[] searchWords)
    {
        if (!Matches(searchWords)) return;
        EnsureCard();
        if (_card.Children.Count > 0)
            _card.Children.Add(new Border { Height = 1, Background = Line, Margin = new Thickness(16, 0, 16, 0) });
        if (content is FrameworkElement fe) fe.Margin = new Thickness(16, 12, 16, 14);
        _card.Children.Add(content);
    }

    private static readonly Brush ChipOn = new SolidColorBrush(Color.FromArgb(0x40, 0x8E, 0x8C, 0xF8));
    private static readonly Brush ChipOnLine = new SolidColorBrush(Color.FromRgb(0x8E, 0x8C, 0xF8));

    /// <summary>A pill-shaped toggle with an icon, like Island's module chips.</summary>
    private Border Chip(string glyph, string label, Func<bool> get, Action<bool> set, Action after = null)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        if (glyph != null) sp.Children.Add(new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) });
        sp.Children.Add(new TextBlock { Text = L(label), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
        var chip = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(11, 6, 12, 6), Margin = new Thickness(0, 0, 6, 6), Cursor = Cursors.Hand, Child = sp, BorderThickness = new Thickness(1) };
        void Paint()
        {
            bool on = get();
            chip.Background = on ? ChipOn : Field;
            chip.BorderBrush = on ? ChipOnLine : Brushes.Transparent;
            sp.Opacity = on ? 1 : 0.6;
        }
        Paint();
        chip.MouseLeftButtonUp += (_, _) => { set(!get()); Paint(); Changed(); after?.Invoke(); };
        return chip;
    }

    private static TextBlock Caption(string text) =>
        new() { Text = Loc.T(text).ToUpperInvariant(), FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Dim, Margin = new Thickness(0, 6, 0, 7) };

    // ---------------- Tabs & modules ----------------

    private static readonly (string Key, string Glyph, string Label)[] HomeTileDefs =
    {
        ("area", "\uE7A8", "Area"), ("full", "\uE7F4", "Full screen"), ("ocr", "\uE8A5", "Screen text"), ("qr", "\uED14", "QR code"),
        ("color", "\uEF3C", "Color picker"), ("plain", "\uE75C", "Plain text"), ("record", "\uE714", "Record"), ("command", "\uE721", "Command"), ("draw", "\uEDFB", "Draw"),
    };

    private void Modules()
    {
        Header("Tabs & modules", "Pick what the island shows. The preview changes as you click.");

        // Home: chips on the left, a live sketch of the panel on the right
        Group("Home");
        if (Matches("Home player volume tiles launcher shortcuts area screenshot qr colour"))
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var left = new StackPanel { Margin = new Thickness(0, 0, 18, 0) };
            var preview = new Border { Width = 230, Height = 150, CornerRadius = new CornerRadius(12), Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x0B, 0x0D)),
                                       BorderBrush = Line, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(8) };
            void Redraw() => preview.Child = HomeSketch();
            Redraw();

            left.Children.Add(Caption("Left"));
            var w1 = new WrapPanel();
            w1.Children.Add(Chip("\uE8D6", "Player", () => S.MediaPlayer, v => S.MediaPlayer = v, Redraw));
            w1.Children.Add(Chip("\uE767", "Volume", () => S.HomeVolume, v => S.HomeVolume = v, Redraw));
            left.Children.Add(w1);
            left.Children.Add(Caption("Tiles"));
            var w2 = new WrapPanel();
            foreach (var (key, glyph, label) in HomeTileDefs)
            {
                var k = key;
                w2.Children.Add(Chip(glyph, label, () => S.HomeTiles.Contains(k), v =>
                {
                    S.HomeTiles.Remove(k);
                    if (v) S.HomeTiles.Insert(Math.Min(S.HomeTiles.Count, Array.FindIndex(HomeTileDefs, d => d.Key == k)), k);
                }, Redraw));
            }
            left.Children.Add(w2);
            left.Children.Add(Caption("Bottom"));
            var w3 = new WrapPanel();
            w3.Children.Add(Chip("\uE71D", "Shortcuts", () => S.Launcher, v => S.Launcher = v, Redraw));
            left.Children.Add(w3);

            grid.Children.Add(left);
            Grid.SetColumn(preview, 1);
            grid.Children.Add(preview);
            var saved = _filter; _filter = null;
            Block(grid);
            _filter = saved;
        }

        Group("Island tabs");
        if (Matches("tabs clipboard shelf text note weather calendar control"))
        {
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = L("A hidden tab still opens with its hotkey and command."), FontSize = 11.5, Foreground = Dim, Margin = new Thickness(0, 0, 0, 10) });
            var wrap = new WrapPanel();
            wrap.Children.Add(Chip("\uE77F", "Clipboard", () => S.TabClipboard, v => S.TabClipboard = v));
            wrap.Children.Add(Chip("\uE7B8", "Shelf", () => S.TabShelf, v => S.TabShelf = v));
            wrap.Children.Add(Chip("\uE8D2", "Text", () => S.TabText, v => S.TabText = v));
            wrap.Children.Add(Chip("\uE70B", "Note", () => S.TabNotes, v => S.TabNotes = v));
            wrap.Children.Add(Chip("\uE706", "Weather", () => S.TabWeather, v => S.TabWeather = v));
            wrap.Children.Add(Chip("\uE787", "Calendar", () => S.TabCalendar, v => S.TabCalendar = v));
            wrap.Children.Add(Chip("\uE9E9", "Control", () => S.TabControl, v => S.TabControl = v));
            sp.Children.Add(wrap);
            var saved = _filter; _filter = null;
            Block(sp);
            _filter = saved;
        }

        Group("Shelf");
        Toggle("File shelf", "Drop files on the island to keep them", () => S.ShelfModule, v => S.ShelfModule = v);

        Group("Command bar");
        Toggle("Find files", "Alt+Space finds files and folders by name", () => S.FileSearch, v => S.FileSearch = v);
        TextRow("Where to look for files", "Full folder paths, one per line. Empty — desktop, documents, downloads, pictures, music and videos.",
            () => S.SearchFolders, v => S.SearchFolders = v, multiline: true, placeholder: @"D:\Work", after: _island.RebuildFileIndex);
        Seg("Web search", "Where “Search the web” goes. Like my browser: Edge → Bing, Chrome / Firefox / Opera → Google, Brave → Brave Search",
            new[] { ("Like my browser", "Auto"), ("Google", "Google"), ("Bing", "Bing"), ("DuckDuckGo", "DuckDuckGo") },
            () => S.SearchEngine is "Yandex" ? "Auto" : S.SearchEngine, v => S.SearchEngine = v, below: true);
    }

    /// <summary>A small drawing of Home with the chosen blocks.</summary>
    private UIElement HomeSketch()
    {
        Brush block = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), acc = new SolidColorBrush(Color.FromArgb(0x66, 0x8E, 0x8C, 0xF8));
        Border B(Brush b, double h = double.NaN) => new() { Background = b, CornerRadius = new CornerRadius(4), Height = h, Margin = new Thickness(2) };
        var root = new DockPanel();
        // tab bar
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 0, 0, 4) };
        DockPanel.SetDock(tabs, Dock.Top);
        tabs.Children.Add(new Border { Width = 26, Height = 7, CornerRadius = new CornerRadius(3.5), Background = acc, Margin = new Thickness(0, 0, 3, 0) });
        int tabCount = new[] { S.TabClipboard, S.TabShelf, S.TabText, S.TabNotes, S.TabWeather, S.TabCalendar, S.TabControl }.Count(x => x);
        for (int i = 0; i < tabCount; i++) tabs.Children.Add(new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, Fill = block, Margin = new Thickness(0, 0, 3, 0) });
        root.Children.Add(tabs);
        if (S.Launcher) { var l = B(block, 16); DockPanel.SetDock(l, Dock.Bottom); root.Children.Add(l); }

        var body = new Grid();
        int n = S.HomeTiles.Count;
        bool player = S.MediaPlayer;
        if (player) body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(n > 0 ? 1.4 : 1, GridUnitType.Star) });
        if (n > 0) body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (player)
        {
            var col = new DockPanel();
            if (S.HomeVolume) { var v = B(block, 10); DockPanel.SetDock(v, Dock.Bottom); col.Children.Add(v); }
            col.Children.Add(B(acc));
            body.Children.Add(col);
        }
        if (n > 0)
        {
            int cols = player ? (n == 1 ? 1 : 2) : 4;
            var ug = new UniformGrid { Columns = cols, Rows = Math.Max(1, (int)Math.Ceiling(n / (double)cols)) };
            for (int i = 0; i < n; i++) ug.Children.Add(B(block));
            Grid.SetColumn(ug, player ? 1 : 0);
            body.Children.Add(ug);
        }
        if (!player && n == 0) body.Children.Add(new TextBlock { Text = L("Empty"), Foreground = Dim, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        root.Children.Add(body);
        return root;
    }

    // ---------------- Window layouts ----------------

    private string _wlMonitor, _wlLayout = "halves";

    private void WindowLayouts()
    {
        Header("Window layouts", "Give apps a place on a screen once — Isle puts them there every time they open. Handy for Discord, Spotify, a browser…");
        var mons = Native.Monitors().OrderBy(m => m.Left).ToList();
        if (mons.Count == 0) return;
        _wlMonitor ??= (mons.FirstOrDefault(m => m.Primary) ?? mons[0]).Name;
        if (!mons.Any(m => m.Name == _wlMonitor)) _wlMonitor = mons[0].Name;
        string MonName(Native.MonitorInfo m) => MonLabel(m, mons.IndexOf(m));

        Group("Automatic");
        Toggle("Put apps in their place when they open", "Each window is moved once when it appears; you can still move it afterwards",
            () => S.AutoArrange, v => S.AutoArrange = v);
        if (Matches("Remember where my windows are now", "snapshot save positions"))
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            var snap = SmallButton("Remember where my windows are now", () =>
            {
                var snapRules = WindowLayoutService.Snapshot();
                S.WindowRules.RemoveAll(r => snapRules.Any(n => string.Equals(n.Process, r.Process, StringComparison.OrdinalIgnoreCase)));
                S.WindowRules.AddRange(snapRules);
                Changed();
                Show("Layouts");
            });
            var arrange = SmallButton("Arrange now", () => _island.ArrangeWindows());
            arrange.Margin = new Thickness(6, 0, 0, 0);
            buttons.Children.Add(snap); buttons.Children.Add(arrange);
            var saved = _filter; _filter = null;
            Row("Quick setup", "Arrange your apps the way you like, then save it in one click", null, buttons);
            _filter = saved;
        }

        Group("Grid");
        if (!Matches("grid layout zones monitor halves thirds quarters")) return;
        var editor = new StackPanel();

        // monitor
        editor.Children.Add(Caption("Screen"));
        editor.Children.Add(SegControl(mons.Select(m => (MonName(m), m.Name)).ToArray(), () => _wlMonitor, v => { _wlMonitor = v; Show("Layouts"); }));

        // layout thumbnails, like Windows' snap layouts
        editor.Children.Add(Caption("Layout"));
        var thumbs = new WrapPanel();
        foreach (var (key, name, zones) in WindowLayoutService.Layouts)
        {
            var c = new Canvas { Width = 64, Height = 38 };
            foreach (var z in zones)
            {
                var r = new Border { Width = z.W * 64 - 3, Height = z.H * 38 - 3, CornerRadius = new CornerRadius(3),
                                     Background = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)) };
                Canvas.SetLeft(r, z.X * 64 + 1.5); Canvas.SetTop(r, z.Y * 38 + 1.5);
                c.Children.Add(r);
            }
            bool sel = key == _wlLayout;
            var tb = new Border { Child = c, Padding = new Thickness(5), Margin = new Thickness(0, 0, 6, 6), CornerRadius = new CornerRadius(8), Cursor = Cursors.Hand,
                                  Background = sel ? ChipOn : Field, BorderBrush = sel ? ChipOnLine : Brushes.Transparent, BorderThickness = new Thickness(1), ToolTip = L(name) };
            var k = key;
            tb.MouseLeftButtonUp += (_, _) => { _wlLayout = k; Show("Layouts"); };
            thumbs.Children.Add(tb);
        }
        editor.Children.Add(thumbs);

        // the chosen layout, big: each zone lists its apps and has a "+"
        editor.Children.Add(Caption("Apps in each part"));
        var mon = mons.First(m => m.Name == _wlMonitor);
        double aspect = (mon.Right - mon.Left) / (double)Math.Max(1, mon.WorkBottom - mon.WorkTop);
        double W = 520, H = Math.Round(W / aspect);
        var big = new Canvas { Width = W, Height = H, HorizontalAlignment = HorizontalAlignment.Left };
        var layout = WindowLayoutService.Layouts.First(l => l.Key == _wlLayout);
        for (int zi = 0; zi < layout.Zones.Length; zi++)
        {
            var z = layout.Zones[zi];
            int zone = zi;
            var apps = S.WindowRules.Where(r => r.Monitor == _wlMonitor && r.Layout == _wlLayout && r.Zone == zone).ToList();
            var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            foreach (var r in apps)
            {
                var rr = r;
                var chip = new Border { Background = ChipOn, BorderBrush = ChipOnLine, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                                        Padding = new Thickness(9, 4, 6, 4), Margin = new Thickness(0, 0, 0, 5), HorizontalAlignment = HorizontalAlignment.Center };
                var cp = new StackPanel { Orientation = Orientation.Horizontal };
                cp.Children.Add(new TextBlock { Text = rr.Title.Length > 0 ? rr.Title : rr.Process, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
                var x = new Button { Style = (Style)FindResource("GlyphButton"), Content = "\uE711", FontSize = 8, Padding = new Thickness(6, 3, 2, 3), Margin = new Thickness(4, 0, 0, 0) };
                x.Click += (_, _) => { S.WindowRules.Remove(rr); Changed(); Show("Layouts"); };
                cp.Children.Add(x);
                chip.Child = cp;
                content.Children.Add(chip);
            }
            var add = new Button { Style = (Style)FindResource("IsleButton"), Background = Field, Padding = new Thickness(10, 4, 10, 4), HorizontalAlignment = HorizontalAlignment.Center,
                                   Content = new TextBlock { Text = "+ " + L("App"), FontSize = 12 } };
            add.Click += (_, _) =>
            {
                var menu = new ContextMenu { PlacementTarget = add, Placement = PlacementMode.Bottom };
                var open = WindowLayoutService.OpenWindows().GroupBy(w => w.Process, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).OrderBy(w => w.Process).ToList();
                if (open.Count == 0) menu.Items.Add(new MenuItem { Header = L("Open the app first, then add it here"), IsEnabled = false });
                foreach (var w in open)
                {
                    var ww = w;
                    var mi = new MenuItem { Header = WindowLayoutService.Friendly(ww.Process) + "   " + (ww.Title.Length > 34 ? ww.Title[..34] + "…" : ww.Title) };
                    mi.Click += (_, _) =>
                    {
                        S.WindowRules.RemoveAll(r => string.Equals(r.Process, ww.Process, StringComparison.OrdinalIgnoreCase));
                        S.WindowRules.Add(new WindowRule { Process = ww.Process, Title = WindowLayoutService.Friendly(ww.Process), Monitor = _wlMonitor,
                                                           Layout = _wlLayout, Zone = zone, X = z.X, Y = z.Y, W = z.W, H = z.H });
                        Changed();
                        _island.ArrangeWindows();
                        Show("Layouts");
                    };
                    menu.Items.Add(mi);
                }
                menu.IsOpen = true;
            };
            content.Children.Add(add);
            var cell = new Border
            {
                Width = z.W * W - 6, Height = z.H * H - 6, CornerRadius = new CornerRadius(10), Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1), Child = content
            };
            Canvas.SetLeft(cell, z.X * W + 3); Canvas.SetTop(cell, z.Y * H + 3);
            big.Children.Add(cell);
        }
        editor.Children.Add(new Border { Child = big, Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x0B, 0x0D)), CornerRadius = new CornerRadius(12),
                                         Padding = new Thickness(6), HorizontalAlignment = HorizontalAlignment.Left });
        var save = _filter; _filter = null;
        Block(editor);
        _filter = save;

        // every saved place
        Group("Saved places");
        if (S.WindowRules.Count == 0) Row("No apps yet", "Add an app to a part of the grid above, or use “Remember where my windows are now”", null);
        foreach (var r in S.WindowRules.ToList())
        {
            var rr = r;
            var m = mons.FirstOrDefault(x => x.Name == rr.Monitor);
            string where = (m != null ? MonName(m) : rr.Monitor) + " · " +
                           (rr.Zone >= 0 ? L(WindowLayoutService.Layouts.FirstOrDefault(l => l.Key == rr.Layout).Name ?? "") + $" {rr.Zone + 1}"
                                         : $"{Math.Round(rr.W * 100)}% × {Math.Round(rr.H * 100)}%");
            Row(rr.Title.Length > 0 ? rr.Title : rr.Process, where, SmallButton("Remove", () => { S.WindowRules.Remove(rr); Changed(); Show("Layouts"); }));
        }
    }

    private void About()
    {
        Header("Updates & about");
        Group();
        Row("Isle", VersionText.Text + " " + L("· your own island for Windows"), null);
        Row(L("Updates"), UpdateStatus(), SmallButton("Check now", () => _ = _island.CheckUpdatesAsync(true)));
        Toggle("Check for updates automatically", "Once a day; a card asks before anything is installed", () => S.AutoUpdate, v => S.AutoUpdate = v);
        Row("Data folder", @"Settings, notes, clipboard and shelf — %AppData%\Isle", SmallButton("Open", _island.OpenDataFolder));

        Group("Install & move");
        Row("Installed", Installer.RunningInstalled
                ? L("Yes — in the Start menu and in Windows Settings → Apps, where you can uninstall it")
                : L("Running from") + " " + System.IO.Path.GetDirectoryName(Environment.ProcessPath),
            Installer.RunningInstalled ? null : SmallButton("Install", () =>
            {
                try { _island.SaveSettings(); Installer.InstallAndRestart(); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "Isle"); }
            }));
        Row("Export settings", "Everything you set up, in one .isle file: for a new PC or to give a friend your setup",
            SmallButton("Export…", () => ExportSettings(false)));
        Row("Export everything", "Settings plus notes, launcher, calendar plans, window layouts",
            SmallButton("Export…", () => ExportSettings(true)));
        Row("Import", "Takes the settings from an .isle file; Isle restarts", SmallButton("Import…", ImportSettings));
        Row("Network", "Only weather (MET Norway, Open-Meteo), exchange rates (open.er-api.com) and phone transfer on your home Wi-Fi. Everything else stays on this PC.", null);
    }

    private void ExportSettings(bool everything)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = everything ? $"Isle backup {DateTime.Now:yyyy-MM-dd}.isle" : "Isle settings.isle",
            Filter = "Isle settings (*.isle)|*.isle", DefaultExt = ".isle"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            _island.SaveSettings();
            Installer.Export(dlg.FileName, everything);
            _island.Notify("ok", L("Settings exported"), System.IO.Path.GetFileName(dlg.FileName));
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Isle"); }
    }

    private void ImportSettings()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Isle settings (*.isle)|*.isle" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            Store.Frozen = true;     // nothing may write the old settings over the imported ones on the way out
            int n = Installer.Import(dlg.FileName);
            if (n == 0) { Store.Frozen = false; MessageBox.Show(this, L("There are no Isle settings in this file."), "Isle"); return; }
            Installer.RestartIsle();
        }
        catch (Exception ex) { Store.Frozen = false; MessageBox.Show(this, ex.Message, "Isle"); }
    }

    private string UpdateStatus()
    {
        var u = _island.Updates;
        var cur = L("Version") + " " + u.Current.ToString(3);
        if (u.Latest != null && u.Latest > u.Current) return cur + " · " + string.Format(L("{0} is available"), u.Latest.ToString(3));
        return u.Error != null ? cur + " · " + L(u.Error) : cur;
    }

    // =====================================================================
    //  Calendar
    // =====================================================================

    private static readonly string[] CalColors = { "#BF5AF2", "#0A84FF", "#30D158", "#FF9F0A", "#FF375F", "#64D2FF" };

    private void CalendarSection()
    {
        Header("Calendar", "Isle reads calendars from their private iCal link: no sign-in, read-only, the link stays on this PC.");

        Group("Your calendars");
        foreach (var c in S.Calendars.ToList())
        {
            var cc = c;
            var dot = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 0, 10, 0), Cursor = Cursors.Hand, ToolTip = L("Change colour") };
            void Paint() { try { dot.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(cc.Color)); } catch { } }
            Paint();
            dot.MouseLeftButtonUp += (_, _) =>
            {
                int i = Array.IndexOf(CalColors, cc.Color);
                cc.Color = CalColors[(i + 1) % CalColors.Length];
                Paint(); Changed(); _island.ReloadCalendar();
            };
            var on = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = cc.Enabled, Margin = new Thickness(0, 0, 10, 0) };
            on.Click += (_, _) => { cc.Enabled = on.IsChecked == true; Changed(); _island.ReloadCalendar(); };
            var del = SmallButton("Remove", () => { S.Calendars.Remove(cc); Changed(); _island.ReloadCalendar(); Show("Calendar"); });
            var right = new StackPanel { Orientation = Orientation.Horizontal };
            right.Children.Add(dot); right.Children.Add(on); right.Children.Add(del);
            var host = new Uri(cc.Url.Replace("webcal://", "https://"), UriKind.RelativeOrAbsolute);
            Row(cc.Name, host.IsAbsoluteUri ? host.Host : cc.Url, right);
        }
        if (S.Calendars.Count == 0 && _filter == null) Row("No calendars yet", "Add one below", null);
        if (_island.Calendar.Error != null && _filter == null) Row("⚠ " + _island.Calendar.Error, null, null);

        Group("Add a calendar");
        if (Matches("Add a calendar", "google outlook icloud ics ical link"))
        {
            var name = Input("", false, L("Name, e.g. Work"));
            var url = Input("", false, "https://calendar.google.com/calendar/ical/…/basic.ics");
            var add = SmallButton("Add", () => { });
            var status = new TextBlock { FontSize = 11.5, Foreground = Dim, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
            add.Click += async (_, _) =>
            {
                var u = url.Text.Trim();
                if (!(u.StartsWith("http", StringComparison.OrdinalIgnoreCase) || u.StartsWith("webcal", StringComparison.OrdinalIgnoreCase)))
                { status.Text = L("Paste the iCal link (it starts with https:// or webcal://)."); return; }
                var src = new CalendarSource { Name = name.Text.Trim().Length > 0 ? name.Text.Trim() : L("Calendar"), Url = u,
                                               Color = CalColors[S.Calendars.Count % CalColors.Length] };
                S.Calendars.Add(src);
                Changed();
                status.Text = L("Loading…");
                await _island.Calendar.RefreshAsync(S.Calendars);
                Show("Calendar");
            };
            var stack = new StackPanel();
            stack.Children.Add(name);
            var dock = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            add.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(add, Dock.Right);
            dock.Children.Add(add);
            dock.Children.Add(url);
            stack.Children.Add(dock);
            stack.Children.Add(status);
            var saved = _filter; _filter = null;
            Row("Add a calendar", null, null, stack);
            _filter = saved;
        }

        Group("Where to find the link");
        Row("Google Calendar", "calendar.google.com → ⚙ Settings → click your calendar on the left → Integrate calendar → copy “Secret address in iCal format”.",
            SmallButton("Open", () => OpenUrl("https://calendar.google.com/calendar/r/settings")));
        Row("Outlook / Microsoft 365", "outlook.com → ⚙ Settings → Calendar → Shared calendars → Publish a calendar → “Can view all details” → copy the ICS link.",
            SmallButton("Open", () => OpenUrl("https://outlook.live.com/calendar/0/options/calendar/SharedCalendars")));
        Row("iCloud", "Calendar app on iPhone or Mac → ⓘ next to the calendar → Public Calendar → share the link.", null);

        Group("In the island");
        Seg("Card before a meeting", "With a Join button for Meet, Zoom and Teams links",
            new[] { ("Off", "0"), ("5 min", "5"), ("10 min", "10"), ("15 min", "15") },
            () => S.CalendarLead.ToString(), v => S.CalendarLead = int.Parse(v));
        Toggle("Next meeting in the pill", "Its name and the minutes left, 15 minutes before it starts", () => S.NextEventInPill, v => S.NextEventInPill = v);
        Toggle("Today's plans on Home", "A thin strip under the apps with the next plans of the day", () => S.TodayOnHome, v => S.TodayOnHome = v);
    }

    private static void OpenUrl(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    // =====================================================================
    //  Devices & focus
    // =====================================================================

    private void DevicesSection()
    {
        Header("Devices & batteries", "Controllers, headphones, mice and keyboards: their charge on the Control tab and in the pill.");
        Group("Batteries");
        Toggle("Device batteries", "PlayStation and Xbox controllers, Bluetooth headphones and mice — on the Control tab, with a card when one runs low",
            () => S.DeviceBatteries, v => S.DeviceBatteries = v);
        Dropdown("Battery in the pill", "A small icon and the charge next to the clock while that device is connected",
            () => new List<(string, string)> { (L("Off"), "off"), (L("Controller"), "gamepad"), (L("Mouse"), "mouse"), (L("Keyboard"), "keyboard"), (L("Headphones"), "headset"), (L("Whichever is lowest"), "any") },
            () => S.BatteryInPill, v => S.BatteryInPill = v);
        Seg("How it looks", "Device icon and %, a battery that empties, both, or just the icon coloured by its charge",
            new[] { ("Icon %", "icon"), ("Battery %", "battery"), ("Icon + battery", "both"), ("Icon", "only") },
            () => S.BatteryPillStyle, v => S.BatteryPillStyle = v);
        Row("A mouse or keyboard isn't shown?", "Isle reads Logitech, PlayStation, Xbox, Bluetooth and mice that report their battery the standard way. For others, make a device report and send it to the developer.",
            SmallButton("Device report", () =>
            {
                try
                {
                    var path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Isle device report.txt");
                    File.WriteAllText(path, Isle.Services.GenericHidBattery.Report());
                    System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
                }
                catch { }
            }));

        Group("Cards");
        Seg("Battery cards", "For this computer's battery; devices get a card when they run low", new[] { ("Never", "Never"), ("When low", "Low"), ("Also on plug/unplug", "Always") },
            () => S.BatteryCards, v => S.BatteryCards = v, below: true);
        Seg("Low battery is", null, new[] { ("10 %", "10"), ("15 %", "15"), ("20 %", "20"), ("30 %", "30") },
            () => S.LowBattery.ToString(), v => S.LowBattery = int.Parse(v));
    }

    private void FocusSection()
    {
        Header("Focus", "Work in blocks with breaks between them; the island stays quiet meanwhile.");
        Group("Timing");
        Seg("Focus length", null, new[] { ("15 min", "15"), ("25 min", "25"), ("45 min", "45"), ("60 min", "60") },
            () => S.FocusMinutes.ToString(), v => S.FocusMinutes = int.Parse(v));
        Seg("Break length", null, new[] { ("5 min", "5"), ("10 min", "10"), ("15 min", "15") },
            () => S.BreakMinutes.ToString(), v => S.BreakMinutes = int.Parse(v));
        Group("While focusing");
        Toggle("Quiet while focusing", "Only reminders, timers, meetings and warnings show up", () => S.FocusSilence, v => S.FocusSilence = v);
        Row("Start", "Also from the Control tab or the command bar (“focus”)", SmallButton("Start focus", () => _island.StartFocus()));
    }

    private void Quit_Click(object sender, RoutedEventArgs e) => _island.Quit();
}
