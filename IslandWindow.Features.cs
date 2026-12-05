using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Isle.Core;
using Isle.Services;

namespace Isle;

/// <summary>Calendar, device batteries, focus mode, album colours and updates.</summary>
public partial class IslandWindow
{
    private readonly CalendarService _calendar = new();
    private readonly DeviceBatteryService _batteries = new();
    private readonly UpdateService _updates = new();
    private readonly WindowLayoutService _layouts = new();
    public WindowLayoutService Layouts => _layouts;

    /// <summary>Puts every app with a rule where it belongs, now.</summary>
    public void ArrangeWindows() => RunArrange(onlyNew: false);

    private int _arranging;

    /// <summary>Placing waits a moment for apps to settle, so it runs off the UI thread (the island never stutters).</summary>
    private void RunArrange(bool onlyNew)
    {
        if (Interlocked.Exchange(ref _arranging, 1) == 1) return;
        var rules = _settings.WindowRules.ToList();
        Task.Run(() =>
        {
            try { _layouts.Arrange(rules, onlyNew); }
            catch { }
            finally { Interlocked.Exchange(ref _arranging, 0); }
        });
    }
    private readonly Dictionary<string, DateTime> _calFired = new();   // card key → event start (old ones are dropped)
    private readonly HashSet<string> _lowWarned = new();
    private readonly Dictionary<string, int> _lowSeen = new();
    private DateTime _hidChanged;
    private HashSet<string> _knownDevices;
    private DateTime _calDay = DateTime.Today;
    private bool _scanning;

    public CalendarService Calendar => _calendar;
    public UpdateService Updates => _updates;

    private void InitFeatures()
    {
        _calendar.Changed += () => Dispatcher.InvokeAsync(() => { RenderCalendar(); UpdateCompact(); });
        _ = _calendar.RefreshAsync(_settings.Calendars);
        _ = ScanDevicesAsync();
        Dispatcher.InvokeAsync(async () => { await Task.Delay(TimeSpan.FromSeconds(25)); await CheckUpdatesAsync(false); });
        StartPassThrough();
        DataObject.AddPastingHandler(CalQuick, CalQuick_Pasting);
        // a device plugged in or out (a charging cable too): read batteries again in a moment instead of waiting
        try
        {
            HidSharp.DeviceList.Local.Changed += (_, _) => Dispatcher.InvokeAsync(async () =>
            {
                if ((DateTime.Now - _hidChanged).TotalSeconds < 3) return;
                _hidChanged = DateTime.Now;
                await Task.Delay(2000);
                _ = ScanDevicesAsync();
            });
        }
        catch { }
    }

    /// <summary>Every second, from OnTick.</summary>
    private void FeaturesTick(long secs)
    {
        if (secs % 900 == 0 && _settings.Calendars.Count > 0) _ = _calendar.RefreshAsync(_settings.Calendars);
        // batteries: every 20 s, every 5 s while the Control tab is open (plugging in a cable shows up quickly)
        // (once a minute while a game is full screen: less talking to the mouse while it matters most)
        if (secs % (_hiddenForFullscreen ? 60 : 20) == 10 || (_expanded && TabControl.IsChecked == true && secs % 5 == 0)) _ = ScanDevicesAsync();
        if (secs % (6 * 3600) == 0 && secs > 0) _ = CheckUpdatesAsync(false);
        CalendarCards();
        if (secs % 2 == 0 && _settings.AutoArrange && _settings.WindowRules.Count > 0)
            RunArrange(onlyNew: true);
        FocusTick();
        if (secs % 60 == 0) _voice?.Trim();          // the speech model leaves memory when unused for a while
        if (TabCalendar.IsChecked == true && _expanded && secs % 30 == 0) RenderCalendar();
        else if (secs % 30 == 0) RenderTodayStrip();
    }

    // =====================================================================
    //  Calendar
    // =====================================================================

    public void ReloadCalendar() => _ = _calendar.RefreshAsync(_settings.Calendars);

    private void CalendarCards()
    {
        var now = DateTime.Now;
        if (_calFired.Count > 200)
            foreach (var k in _calFired.Where(kv => kv.Value < now.AddHours(-2)).Select(kv => kv.Key).ToList()) _calFired.Remove(k);
        foreach (var e in _calendar.Events)
        {
            int lead = e.Reminder ?? _settings.CalendarLead;
            // reminders off: a meeting with a link still gets its "Join" card when it starts
            if (lead < 0 || (lead == 0 && e.Reminder == null)) { if (e.Link == null) continue; lead = 1; }
            if (e.AllDay || e.Start < now.AddMinutes(-2) || e.Start > now.AddMinutes(lead)) continue;
            bool starting = e.Start <= now.AddSeconds(30);
            var key = e.Key + (starting ? "|now" : "|soon");
            if (!_calFired.TryAdd(key, e.Start)) continue;
            if (!starting && _calFired.ContainsKey(e.Key + "|now")) continue;
            int mins = (int)Math.Ceiling((e.Start - now).TotalMinutes);
            var card = new AlertData
            {
                Kind = "calendar",
                Title = e.Title,
                Sub = (starting ? L("Starting now") : string.Format(L("In {0} min"), mins)) + " · " + TimeRange(e)
                      + (string.IsNullOrEmpty(e.Location) || e.Link != null ? "" : " · " + e.Location)
            };
            if (e.Link != null)
            {
                var link = e.Link;
                card.Actions.Add((L("Join"), null, true, () => { OpenUrl(link); DismissCard(card); }));
            }
            card.Actions.Add((null, "", false, () => DismissCard(card)));
            ShowCard(card, starting ? 20 : 14);
            if (starting) System.Media.SystemSounds.Asterisk.Play();
        }
    }

    private static void OpenUrl(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private string TimeRange(CalEvent e)
    {
        if (e.AllDay) return L("All day");
        string f = Use12h ? "h:mm tt" : "HH:mm";
        return e.End > e.Start ? $"{e.Start.ToString(f)} – {e.End.ToString(f)}" : e.Start.ToString(f);
    }

    /// <summary>"Standup · 12 min" for the idle pill, or null.</summary>
    private (string Text, CalEvent Ev)? CalendarHint()
    {
        if (!_settings.NextEventInPill) return null;
        var now = DateTime.Now;
        var e = _calendar.Next(now);
        if (e == null || e.Start > now.AddMinutes(15) || e.Start < now.AddMinutes(-5)) return null;
        int m = (int)Math.Ceiling((e.Start - now).TotalMinutes);
        var when = m <= 0 ? L("now") : $"{m} {L("min")}";
        var t = e.Title.Length > 26 ? e.Title[..26] + "…" : e.Title;
        return ($"{t} · {when}", e);
    }

    private string CalViewMode => CalViewWeek?.IsChecked == true ? "week" : CalViewDay?.IsChecked == true ? "day" : "month";

    private void CalPrev_Click(object sender, RoutedEventArgs e) => CalStep(-1);
    private void CalNext_Click(object sender, RoutedEventArgs e) => CalStep(1);

    private void CalStep(int dir)
    {
        _calDay = CalViewMode switch
        {
            "week" => _calDay.AddDays(7 * dir),
            "day" => _calDay.AddDays(dir),
            _ => new DateTime(_calDay.Year, _calDay.Month, 1).AddMonths(dir)
        };
        RenderCalendar();
    }

    private void CalView_Checked(object sender, RoutedEventArgs e)
    {
        if (CalMonthView == null) return;
        bool month = CalViewMode == "month";
        CalMonthView.Visibility = month ? Visibility.Visible : Visibility.Collapsed;
        CalTimeView.Visibility = month ? Visibility.Collapsed : Visibility.Visible;
        CalEditor.Visibility = Visibility.Collapsed;
        _scrolledTimeline = false;
        RenderCalendar();
    }
    private void CalToday_Click(object sender, RoutedEventArgs e) { _calDay = DateTime.Today; RenderCalendar(); }
    private void CalConnect_Click(object sender, RoutedEventArgs e) => OpenSettings("Calendar");

    /// <summary>Month grid on the left, the chosen day and the days after it on the right.</summary>
    private void RenderCalendar()
    {
        if (PageCalendar == null) return;
        var culture = Loc.Culture;
        CalMonth.Text = culture.TextInfo.ToTitleCase(_calDay.ToString("MMMM yyyy", culture));

        CalGrid.Children.Clear();
        int firstDow = (int)culture.DateTimeFormat.FirstDayOfWeek;
        for (int i = 0; i < 7; i++)
        {
            var name = culture.DateTimeFormat.AbbreviatedDayNames[(firstDow + i) % 7];
            CalGrid.Children.Add(new TextBlock { Text = name.Length > 2 ? name[..2] : name, FontSize = 10.5, Foreground = (Brush)FindResource("FgDim"),
                                                 HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 4) });
        }
        var first = new DateTime(_calDay.Year, _calDay.Month, 1);
        int lead = ((int)first.DayOfWeek - firstDow + 7) % 7;
        var start = first.AddDays(-lead);
        for (int i = 0; i < 42; i++)
        {
            var d = start.AddDays(i);
            bool inMonth = d.Month == _calDay.Month, today = d == DateTime.Today, sel = d == _calDay.Date;
            var dots = _calendar.On(d).Select(x => x.Color).Distinct().Take(3).ToList();
            var cell = new Grid { Height = 25, Cursor = Cursors.Hand, Background = Brushes.Transparent };
            cell.Children.Add(new Border
            {
                Width = 23, Height = 23, CornerRadius = new CornerRadius(11.5),
                Background = today ? new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A)) : sel ? (Brush)FindResource("Ink26") : Brushes.Transparent
            });
            cell.Children.Add(new TextBlock
            {
                Text = d.Day.ToString(), FontSize = 11.5, FontWeight = today || sel ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = today ? Brushes.White : inMonth ? (Brush)FindResource("Fg") : (Brush)FindResource("Ink38"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 2)
            });
            if (dots.Count > 0)
            {
                var sp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom };
                foreach (var c in dots) sp.Children.Add(new Ellipse { Width = 3.5, Height = 3.5, Fill = new SolidColorBrush(c), Margin = new Thickness(0.8, 0, 0.8, 0) });
                cell.Children.Add(sp);
            }
            var dd = d;
            cell.ToolTip = L("Double-click to add a plan");
            cell.MouseLeftButtonDown += (_, ev) =>
            {
                if (ev.ClickCount == 2) { ev.Handled = true; _calDay = dd; OpenEditor(NewPlan(dd), true); }
            };
            cell.MouseLeftButtonUp += (_, _) => { if (_calDay != dd) { _calDay = dd; RenderCalendar(); } };
            CalGrid.Children.Add(cell);
        }

        // agenda: the chosen day, then the next days that have something
        CalList.Children.Clear();
        CalStatus.Text = _calendar.Error != null ? "⚠ " + _calendar.Error
                       : _settings.Calendars.Count == 0 ? L("Plans made in Isle")
                       : _calendar.LastSync == default ? L("Loading…")
                       : L("Updated") + " " + _calendar.LastSync.ToString(Use12h ? "h:mm tt" : "HH:mm");

        int shownDays = 0, rows = 0;
        for (int k = 0; k < 45 && shownDays < 8; k++)
        {
            var day = _calDay.Date.AddDays(k);
            var evs = _calendar.On(day).OrderBy(x => !x.AllDay).ThenBy(x => x.Start).ToList();
            if (evs.Count == 0 && k > 0) continue;
            shownDays++;
            rows += evs.Count;
            string label = day == DateTime.Today ? L("Today") : day == DateTime.Today.AddDays(1) ? L("Tomorrow")
                         : culture.TextInfo.ToTitleCase(day.ToString("dddd, d MMMM", culture));
            var head = new DockPanel { Margin = new Thickness(2, CalList.Children.Count == 0 ? 0 : 10, 0, 5) };
            var plus = new Button { Style = (Style)FindResource("GlyphButton"), Content = "\uE710", FontSize = 9, Padding = new Thickness(6, 3, 6, 3), ToolTip = L("New plan") };
            var dd = day;
            plus.Click += (_, _) => OpenEditor(NewPlan(dd), true);
            DockPanel.SetDock(plus, Dock.Right);
            head.Children.Add(plus);
            head.Children.Add(new TextBlock { Text = label, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("FgDim"), VerticalAlignment = VerticalAlignment.Center });
            CalList.Children.Add(head);
            if (evs.Count == 0)
                CalList.Children.Add(new TextBlock { Text = L("Nothing planned"), FontSize = 12, Foreground = (Brush)FindResource("Ink80"), Margin = new Thickness(2, 0, 0, 0) });
            foreach (var ev in evs) CalList.Children.Add(EventRow(ev));
        }
        CalEmpty.Visibility = _calendar.Events.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CalConnectBtn.Visibility = _settings.Calendars.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CalScroll.Visibility = _calendar.Events.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (CalViewMode != "month") RenderTimeline();
        RenderTodayStrip();
    }

    // ---------- Home: the rest of today ----------

    private string _todaySig;

    /// <summary>The next plans of today as small chips under the apps on Home (a meeting about to start gets "Join").</summary>
    private void RenderTodayStrip()
    {
        try { RenderTodayStripCore(); }
        catch (Exception ex) { DebugLog("today strip: " + ex.Message); }
    }

    private void RenderTodayStripCore()
    {
        if (TodayStrip == null) return;
        var now = DateTime.Now;
        var left = !_settings.TodayOnHome ? new List<CalEvent>()
                 : _calendar.On(DateTime.Today).Where(x => x.AllDay || x.End > now)
                            .OrderBy(x => !x.AllDay).ThenBy(x => x.Start).ToList();
        var sig = string.Join("|", left.Select(x => x.Key + (x.Start <= now.AddMinutes(10) ? "!" : ""))) + now.ToString("HHmm")[..3];
        if (sig == _todaySig) return;
        _todaySig = sig;
        TodayPlans.Children.Clear();
        Brush dim = (Brush)FindResource("FgDim");
        foreach (var ev in left.Take(3))
        {
            bool soon = !ev.AllDay && ev.Start <= now.AddMinutes(10);
            var chip = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 2, ev.Link != null && soon ? 3 : 8, 2), Margin = new Thickness(0, 0, 5, 0),
                                    Background = soon ? new SolidColorBrush(Color.FromArgb(0x33, ev.Color.R, ev.Color.G, ev.Color.B)) : (Brush)FindResource("Ink14"),
                                    Cursor = Cursors.Hand, ToolTip = $"{ev.Title}\n{TimeRange(ev)}" + (string.IsNullOrEmpty(ev.Location) ? "" : "\n" + ev.Location) };
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = new SolidColorBrush(ev.Color), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            string when = ev.AllDay ? L("All day")
                        : ev.Start <= now ? L("now")
                        : ev.Start.ToString(Use12h ? "h:mm tt" : "HH:mm");
            sp.Children.Add(new TextBlock { Text = when, FontSize = 11, Foreground = dim, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) });
            sp.Children.Add(new TextBlock { Text = ev.Title, FontSize = 11.5, FontWeight = FontWeights.SemiBold, MaxWidth = 150, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            if (ev.Link != null && soon)
            {
                var join = new Button { Style = (Style)FindResource("IsleButton"), Background = (Brush)FindResource("Ink"), Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(6, 0, 0, 0),
                                        Content = new TextBlock { Text = L("Join"), FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("InkInv") } };
                var link = ev.Link;
                join.Click += (_, _) => OpenUrl(link);
                sp.Children.Add(join);
            }
            chip.Child = sp;
            var e0 = ev;
            chip.MouseLeftButtonUp += (_, a) =>
            {
                if (a.OriginalSource is DependencyObject d && FindParent<Button>(d) != null) return;
                OpenCalendarAt(e0);
            };
            TodayPlans.Children.Add(chip);
        }
        TodayStripMore.Text = left.Count > 3 ? "+" + (left.Count - 3) : "";
        var vis = left.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (TodayStrip.Visibility != vis)
        {
            TodayStrip.Visibility = vis;
            if (TabHome.IsChecked == true)
            {
                Expanded.Height = TabHeight() - 24;
                if (_expanded) AnimateSize(ExpandedW, TabHeight(), 250);
            }
        }
    }

    private static T FindParent<T>(DependencyObject d) where T : DependencyObject
    {
        while (d != null && d is not T) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

    private void OpenCalendarAt(CalEvent ev)
    {
        _calDay = ev.Start.Date;
        TabCalendar.IsChecked = true;
        if (ev.Editable && _calendar.FindLocal(ev.LocalId) is { } le) OpenEditor(le, false, ev.Start);
    }

    private void TodayStrip_Open(object sender, MouseButtonEventArgs e)
    {
        _calDay = DateTime.Today;
        TabCalendar.IsChecked = true;
    }

    // ---------- plans out of text: dropped, pasted, or from the Shelf ----------

    /// <summary>Text or a file dropped on the calendar (or pasted as a long text): a plan with the day and time found in it.</summary>
    private void PlanFromDrop(IDataObject data)
    {
        try
        {
            if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                var f = files[0];
                var ext = System.IO.Path.GetExtension(f).ToLowerInvariant();
                if (ext == ".ics")
                {
                    var list = CalendarService.Parse(File.ReadAllText(f), "", Colors.Orange, DateTime.Today.AddYears(-1), DateTime.Today.AddYears(2));
                    int n = 0;
                    foreach (var x in list.Take(100))
                    {
                        if (_calendar.Local.Any(l => l.Title == x.Title && l.Start == x.Start)) continue;
                        _calendar.Local.Add(new LocalEvent { Title = x.Title, Start = x.Start, End = x.End, AllDay = x.AllDay, Location = x.Location ?? "",
                                                              Notes = x.Notes ?? "", Color = "#0A84FF" });
                        n++;
                    }
                    _calendar.SaveLocal();
                    if (list.Count > 0) _calDay = list.Min(x => x.Start).Date;
                    RenderCalendar();
                    Alert("calendar", string.Format(L("{0} plans added"), n), System.IO.Path.GetFileName(f), 3);
                    return;
                }
                if (ext is ".txt" or ".md" or ".eml" or ".url" && new FileInfo(f).Length < 200_000)
                {
                    var t = File.ReadAllText(f);
                    if (ext == ".eml")
                    {
                        // an email: its subject is the title, the body is searched for the time
                        var subj = System.Text.RegularExpressions.Regex.Match(t, @"^Subject:\s*(.+)$", System.Text.RegularExpressions.RegexOptions.Multiline);
                        int body = t.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        t = (subj.Success ? subj.Groups[1].Value.Trim() : System.IO.Path.GetFileNameWithoutExtension(f)) + "\n" + (body > 0 ? t[(body + 4)..] : "");
                    }
                    PlanFromText(t);
                    return;
                }
                PlanFromText(System.IO.Path.GetFileNameWithoutExtension(f) + "\n" + f);
                return;
            }
            if (data.GetDataPresent(DataFormats.UnicodeText) && data.GetData(DataFormats.UnicodeText) is string s) PlanFromText(s);
        }
        catch (Exception ex) { DebugLog("calendar drop: " + ex.Message); }
    }

    private void PlanFromText(string text)
    {
        var ev = CalendarService.FromText(text, _calDay);
        if (ev == null) return;
        ev.Color = "#FF9F0A";
        _calDay = ev.Start.Date;
        TabCalendar.IsChecked = true;
        RenderCalendar();
        OpenEditor(ev, true);           // shown to check: Enter saves
    }

    private void CalPage_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void CalPage_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        PlanFromDrop(e.Data);
    }

    /// <summary>Dragging something over the Calendar tab button opens the calendar, so it can be dropped there.</summary>
    private void TabCalendar_DragEnter(object sender, DragEventArgs e)
    {
        if (TabCalendar.IsChecked != true) TabCalendar.IsChecked = true;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    /// <summary>A long or multi-line text pasted into the quick box becomes a plan with the details read out of it.</summary>
    private void CalQuick_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string t) return;
        if (!t.Contains('\n') && t.Length < 90) return;
        e.CancelCommand();
        PlanFromText(t);
    }

    // ---------- week / day: hours down the side, plans as blocks ----------

    private const double HourH = 44;
    private bool _scrolledTimeline;

    private void RenderTimeline()
    {
        var culture = Loc.Culture;
        bool week = CalViewMode == "week";
        int firstDow = (int)culture.DateTimeFormat.FirstDayOfWeek;
        var start = week ? _calDay.Date.AddDays(-(((int)_calDay.DayOfWeek - firstDow + 7) % 7)) : _calDay.Date;
        int n = week ? 7 : 1;
        var days = Enumerable.Range(0, n).Select(i => start.AddDays(i)).ToList();

        CalRange.Text = week
            ? (days[0].Month == days[^1].Month
                ? $"{days[0].Day}–{days[^1].Day} {culture.TextInfo.ToTitleCase(days[0].ToString("MMMM yyyy", culture))}"
                : $"{days[0].ToString("d MMM", culture)} – {days[^1].ToString("d MMM yyyy", culture)}")
            : culture.TextInfo.ToTitleCase(days[0].ToString("dddd, d MMMM yyyy", culture));

        Brush dim = (Brush)FindResource("FgDim"), line = (Brush)FindResource("Ink14"), fg = (Brush)FindResource("Fg");
        var red = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));

        void Columns(Grid g)
        {
            g.Children.Clear();
            g.ColumnDefinitions.Clear();
            for (int i = 0; i < n; i++) g.ColumnDefinitions.Add(new ColumnDefinition());
        }

        // day heads
        Columns(CalDayHeads);
        for (int i = 0; i < n; i++)
        {
            var d = days[i];
            bool today = d == DateTime.Today;
            var sp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Cursor = Cursors.Hand, Background = Brushes.Transparent };
            sp.Children.Add(new TextBlock { Text = culture.TextInfo.ToTitleCase(d.ToString("ddd", culture)), FontSize = 11, Foreground = today ? red : dim, VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(new Border
            {
                Margin = new Thickness(5, 0, 0, 0), CornerRadius = new CornerRadius(10), MinWidth = 20, Height = 20, Padding = new Thickness(4, 0, 4, 0),
                Background = today ? red : Brushes.Transparent,
                Child = new TextBlock { Text = d.Day.ToString(), FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = today ? Brushes.White : fg,
                                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            });
            var dd = d;
            sp.MouseLeftButtonUp += (_, _) => { if (week) { _calDay = dd; CalViewDay.IsChecked = true; } };
            Grid.SetColumn(sp, i);
            CalDayHeads.Children.Add(sp);
        }

        // all-day plans
        Columns(CalAllDay);
        bool anyAllDay = false;
        for (int i = 0; i < n; i++)
        {
            var stack = new StackPanel { Margin = new Thickness(2, 0, 2, 0) };
            foreach (var ev in _calendar.On(days[i]).Where(x => x.AllDay))
            {
                anyAllDay = true;
                stack.Children.Add(Block(ev, ev.Title, 18, compact: true));
            }
            Grid.SetColumn(stack, i);
            CalAllDay.Children.Add(stack);
        }
        CalAllDay.Visibility = anyAllDay ? Visibility.Visible : Visibility.Collapsed;

        // hour grid
        var g = CalTimeGrid;
        g.Children.Clear();
        g.ColumnDefinitions.Clear();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        for (int i = 0; i < n; i++) g.ColumnDefinitions.Add(new ColumnDefinition());
        g.Height = HourH * 24;
        string hf = Use12h ? "h tt" : "HH:mm";
        for (int h = 0; h < 24; h++)
        {
            var lineB = new Border { Height = 1, Background = line, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, h * HourH, 0, 0) };
            Grid.SetColumn(lineB, 1); Grid.SetColumnSpan(lineB, n);
            g.Children.Add(lineB);
            if (h > 0)
                g.Children.Add(new TextBlock { Text = DateTime.Today.AddHours(h).ToString(hf, culture), FontSize = 9.5, Foreground = dim,
                                               VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Right,
                                               Margin = new Thickness(0, h * HourH - 7, 6, 0) });
        }

        for (int i = 0; i < n; i++)
        {
            var day = days[i];
            var col = new Canvas { Background = Brushes.Transparent, ClipToBounds = false, Cursor = Cursors.Cross };
            if (i > 0) col.Children.Add(new Border { Width = 1, Height = HourH * 24, Background = line });
            // double-click an empty slot: a new plan at that time (rounded to 30 min)
            col.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount != 2 || e.OriginalSource != col) return;
                e.Handled = true;
                double mins = Math.Floor(e.GetPosition(col).Y / HourH * 2) * 30;
                var st = day.AddMinutes(Math.Clamp(mins, 0, 23 * 60 + 30));
                OpenEditor(new LocalEvent { Start = st, End = st.AddHours(1), Color = "#FF9F0A" }, true);
            };
            Grid.SetColumn(col, i + 1);
            g.Children.Add(col);

            // lay out overlapping plans side by side
            var evs = _calendar.On(day).Where(x => !x.AllDay).OrderBy(x => x.Start).ThenByDescending(x => x.End).ToList();
            var lanes = new List<DateTime>();
            var placed = new List<(CalEvent Ev, int Lane)>();
            foreach (var ev in evs)
            {
                var s0 = ev.Start < day ? day : ev.Start;
                int lane = lanes.FindIndex(endT => endT <= s0);
                if (lane < 0) { lanes.Add(ev.End); lane = lanes.Count - 1; } else lanes[lane] = ev.End;
                placed.Add((ev, lane));
            }
            int laneCount = Math.Max(1, lanes.Count);
            col.SizeChanged += (_, _) => Layout();
            void Layout()
            {
                foreach (var b in col.Children.OfType<FrameworkElement>().Where(x => x.Tag is CalEvent).ToList()) col.Children.Remove(b);
                double w = Math.Max(10, col.ActualWidth - 3);
                foreach (var (ev, lane) in placed)
                {
                    var s0 = ev.Start < day ? day : ev.Start;
                    var e0 = ev.End > day.AddDays(1) ? day.AddDays(1) : ev.End;
                    double top = (s0 - day).TotalMinutes / 60 * HourH;
                    double hgt = Math.Max(18, (e0 - s0).TotalMinutes / 60 * HourH - 2);
                    string time = s0.ToString(Use12h ? "h:mm tt" : "HH:mm", culture);
                    var block = Block(ev, ev.Title, hgt, compact: hgt < 34, time: time, drag: ev.Editable);
                    block.Width = w / laneCount - 2;
                    Canvas.SetLeft(block, 2 + lane * (w / laneCount));
                    Canvas.SetTop(block, top + 1);
                    col.Children.Add(block);
                    if (ev.Editable) Draggable((Border)block, ev, col, n);
                }
            }
            Layout();

            if (day == DateTime.Today)
            {
                double y = DateTime.Now.TimeOfDay.TotalHours * HourH;
                var nowLine = new Grid { Height = 9, Margin = new Thickness(-4, y - 4.5, 0, 0), VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
                nowLine.Children.Add(new Border { Height = 2, Background = red, VerticalAlignment = VerticalAlignment.Center });
                nowLine.Children.Add(new Ellipse { Width = 9, Height = 9, Fill = red, HorizontalAlignment = HorizontalAlignment.Left });
                Grid.SetColumn(nowLine, i + 1);
                g.Children.Add(nowLine);
            }
        }

        if (!_scrolledTimeline)
        {
            _scrolledTimeline = true;
            double target = (days.Contains(DateTime.Today) ? Math.Max(0, DateTime.Now.Hour - 2) : 8) * HourH;
            Dispatcher.InvokeAsync(() => CalTimeScroll.ScrollToVerticalOffset(target), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    /// <summary>
    /// A plan in the week / day view can be moved by dragging it (15-minute steps, to another day in the week view)
    /// and made longer or shorter by its bottom edge. A click without moving opens it.
    /// </summary>
    private void Draggable(Border block, CalEvent ev, Canvas col, int days)
    {
        const double Step = HourH / 4;        // 15 minutes
        bool down = false, moved = false, resize = false;
        Point from = default;
        double top0 = 0, h0 = 0;
        int dayShift = 0;
        var shift = new TranslateTransform();
        block.RenderTransform = shift;
        block.MouseMove += (_, e) =>
        {
            if (!down)
            {
                block.Cursor = e.GetPosition(block).Y > block.ActualHeight - 6 ? Cursors.SizeNS : Cursors.Hand;
                return;
            }
            var p = e.GetPosition(CalTimeGrid);
            double dy = p.Y - from.Y, dx = p.X - from.X;
            if (!moved && Math.Abs(dy) < 4 && Math.Abs(dx) < 4) return;
            moved = true;
            if (resize) block.Height = Math.Max(Step - 2, Math.Round((h0 + 2 + dy) / Step) * Step - 2);
            else
            {
                double top = Math.Clamp(top0 + Math.Round(dy / Step) * Step, 0, HourH * 24 - Step);
                Canvas.SetTop(block, top);
                double cw = Math.Max(1, col.ActualWidth);
                dayShift = days > 1 ? (int)Math.Round(dx / cw) : 0;
                shift.X = dayShift * cw;
                block.ToolTip = null;
                block.Child.SetValue(ToolTipService.ToolTipProperty, null);
            }
        };
        block.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            down = true; moved = false; dayShift = 0;
            resize = e.GetPosition(block).Y > block.ActualHeight - 6;
            from = e.GetPosition(CalTimeGrid);
            top0 = Canvas.GetTop(block); h0 = block.ActualHeight;
            Panel.SetZIndex(col, 50); Panel.SetZIndex(block, 50);
            block.CaptureMouse();
        };
        block.LostMouseCapture += (_, _) => down = false;
        block.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (!down) return;
            down = false;
            block.ReleaseMouseCapture();
            Panel.SetZIndex(col, 0);
            if (_calendar.FindLocal(ev.LocalId) is not { } le) return;
            if (!moved) { OpenEditor(le, false, ev.Start); return; }
            if (resize)
            {
                var mins = Math.Max(15, Math.Round((block.Height + 2) / HourH * 4) * 15);
                le.End = le.Start.AddMinutes(mins);       // same start, new length
            }
            else
            {
                var delta = TimeSpan.FromMinutes(Math.Round((Canvas.GetTop(block) - top0) / Step) * 15) + TimeSpan.FromDays(dayShift);
                le.Start += delta; le.End += delta;     // a repeating plan moves as a whole
                if (delta.Days != 0 && le.Skip.Count > 0)  // …and its skipped days move with it
                    le.Skip = le.Skip.Select(d => d.AddDays(Math.Round(delta.TotalDays))).ToList();
            }
            _calendar.SaveLocal();
            _calDay = days > 1 ? _calDay : le.Start.Date;
            RenderCalendar();
        };
    }

    /// <summary>A plan as a coloured block: tinted fill, a bar on the left, title and time.</summary>
    private FrameworkElement Block(CalEvent ev, string title, double height, bool compact, string time = null, bool drag = false)
    {
        var c = ev.Color;
        var b = new Border
        {
            Tag = ev, Height = height, Margin = new Thickness(0, 0, 0, 2), CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.FromArgb(0x4D, c.R, c.G, c.B)),
            BorderBrush = new SolidColorBrush(c), BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(5, compact ? 1 : 3, 4, 1), ClipToBounds = true,
            Cursor = ev.Editable ? Cursors.Hand : Cursors.Arrow,
            ToolTip = $"{ev.Title}\n{TimeRange(ev)}" + (string.IsNullOrEmpty(ev.Location) ? "" : "\n" + ev.Location) + (ev.Editable ? "" : "\n" + ev.Calendar)
        };
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = compact && time != null ? $"{time}  {title}" : title, FontSize = 11, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (!compact && time != null)
            sp.Children.Add(new TextBlock { Text = TimeRange(ev), FontSize = 10, Foreground = (Brush)FindResource("FgDim"), TextTrimming = TextTrimming.CharacterEllipsis });
        b.Child = sp;
        if (!drag)
            b.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                if (ev.Editable && _calendar.FindLocal(ev.LocalId) is { } le) OpenEditor(le, false, ev.Start);
                else if (ev.Link != null && e.ClickCount == 2) OpenUrl(ev.Link);
            };
        return b;
    }

    // ---------- making plans ----------

    private LocalEvent NewPlan(DateTime day)
    {
        var start = day.Date == DateTime.Today
            ? DateTime.Today.AddHours(Math.Min(22, DateTime.Now.Hour + 1))
            : day.Date.AddHours(9);
        return new LocalEvent { Start = start, End = start.AddHours(1), Color = "#FF9F0A" };
    }

    private void CalNew_Click(object sender, RoutedEventArgs e)
    {
        if (CalQuick.Text.Trim().Length > 0) { CalQuickAdd(openEditor: true); return; }
        OpenEditor(NewPlan(_calDay), true);
    }

    private void CalQuick_KeyDown(object sender, KeyEventArgs e)
    {
        CalQuickHint.Visibility = Visibility.Collapsed;
        if (e.Key == Key.Enter) { CalQuickAdd(openEditor: Keyboard.Modifiers == ModifierKeys.Shift); e.Handled = true; }
        if (e.Key == Key.Escape) { CalQuick.Text = ""; CalQuickHint.Visibility = Visibility.Visible; }
    }

    private void CalQuickAdd(bool openEditor)
    {
        var text = CalQuick.Text.Trim();
        if (text.Length == 0) return;
        var ev = CalendarService.ParseQuick(text, _calDay);
        CalQuick.Text = "";
        CalQuickHint.Visibility = Visibility.Visible;
        if (openEditor) { OpenEditor(ev, true); return; }
        _calendar.Local.Add(ev);
        _calendar.SaveLocal();
        _calDay = ev.Start.Date;
        RenderCalendar();
        Alert("calendar", ev.Title, ev.Start.ToString(ev.AllDay ? "ddd d MMM" : (Use12h ? "ddd d MMM, h:mm tt" : "ddd d MMM, HH:mm"), Loc.Culture), 3);
    }

    private static readonly string[] PlanColors = { "#FF9F0A", "#FF453A", "#FF375F", "#BF5AF2", "#0A84FF", "#64D2FF", "#30D158", "#8E8E93" };

    /// <summary>The plan editor over the agenda: title, day, time, repeat, reminder, colour, place and notes.</summary>
    private void OpenEditor(LocalEvent ev, bool isNew, DateTime? occurrence = null)
    {
        var body = CalEditorBody;
        body.Children.Clear();
        CalEditor.Visibility = Visibility.Visible;

        // a working copy; the plan changes only on Save
        var e = new LocalEvent
        {
            Id = ev.Id, Title = ev.Title, Start = ev.Start, End = ev.End, AllDay = ev.AllDay, Color = ev.Color, Repeat = ev.Repeat ?? "",
            RepeatUntil = ev.RepeatUntil, Skip = ev.Skip.ToList(), Reminder = ev.Reminder, Location = ev.Location, Notes = ev.Notes
        };
        var tbStyle = (Style)FindResource("IsleTextBox");
        Brush field = (Brush)FindResource("Ink14");
        TextBox Box(string text, string hint, double h = double.NaN) => new TextBox
        {
            Style = tbStyle, Background = field, Text = text ?? "", FontSize = 12.5, Height = h, ToolTip = L(hint),
            AcceptsReturn = !double.IsNaN(h), TextWrapping = double.IsNaN(h) ? TextWrapping.NoWrap : TextWrapping.Wrap,
            VerticalContentAlignment = double.IsNaN(h) ? VerticalAlignment.Center : VerticalAlignment.Top
        };
        // ---- compact, like the players panel: small rows, choices in little menus, Enter saves ----
        Action save = null;
        void EnterSaves(TextBox t, bool multiline = false) => t.PreviewKeyDown += (_, k) =>
        {
            if (k.Key == Key.Enter && !(multiline && Keyboard.Modifiers == ModifierKeys.Shift)) { k.Handled = true; save(); }
            else if (k.Key == Key.Escape) { k.Handled = true; CalEditor.Visibility = Visibility.Collapsed; }
        };
        FrameworkElement Hinted(TextBox t, string hint)
        {
            var g = new Grid();
            var h = new TextBlock { Text = L(hint), FontSize = t.FontSize - 0.5, Foreground = (Brush)FindResource("Ink80"), Margin = new Thickness(9, 0, 0, 0),
                                    VerticalAlignment = t.AcceptsReturn ? VerticalAlignment.Top : VerticalAlignment.Center, IsHitTestVisible = false,
                                    Visibility = t.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed };
            if (t.AcceptsReturn) h.Margin = new Thickness(9, 5, 0, 0);
            t.TextChanged += (_, _) => h.Visibility = t.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            g.Children.Add(t); g.Children.Add(h);
            return g;
        }
        // a small chip that opens a menu of choices
        FrameworkElement Chip(string glyph, (string Label, string Value)[] opts, Func<string> get, Action<string> set)
        {
            var text = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 3, 0) };
            void Show() => text.Text = L(opts.FirstOrDefault(o => o.Value == get()).Label ?? opts[0].Label);
            Show();
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(text);
            sp.Children.Add(new TextBlock { Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 7.5, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.6 });
            var bt = new Button { Style = (Style)FindResource("IsleButton"), Background = field, Padding = new Thickness(8, 4, 7, 4), Margin = new Thickness(0, 0, 5, 0), Content = sp };
            bt.Click += (_, _) =>
            {
                var menu = new ContextMenu { PlacementTarget = bt, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
                foreach (var (l, v) in opts)
                {
                    var vv = v;
                    var mi = new MenuItem { Header = L(l), IsCheckable = true, IsChecked = get() == v };
                    mi.Click += (_, _) => { set(vv); Show(); };
                    menu.Items.Add(mi);
                }
                menu.IsOpen = true;
            };
            return bt;
        }
        var small = new Thickness(0, 6, 0, 0);

        // 1. title  ·  ✕
        var head = new DockPanel();
        var close = new Button { Style = (Style)FindResource("GlyphButton"), Content = "", FontSize = 8.5, Padding = new Thickness(7, 5, 7, 5), Margin = new Thickness(6, 0, 0, 0) };
        close.Click += (_, _) => CalEditor.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        var title = Box(e.Title, "Title");
        title.FontSize = 13; title.FontWeight = FontWeights.SemiBold;
        EnterSaves(title);
        head.Children.Add(Hinted(title, isNew ? "New plan" : "Title"));
        body.Children.Add(head);

        // 2. ‹ Mon, 2 Dec ›   18:00 – 19:30   all day
        var whenRow = new DockPanel { Margin = small };
        var allDay = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = e.AllDay, VerticalAlignment = VerticalAlignment.Center, ToolTip = L("All day"),
                                    LayoutTransform = new ScaleTransform(0.8, 0.8) };
        var allDayLabel = new TextBlock { Text = L("All day"), FontSize = 11, Margin = new Thickness(6, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("FgDim") };
        DockPanel.SetDock(allDay, Dock.Right); DockPanel.SetDock(allDayLabel, Dock.Right);
        whenRow.Children.Add(allDay); whenRow.Children.Add(allDayLabel);
        var dayText = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 2, 0), MinWidth = 68, TextAlignment = TextAlignment.Center };
        void ShowDay() => dayText.Text = Loc.Culture.TextInfo.ToTitleCase(e.Start.ToString("ddd d MMM", Loc.Culture));
        Button Arrow(string g, int days)
        {
            var bt = new Button { Style = (Style)FindResource("GlyphButton"), Content = g, FontSize = 8, Padding = new Thickness(5, 4, 5, 4) };
            bt.Click += (_, _) => { e.Start = e.Start.AddDays(days); e.End = e.End.AddDays(days); ShowDay(); };
            return bt;
        }
        var dayPick = new StackPanel { Orientation = Orientation.Horizontal };
        dayPick.Children.Add(Arrow("", -1)); dayPick.Children.Add(dayText); dayPick.Children.Add(Arrow("", 1));
        whenRow.Children.Add(dayPick);
        string fmt = "HH:mm";
        var from = Box(e.Start.ToString(fmt), "Start, e.g. 18:00"); from.Width = 54; from.Padding = new Thickness(2, 3, 2, 3); from.FontSize = 12; from.HorizontalContentAlignment = HorizontalAlignment.Center;
        var to = Box(e.End.ToString(fmt), "End, e.g. 19:30"); to.Width = 54; to.Padding = new Thickness(2, 3, 2, 3); to.FontSize = 12; to.HorizontalContentAlignment = HorizontalAlignment.Center;
        EnterSaves(from); EnterSaves(to);
        var timeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0) };
        timeRow.Children.Add(from);
        timeRow.Children.Add(new TextBlock { Text = "–", Margin = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center });
        timeRow.Children.Add(to);
        var durHint = new TextBlock { FontSize = 10.5, Foreground = (Brush)FindResource("FgDim"), Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, MinWidth = 30 };
        timeRow.Children.Add(durHint);
        whenRow.Children.Add(timeRow);
        body.Children.Add(whenRow);
        ShowDay();
        void SyncAllDay() => timeRow.Visibility = allDay.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        allDay.Click += (_, _) => SyncAllDay();
        SyncAllDay();
        static bool ParseTime(string t, out TimeSpan ts)
        {
            ts = default;
            t = t.Trim().Replace('.', ':').Replace('h', ':');
            if (t.EndsWith(':')) t += "00";
            if (!t.Contains(':') && int.TryParse(t, out var hh) && hh is >= 0 and < 24) { ts = new TimeSpan(hh, 0, 0); return true; }
            if (!t.Contains(':') && t.Length is 3 or 4 && int.TryParse(t, out var hm) && hm / 100 < 24 && hm % 100 < 60) { ts = new TimeSpan(hm / 100, hm % 100, 0); return true; }   // 1830
            return TimeSpan.TryParse(t, out ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1);
        }
        void Dur()
        {
            if (ParseTime(from.Text, out var a) && ParseTime(to.Text, out var b))
            {
                var d = b > a ? b - a : b + TimeSpan.FromDays(1) - a;
                durHint.Text = d.TotalMinutes < 60 ? $"{d.TotalMinutes:0} {L("min")}" : $"{d.TotalHours:0.#} h";
            }
            else durHint.Text = "";
        }
        from.TextChanged += (_, _) => Dur(); to.TextChanged += (_, _) => Dur(); Dur();

        // 3. [⟳ Never ▾] [🔔 Default ▾]  ● ● ● ● ● ● ● ●
        var opts = new DockPanel { Margin = small };
        var chips = new StackPanel { Orientation = Orientation.Horizontal };
        chips.Children.Add(Chip("", new[] { ("Never", ""), ("Daily", "daily"), ("Weekdays", "weekdays"), ("Weekly", "weekly"), ("Monthly", "monthly"), ("Yearly", "yearly") },
                                () => e.Repeat ?? "", v => e.Repeat = v));
        string Rem() => e.Reminder == null ? "def" : e.Reminder.Value.ToString();
        chips.Children.Add(Chip("", new[] { ("Default", "def"), ("None", "-1"), ("At start", "0"), ("10 min", "10"), ("30 min", "30"), ("1 h", "60"), ("1 day", "1440") },
                                Rem, v => e.Reminder = v == "def" ? null : int.Parse(v)));
        DockPanel.SetDock(chips, Dock.Left);
        opts.Children.Add(chips);
        var colors = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        void PaintColors()
        {
            colors.Children.Clear();
            foreach (var c in PlanColors)
            {
                var col = (Color)ColorConverter.ConvertFromString(c);
                bool on = string.Equals(e.Color, c, StringComparison.OrdinalIgnoreCase);
                var dot = new Border { Width = 13, Height = 13, CornerRadius = new CornerRadius(6.5), Margin = new Thickness(4, 0, 0, 0), Cursor = Cursors.Hand,
                                       Background = new SolidColorBrush(col),
                                       BorderBrush = (Brush)FindResource("Ink"), BorderThickness = new Thickness(on ? 2 : 0) };
                var cc = c;
                dot.MouseLeftButtonUp += (_, _) => { e.Color = cc; PaintColors(); };
                colors.Children.Add(dot);
            }
        }
        PaintColors();
        opts.Children.Add(colors);
        body.Children.Add(opts);

        // 4. place, notes (one line each; notes grow while typing)
        var loc = Box(e.Location, "Address, or a Meet / Zoom / Teams link");
        loc.FontSize = 12;
        EnterSaves(loc);
        var locBox = Hinted(loc, "Place or link");
        locBox.Margin = small;
        body.Children.Add(locBox);
        var notes = Box(e.Notes, "Notes", double.NaN);
        notes.FontSize = 12; notes.AcceptsReturn = true; notes.TextWrapping = TextWrapping.Wrap; notes.MaxHeight = 70; notes.MinHeight = 26;
        notes.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        EnterSaves(notes, multiline: true);
        var notesBox = Hinted(notes, "Notes (Shift+Enter for a new line)");
        notesBox.Margin = small;
        body.Children.Add(notesBox);

        // 5. Save · Delete     (Enter saves, Esc closes)
        var buttons = new DockPanel { Margin = new Thickness(0, 8, 0, 0), LastChildFill = false };
        Button Btn(string text, bool primary, Action act, Brush bg = null)
        {
            var bt = new Button { Style = (Style)FindResource("IsleButton"), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 5, 0),
                                  Background = bg ?? (Brush)FindResource(primary ? "Ink" : "Ink1A"),
                                  Content = new TextBlock { Text = L(text), FontSize = 11.5, FontWeight = FontWeights.SemiBold,
                                                            Foreground = bg != null ? Brushes.White : (Brush)FindResource(primary ? "InkInv" : "Ink") } };
            bt.Click += (_, _) => act();
            return bt;
        }
        save = () =>
        {
            e.Title = title.Text.Trim().Length > 0 ? title.Text.Trim() : L("Plan");
            e.AllDay = allDay.IsChecked == true;
            if (e.AllDay) { e.Start = e.Start.Date; e.End = e.Start.AddDays(1); }
            else
            {
                if (!ParseTime(from.Text, out var a)) { from.Focus(); from.SelectAll(); return; }
                if (!ParseTime(to.Text, out var b)) b = a + TimeSpan.FromHours(1);
                e.Start = e.Start.Date + a;
                e.End = e.Start.Date + b;
                if (e.End <= e.Start) e.End = e.End.AddDays(1);       // past midnight
            }
            e.Location = loc.Text.Trim();
            e.Notes = notes.Text.Trim();
            var existing = _calendar.FindLocal(e.Id);
            if (existing != null) _calendar.Local[_calendar.Local.IndexOf(existing)] = e;
            else _calendar.Local.Add(e);
            _calendar.SaveLocal();
            CalEditor.Visibility = Visibility.Collapsed;
            _calDay = e.Start.Date;
            RenderCalendar();
        };
        buttons.Children.Add(Btn("Save", true, () => save()));
        if (!isNew)
        {
            var red = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));
            if (!string.IsNullOrEmpty(ev.Repeat) && occurrence != null)
                buttons.Children.Add(Btn("Delete this day", false, () =>
                {
                    ev.Skip.Add(occurrence.Value.Date);
                    _calendar.SaveLocal();
                    CalEditor.Visibility = Visibility.Collapsed;
                    RenderCalendar();
                }));
            buttons.Children.Add(Btn(string.IsNullOrEmpty(ev.Repeat) ? "Delete" : "Delete all", false, () =>
            {
                _calendar.Local.RemoveAll(x => x.Id == ev.Id);
                _calendar.SaveLocal();
                CalEditor.Visibility = Visibility.Collapsed;
                RenderCalendar();
            }, red));
        }
        var keys = new TextBlock { Text = L("Enter saves · Esc closes"), FontSize = 10, Foreground = (Brush)FindResource("Ink80"), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(keys, Dock.Right);
        buttons.Children.Add(keys);
        body.Children.Add(buttons);

        Dispatcher.InvokeAsync(() => { Activate(); title.Focus(); title.SelectAll(); }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private FrameworkElement EventRow(CalEvent ev)
    {
        bool now = !ev.AllDay && ev.Start <= DateTime.Now && ev.End > DateTime.Now;
        bool past = ev.End <= DateTime.Now && !ev.AllDay;
        var g = new Grid { Margin = new Thickness(0, 0, 0, 5), Opacity = past ? 0.5 : 1, Background = Brushes.Transparent,
                           Cursor = ev.Editable ? Cursors.Hand : Cursors.Arrow, ToolTip = ev.Editable ? null : ev.Calendar };
        if (ev.Editable)
            g.MouseLeftButtonUp += (_, _) => { if (_calendar.FindLocal(ev.LocalId) is { } le) OpenEditor(le, false, ev.Start); };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var bg = new Border { CornerRadius = new CornerRadius(10), Background = now ? new SolidColorBrush(Color.FromArgb(0x33, ev.Color.R, ev.Color.G, ev.Color.B)) : (Brush)FindResource("Card"), Padding = new Thickness(0) };
        Grid.SetColumnSpan(bg, 3);
        g.Children.Add(bg);
        g.Children.Add(new Border { Width = 3.5, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(ev.Color), Margin = new Thickness(8, 8, 0, 8) });
        var text = new StackPanel { Margin = new Thickness(10, 7, 8, 7) };
        text.Children.Add(new TextBlock { Text = ev.Title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var sub = TimeRange(ev) + (string.IsNullOrEmpty(ev.Location) || ev.Location.StartsWith("http") ? "" : " · " + ev.Location);
        text.Children.Add(new TextBlock { Text = sub, FontSize = 11, Foreground = (Brush)FindResource("FgDim"), TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(text, 1);
        g.Children.Add(text);
        if (ev.Link != null && !past)
        {
            var b = new Button { Style = (Style)FindResource("IsleButton"), Background = (Brush)FindResource(now ? "Ink" : "Ink1A"), Padding = new Thickness(12, 4, 12, 4),
                                 Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
                                 Content = new TextBlock { Text = L("Join"), FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource(now ? "InkInv" : "Ink") } };
            var link = ev.Link;
            b.Click += (_, _) => OpenUrl(link);
            Grid.SetColumn(b, 2);
            g.Children.Add(b);
        }
        return g;
    }

    // =====================================================================
    //  Device batteries
    // =====================================================================

    private string _lastLogiLog;

    private string _devSig;

    private async Task ScanDevicesAsync()
    {
        if (!_settings.DeviceBatteries || _scanning) return;
        _scanning = true;
        try
        {
            var list = await _batteries.ScanAsync();
            var logi = LogitechBattery.LastScan + $" · shown {list.Count} " + LogitechBattery.LastError;
            if (logi != _lastLogiLog) { _lastLogiLog = logi; DebugLog(logi); }
            var keys = list.Select(d => d.Key).ToHashSet();
            if (_knownDevices != null)
                foreach (var d in list.Where(d => !_knownDevices.Contains(d.Key) && d.Kind == "gamepad"))
                    ShowCard(new AlertData { Kind = "device", Title = d.Name, Sub = L("Connected") + (d.Percent is { } p ? $" · {p}%" : "") }, 4);
            foreach (var d in list)
            {
                // low twice in a row before warning: one odd reading must not raise an alarm
                bool low = d.Percent is <= 15 && !d.Charging;
                _lowSeen[d.Key] = low ? _lowSeen.GetValueOrDefault(d.Key) + 1 : 0;
                if (low && _lowSeen[d.Key] >= 2 && _lowWarned.Add(d.Key))
                    ShowCard(new AlertData { Kind = "warn", Title = d.Name, Sub = string.Format(L("Battery low · {0}%"), d.Percent) }, 8);
                if (d.Percent is > 30 || d.Charging) _lowWarned.Remove(d.Key);
            }
            _knownDevices = keys;
            // same devices, same numbers: leave the list (and the panel size) alone instead of rebuilding it
            var sig = string.Join("|", list.Select(d => $"{d.Key}:{d.Percent}:{d.Charging}:{d.Name}"));
            if (sig == _devSig) return;
            bool countChanged = (DevicesList.ItemsSource as System.Collections.ICollection)?.Count != list.Count;
            _devSig = sig;
            DevicesList.ItemsSource = list;
            DevicesRow.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (countChanged && _expanded && TabControl.IsChecked == true) AnimateSize(ExpandedW, TabHeight(), 250);
            UpdateCompact();
        }
        catch (Exception ex) { App.Log(ex); }
        finally { _scanning = false; }
    }

    /// <summary>The controller shown in the idle pill, if any.</summary>
    private DeviceBattery PillController()
    {
        if (!_settings.DeviceBatteries) return null;
        var devs = _batteries.Devices;
        return _settings.BatteryInPill switch
        {
            "off" => null,
            "any" => devs.Where(d => d.Percent != null).OrderBy(d => d.Percent).FirstOrDefault(),     // whichever runs out first
            var kind => devs.FirstOrDefault(d => d.Kind == kind)
        };
    }

    // =====================================================================
    //  Focus (Pomodoro)
    // =====================================================================

    private string _focusPhase;          // null | "focus" | "break"
    private DateTime _focusEnd;
    private TimeSpan _focusTotal;
    private int _focusRounds;

    private bool Focusing => _focusPhase == "focus";

    public void StartFocus()
    {
        _focusPhase = "focus";
        _focusTotal = TimeSpan.FromMinutes(Math.Clamp(_settings.FocusMinutes, 1, 180));
        _focusEnd = DateTime.Now + _focusTotal;
        RefreshFocusTile();
        Alert("focus", L("Focus"), string.Format(L("{0} min — small cards are muted"), (int)_focusTotal.TotalMinutes), 3);
    }

    private void StartBreak()
    {
        _focusPhase = "break";
        _focusTotal = TimeSpan.FromMinutes(Math.Clamp(_settings.BreakMinutes, 1, 60));
        _focusEnd = DateTime.Now + _focusTotal;
        RefreshFocusTile();
        UpdateCompact();
    }

    public void StopFocus()
    {
        _focusPhase = null;
        RefreshFocusTile();
        UpdateCompact();
    }

    private void FocusTick()
    {
        if (_focusPhase == null) return;
        if (DateTime.Now < _focusEnd) { if (TabControl.IsChecked == true && _expanded) RefreshFocusTile(); return; }
        System.Media.SystemSounds.Asterisk.Play();
        if (_focusPhase == "focus")
        {
            _focusRounds++;
            _focusPhase = "done";
            var card = new AlertData { Kind = "focus", Title = L("Focus done"), Sub = string.Format(L("Round {0} · time for a {1} min break"), _focusRounds, _settings.BreakMinutes), Sticky = true };
            card.Actions.Add((L("Break"), null, true, () => { DismissCard(card); StartBreak(); }));
            card.Actions.Add((null, "", false, () => { DismissCard(card); StopFocus(); }));
            ShowCard(card);
        }
        else if (_focusPhase == "break")
        {
            _focusPhase = "done";
            var card = new AlertData { Kind = "focus", Title = L("Break is over"), Sub = L("Ready for the next round?"), Sticky = true };
            card.Actions.Add((L("Focus"), null, true, () => { DismissCard(card); StartFocus(); }));
            card.Actions.Add((null, "", false, () => { DismissCard(card); StopFocus(); }));
            ShowCard(card);
        }
        RefreshFocusTile();
    }

    /// <summary>While focusing, only things that need you get through.</summary>
    private bool MutedByFocus(string kind) =>
        Focusing && _settings.FocusSilence && kind is not ("remind" or "timer" or "calendar" or "focus" or "warn" or "error" or "update" or "rec" or "call");

    private void FocusTile_Click(object sender, RoutedEventArgs e)
    {
        if (_focusPhase is "focus" or "break") StopFocus(); else StartFocus();
    }

    private void RefreshFocusTile()
    {
        if (FocusTile == null) return;
        bool on = _focusPhase is "focus" or "break";
        FocusIconBg.Background = on ? new SolidColorBrush(_focusPhase == "break" ? Color.FromRgb(0x30, 0xD1, 0x58) : Color.FromRgb(0xFF, 0x6B, 0x5B))
                                    : (Brush)FindResource("CardHover");
        FocusTitle.Text = _focusPhase == "break" ? L("Break") : L("Focus");
        FocusState.Text = on ? FocusLeft() + " " + L("left") : $"{_settings.FocusMinutes} {L("min")}";
    }

    private string FocusLeft()
    {
        var left = _focusEnd - DateTime.Now;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        return left.TotalHours >= 1 ? left.ToString(@"h\:mm\:ss") : left.ToString(@"m\:ss");
    }

    private double FocusFraction => _focusTotal.TotalSeconds <= 0 ? 0 : Math.Clamp(1 - (_focusEnd - DateTime.Now).TotalSeconds / _focusTotal.TotalSeconds, 0, 1);

    // =====================================================================
    //  Album colours: the pill glows in the cover's colour while music plays
    // =====================================================================

    private bool _tinted;
    private Color _tintColor;

    private void ApplyAlbumTint()
    {
        bool on = _settings.AlbumColors && _settings.MediaPlayer && _media.HasMedia && _media.IsPlaying && _artBrush != null;
        if (on == _tinted && (!on || _tintColor == _accent)) return;
        _tinted = on;
        _tintColor = _accent;
        if (NotchShape.Effect is not DropShadowEffect fx || fx.IsFrozen) NotchShape.Effect = fx = new DropShadowEffect { Direction = 270 };
        var dur = TimeSpan.FromMilliseconds(600);
        fx.BeginAnimation(DropShadowEffect.ColorProperty, new ColorAnimation(on ? _accent : Colors.Black, dur));
        fx.BeginAnimation(DropShadowEffect.OpacityProperty, new DoubleAnimation(on ? 0.85 : 0.45, dur));
        fx.BeginAnimation(DropShadowEffect.BlurRadiusProperty, new DoubleAnimation(on ? 22 : 16, dur));
        fx.BeginAnimation(DropShadowEffect.ShadowDepthProperty, new DoubleAnimation(on ? 2 : 3, dur));

        // a faint wash of the cover colour along the bottom of the pill
        var baseFill = (Brush)Resources["IslandFill"];
        if (on && baseFill is SolidColorBrush sb)
        {
            var c = sb.Color;
            Color Mix(double k) => Color.FromArgb(c.A, (byte)(c.R + (_accent.R - c.R) * k), (byte)(c.G + (_accent.G - c.G) * k), (byte)(c.B + (_accent.B - c.B) * k));
            var lg = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1), MappingMode = BrushMappingMode.RelativeToBoundingBox };
            lg.GradientStops.Add(new GradientStop(c, 0));
            lg.GradientStops.Add(new GradientStop(c, 0.55));
            lg.GradientStops.Add(new GradientStop(Mix(0.22), 1));
            lg.Freeze();
            NotchShape.Fill = lg;
        }
        else NotchShape.Fill = baseFill;
    }

    // =====================================================================
    //  Panel look: width, roundness, card contrast, tab labels, header
    // =====================================================================

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Border, object> _origRadius = new();
    private readonly Dictionary<TextBlock, System.Windows.Data.BindingBase> _tabLabelBindings = new();

    private void ApplyPanelLook()
    {
        if (Expanded == null || _settings == null) return;
        Expanded.Width = ExpandedW - 48;

        // card roundness: scale every rounded block of the panel from its built-in radius
        double k = Math.Clamp(_settings.CardRoundness, 0.2, 1.6);
        foreach (var b in LogicalBorders(Expanded))
        {
            var orig = (CornerRadius)_origRadius.GetValue(b, x => x.CornerRadius);
            b.CornerRadius = new CornerRadius(orig.TopLeft * k, orig.TopRight * k, orig.BottomRight * k, orig.BottomLeft * k);
        }

        // tab labels: only the open tab (like Island), on every tab, or icons only
        foreach (var rb in new[] { TabHome, TabClip, TabShelf, TabText, TabNotes, TabWeather, TabCalendar, TabControl })
        {
            if (rb.Content is not StackPanel sp || sp.Children.Count < 2 || sp.Children[1] is not TextBlock label) continue;
            if (!_tabLabelBindings.ContainsKey(label))
                _tabLabelBindings[label] = System.Windows.Data.BindingOperations.GetBindingBase(label, VisibilityProperty);
            switch (_settings.TabLabels)
            {
                case "All": System.Windows.Data.BindingOperations.ClearBinding(label, VisibilityProperty); label.Visibility = Visibility.Visible; break;
                case "None": System.Windows.Data.BindingOperations.ClearBinding(label, VisibilityProperty); label.Visibility = Visibility.Collapsed; break;
                default:
                    if (_tabLabelBindings[label] is { } bind) label.SetBinding(VisibilityProperty, bind);
                    break;
            }
        }

        HeaderClock.Visibility = _settings.HeaderClock ? Visibility.Visible : Visibility.Collapsed;
        MicToggle.Visibility = _settings.HeaderMic ? Visibility.Visible : Visibility.Collapsed;
        CamToggle.Visibility = _settings.HeaderCam ? Visibility.Visible : Visibility.Collapsed;
        CamToggle.Margin = new Thickness(_settings.HeaderMic ? 2 : 0, 0, 0, 0);
        PrivacyBox.Visibility = _settings.HeaderMic || _settings.HeaderCam ? Visibility.Visible : Visibility.Collapsed;
        ApplyHomeLayout();
        if (_expanded) { AnimateSize(ExpandedW, TabHeight(), 250); UpdateNotchGeometry(); }
    }

    /// <summary>Which tiles Home shows, the volume row, and who takes the space when something is off.</summary>
    private void ApplyHomeLayout()
    {
        var on = _settings.HomeTiles ?? new List<string>();
        int n = 0;
        foreach (var b in ToolsGrid.Children.OfType<Button>())
        {
            bool show = b.Tag is string t && on.Contains(t);
            b.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show) n++;
        }
        ToolsGrid.Rows = Math.Max(1, (int)Math.Ceiling(n / 2.0));
        ToolsGrid.Columns = n == 1 ? 1 : 2;
        ToolsGrid.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        VolumeRow.Visibility = _settings.HomeVolume ? Visibility.Visible : Visibility.Collapsed;
        // the player takes the whole width when there are no tiles, and the tiles take it when there is no player
        Grid.SetColumnSpan(PlayerColumn, n == 0 ? 2 : 1);
        Grid.SetColumn(ToolsGrid, PlayerColumn.Visibility == Visibility.Visible ? 1 : 0);
        Grid.SetColumnSpan(ToolsGrid, PlayerColumn.Visibility == Visibility.Visible ? 1 : 2);
        ToolsGrid.Columns = PlayerColumn.Visibility == Visibility.Visible ? (n == 1 ? 1 : 2) : 4;
        ToolsGrid.Rows = Math.Max(1, (int)Math.Ceiling(n / (double)ToolsGrid.Columns));
    }

    private static IEnumerable<Border> LogicalBorders(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is Border b && b.CornerRadius.TopLeft > 0) yield return b;
            foreach (var x in LogicalBorders(child)) yield return x;
        }
    }

    // =====================================================================
    //  Updates
    // =====================================================================

    public async Task CheckUpdatesAsync(bool manual)
    {
        if (!manual && !_settings.AutoUpdate) return;
        bool newer = await _updates.CheckAsync(_settings.UpdateRepo);
        if (!newer)
        {
            if (manual) Alert(_updates.Error == null ? "ok" : "info", _updates.Error == null ? L("Isle is up to date") : L("Can't check for updates"),
                              _updates.Error == null ? $"{L("Version")} {_updates.Current.ToString(3)}" : L(_updates.Error), 4);
            return;
        }
        var v = _updates.Latest.ToString(3);
        if (!manual && _settings.SkippedVersion == v) return;
        var card = new AlertData { Kind = "update", Title = string.Format(L("Isle {0} is out"), v), Sub = L("Update now? Isle restarts in a few seconds."), Sticky = true };
        card.Actions.Add((L("Update"), null, true, async () =>
        {
            DismissCard(card);
            Alert("download", L("Updating Isle…"), v, 60);
            if (await _updates.InstallAsync()) Quit();
            else Alert("error", L("Update failed"), _updates.Error, 6);
        }));
        card.Actions.Add((L("Later"), null, false, () => { _settings.SkippedVersion = v; SaveSettings(); DismissCard(card); }));
        ShowCard(card);
    }
}
