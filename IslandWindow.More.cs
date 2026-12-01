using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Isle.Core;
using Isle.Services;

namespace Isle;

/// <summary>Recent screenshots, "playing on another device", notifications and screen recording.</summary>
public partial class IslandWindow
{
    public void Notify(string kind, string title, string sub) => Alert(kind, title, sub, 3);

    private MouseBridge _mouseBridge;

    /// <summary>Smooth mouse between screens: on when the setting is on and there's more than one screen.</summary>
    private void ApplyMouseBridge()
    {
        bool want = _settings.SmoothMouse && Native.Monitors().Count > 1;
        if (want && _mouseBridge == null) { _mouseBridge = new MouseBridge(); _mouseBridge.Start(); }
        else if (!want && _mouseBridge != null) { _mouseBridge.Dispose(); _mouseBridge = null; }
        _mouseBridge?.Refresh();
    }

    /// <summary>The collapsed pill's outline on screen, in pixels (for the little screenshot island next to it).</summary>
    private Rect PillScreenRect()
    {
        try
        {
            var a = Pill.PointToScreen(new Point(Ear, 0));
            var b = Pill.PointToScreen(new Point(Pill.ActualWidth - Ear, CompactH));
            return new Rect(a, b);
        }
        catch { return new Rect(0, 0, 0, 0); }
    }

    private DateTime _lastPeek;
    private string _lastPeekPath;

    /// <summary>Apps that make screenshots and put them on the clipboard (Lightshot, ShareX, Greenshot, Snipping Tool…).</summary>
    private static bool IsScreenshotTool(string owner)
    {
        var o = (owner ?? "").ToLowerInvariant();
        if (o.EndsWith(".exe")) o = o[..^4];
        return o is "lightshot" or "sharex" or "greenshot" or "snippingtool" or "screenclippinghost" or "flameshot" or "picpick"
                    or "screenpresso" or "snagit32" or "snagiteditor" or "faststone capture" or "fscapture" or "gyazo" or "monosnap" or "skitch"
                    or "joxi" or "screenshotmaster" or "nvidia share" or "xboxgamebar" or "gamebar";
    }

    /// <summary>After a screenshot or recording: the little island next to the big one, if it's on.</summary>
    private bool PeekShot(string path, BitmapSource thumb, string title, string sub)
    {
        if (_settings.ShotPeekSeconds == 0 || path == null) return false;
        // one screenshot can arrive twice (copied and saved by the same tool): one little island is enough
        if (DateTime.Now - _lastPeek < TimeSpan.FromSeconds(3) && path != _lastPeekPath && title == L("Screenshot")) return true;
        _lastPeek = DateTime.Now; _lastPeekPath = path;
        double size = _settings.ShotPeekSize switch { "S" => 0.85, "L" => 1.3, _ => 1.0 };
        ShotPeek.Show(path, thumb, title, sub, PillScreenRect(), _settings.ShotPeekSeconds, _settings.ShotPeekSide, size);
        return true;
    }

    // ---------- screenshots taken with Windows' own tools (Print Screen, Win+Shift+S, Snipping Tool) ----------

    private FileSystemWatcher _shotWatcher;

    private void ApplyShotWatcher()
    {
        bool want = _settings.ShotPeekSeconds != 0 && _settings.PeekWindowsShots;
        if (!want) { _shotWatcher?.Dispose(); _shotWatcher = null; return; }
        if (_shotWatcher != null) return;
        try
        {
            var dir = KnownScreenshots();
            if (dir == null || !Directory.Exists(dir)) return;
            _shotWatcher = new FileSystemWatcher(dir) { IncludeSubdirectories = false, EnableRaisingEvents = true };
            _shotWatcher.Created += (_, e) =>
            {
                if (!(e.FullPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || e.FullPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))) return;
                _ = Task.Run(async () =>
                {
                    // Windows is still writing it: wait until it can be read
                    for (int i = 0; i < 20; i++)
                    {
                        try { using var f = File.Open(e.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read); if (f.Length > 0) break; } catch { }
                        await Task.Delay(150);
                    }
                    BitmapSource thumb = null;
                    try
                    {
                        var bi = new BitmapImage();
                        bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.DecodePixelHeight = 160; bi.UriSource = new Uri(e.FullPath); bi.EndInit(); bi.Freeze();
                        thumb = bi;
                    }
                    catch { }
                    await Dispatcher.InvokeAsync(() => PeekShot(e.FullPath, thumb, L("Screenshot"), System.IO.Path.GetFileName(e.FullPath)));
                });
            };
        }
        catch { _shotWatcher = null; }
    }

    /// <summary>Windows' Screenshots folder (Pictures\Screenshots, whatever language it shows in).</summary>
    private static string KnownScreenshots()
    {
        try
        {
            var id = new Guid("b7bede81-df94-4682-a7d8-57a52620b86f");
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var p) == 0)
            {
                var s = System.Runtime.InteropServices.Marshal.PtrToStringUni(p);
                System.Runtime.InteropServices.Marshal.FreeCoTaskMem(p);
                return s;
            }
        }
        catch { }
        return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots");
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

    public bool IsExpanded => _expanded;

    // ---------- clicks go through everything that isn't the pill itself ----------
    // The window is bigger than the pill (shadow, glow, the liquid edge reaching for the pointer). Those parts are
    // only drawn, but Windows would still give them the clicks — so Chrome tabs right next to or under the pill
    // couldn't be clicked. A light check, 20 times a second, lets clicks through unless the pointer is on the pill.

    private System.Windows.Threading.DispatcherTimer _passTimer;
    private bool _passing;

    private void StartPassThrough()
    {
        _passTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(50) };
        _passTimer.Tick += (_, _) => UpdatePassThrough();
        _passTimer.Start();
    }

    private void UpdatePassThrough()
    {
        if (_hwnd == IntPtr.Zero) return;
        bool pass;
        if (_expanded || (_settings.ClickThrough && !_expanded)) pass = _settings.ClickThrough && !_expanded;
        else if (_hiddenForFullscreen) pass = true;
        else if (Mouse.LeftButton == MouseButtonState.Pressed && !_passing) pass = false;     // a drag onto the island
        else
        {
            pass = true;
            if (Pill.IsVisible && Native.GetCursorPos(out var p))
                try
                {
                    var a = Pill.PointToScreen(new Point(Ear, 0));
                    var b = Pill.PointToScreen(new Point(Pill.ActualWidth - Ear, Pill.ActualHeight));
                    pass = !(p.X >= a.X - 2 && p.X <= b.X + 2 && p.Y >= a.Y - 2 && p.Y <= b.Y + 2);
                }
                catch { pass = false; }
        }
        if (pass == _passing) return;
        _passing = pass;
        Native.SetClickThrough(_hwnd, pass);
    }

    /// <summary>The pill itself, for the live preview in Settings.</summary>
    public FrameworkElement PillElement => Pill;

    // =====================================================================
    //  Recent screenshots (Shelf tab)
    // =====================================================================

    private string ShotsFolder => string.IsNullOrWhiteSpace(_settings.ScreenshotFolder)
        ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots", "Isle")
        : _settings.ScreenshotFolder;

    private readonly Dictionary<string, (DateTime At, BitmapSource Thumb)> _thumbCache = new();

    private List<FileInfo> ShotFiles(int max)
    {
        try
        {
            var dir = new DirectoryInfo(ShotsFolder);
            return !dir.Exists ? new() : dir.EnumerateFiles("*.*")
                .Where(f => f.Extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".mp4" or ".gif")
                .OrderByDescending(f => f.LastWriteTime).Take(max).ToList();
        }
        catch { return new(); }
    }

    private int _shotCount;

    private void RefreshRecentShots()
    {
        if (RecentShots == null) return;
        var files = ShotFiles(400);
        _shotCount = files.Count;
        RecentShots.Children.Clear();
        // as many as fit in one row
        double room = Math.Max(300, PageShelf.ActualWidth > 0 ? PageShelf.ActualWidth - 24 : ExpandedW - 60);
        int fit = Math.Max(3, (int)((room - 70) / 100));
        foreach (var f in files.Take(fit)) RecentShots.Children.Add(ShotTile(f, 92, 58));
        if (files.Count > fit) RecentShots.Children.Add(MoreTile(files.Count - fit));
        RecentShotsAll.Text = files.Count > 0 ? string.Format(L("All {0}"), files.Count) : "";
        RecentShotsBox.Visibility = files.Count > 0 && _settings.RecentShots ? Visibility.Visible : Visibility.Collapsed;
    }

    private FrameworkElement MoreTile(int more)
    {
        var b = new Border
        {
            Width = 58, Height = 58, CornerRadius = new CornerRadius(9), Background = (Brush)FindResource("Ink1A"), Cursor = Cursors.Hand,
            Child = new TextBlock { Text = "+" + more, FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            ToolTip = L("Show all")
        };
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; OpenShotGallery(); };
        return b;
    }

    private void RecentShotsAll_Click(object sender, MouseButtonEventArgs e) { e.Handled = true; OpenShotGallery(); }

    // ---------- all screenshots and recordings, over the Shelf page ----------

    private Grid _gallery;

    private void OpenShotGallery()
    {
        CloseShotGallery();
        var files = ShotFiles(120);
        var wrap = new WrapPanel { Margin = new Thickness(2) };
        string lastDay = null;
        foreach (var f in files)
        {
            var day = f.LastWriteTime.Date == DateTime.Today ? L("Today")
                    : f.LastWriteTime.Date == DateTime.Today.AddDays(-1) ? L("Yesterday")
                    : f.LastWriteTime.ToString("d MMMM", Loc.Culture);
            if (day != lastDay)
            {
                wrap.Children.Add(new TextBlock { Text = day, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("FgDim"),
                                                  Width = 2000, Margin = new Thickness(2, lastDay == null ? 0 : 8, 0, 6) });
                lastDay = day;
            }
            var t = ShotTile(f, 128, 80);
            t.Margin = new Thickness(0, 0, 8, 8);
            wrap.Children.Add(t);
        }
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = wrap, Margin = new Thickness(0, 6, 0, 0) };
        var head = new DockPanel { Margin = new Thickness(2, 0, 2, 0) };
        var back = new Button { Style = (Style)FindResource("GlyphButton"), Content = "\uE72B", FontSize = 12, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 8, 0), ToolTip = L("Back") };
        back.Click += (_, _) => CloseShotGallery();
        var folder = new Button { Style = (Style)FindResource("GlyphButton"), Content = "\uE838", FontSize = 12, Padding = new Thickness(8, 5, 8, 5), ToolTip = L("Folder") };
        folder.Click += (_, _) => OpenScreenshotsFolder();
        DockPanel.SetDock(back, Dock.Left);
        DockPanel.SetDock(folder, Dock.Right);
        head.Children.Add(back);
        head.Children.Add(folder);
        head.Children.Add(new TextBlock { Text = $"{L("Screenshots and recordings")} · {files.Count}", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var dock = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        dock.Children.Add(head);
        dock.Children.Add(scroll);
        _gallery = new Grid { Background = (Brush)FindResource("Card") };
        _gallery.Children.Add(new Border { Padding = new Thickness(10), Child = dock });
        Grid.SetRowSpan(_gallery, 2); Grid.SetColumnSpan(_gallery, 2);
        PageShelf.Children.Add(_gallery);
    }

    private void CloseShotGallery()
    {
        if (_gallery == null) return;
        PageShelf.Children.Remove(_gallery);
        _gallery = null;
    }

    private BitmapSource Thumb(FileInfo f)
    {
        if (_thumbCache.TryGetValue(f.FullName, out var c) && c.At == f.LastWriteTime) return c.Thumb;
        BitmapSource bmp = null;
        try
        {
            if (f.Extension.ToLowerInvariant() is ".mp4")
                bmp = ShellThumbnail.Get(f.FullName, 160);
            else
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bi.DecodePixelHeight = 120;
                bi.UriSource = new Uri(f.FullName);
                bi.EndInit();
                bi.Freeze();
                bmp = bi;
            }
        }
        catch { }
        if (_thumbCache.Count > 40) _thumbCache.Clear();
        _thumbCache[f.FullName] = (f.LastWriteTime, bmp);
        return bmp;
    }

    private FrameworkElement ShotTile(FileInfo f, double w, double h)
    {
        var path = f.FullName;
        var thumb = Thumb(f);
        var grid = new Grid { Width = w, Height = h };
        if (thumb != null)
            grid.Children.Add(new Border { CornerRadius = new CornerRadius(9), Background = new ImageBrush(thumb) { Stretch = Stretch.UniformToFill } });
        else
            grid.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(9), Background = (Brush)FindResource("Card3"),
                Child = new TextBlock { Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 18, Foreground = (Brush)FindResource("FgDim"),
                                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            });
        grid.Children.Add(new Border { CornerRadius = new CornerRadius(9), BorderBrush = (Brush)FindResource("Ink33"), BorderThickness = new Thickness(1) });
        if (path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) && thumb != null)
            grid.Children.Add(new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Background = new SolidColorBrush(Color.FromArgb(0xB0, 0, 0, 0)),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "\uE768", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 9, Foreground = Brushes.White,
                                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(1, 0, 0, 0) }
            });
        var age = DateTime.Now - f.LastWriteTime;
        string when = age.TotalMinutes < 1 ? L("now") : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} {L("min")}" : age.TotalDays < 1 ? f.LastWriteTime.ToString("HH:mm") : f.LastWriteTime.ToString("dd.MM");
        grid.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xB0, 0, 0, 0)), CornerRadius = new CornerRadius(6), Padding = new Thickness(5, 1, 5, 1), Margin = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Child = new TextBlock { Text = when, FontSize = 10, Foreground = Brushes.White }
        });
        var tile = new Border { Child = grid, Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand, ToolTip = f.Name, Background = Brushes.Transparent };

        Point? down = null;
        tile.MouseLeftButtonDown += (_, e) => { down = e.GetPosition(tile); tile.CaptureMouse(); e.Handled = true; };
        tile.MouseMove += (_, e) =>
        {
            if (down == null || e.LeftButton != MouseButtonState.Pressed) return;
            if ((e.GetPosition(tile) - down.Value).Length < 6) return;
            down = null;
            tile.ReleaseMouseCapture();
            try
            {
                var data = new DataObject(DataFormats.FileDrop, new[] { path });
                DragDrop.DoDragDrop(tile, data, DragDropEffects.Copy);
            }
            catch { }
        };
        tile.MouseLeftButtonUp += (_, _) =>
        {
            tile.ReleaseMouseCapture();
            if (down == null) return;
            down = null;
            LauncherService.Open(path);
        };
        tile.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            try
            {
                if (path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                {
                    var files = new System.Collections.Specialized.StringCollection { path };
                    Clipboard.SetFileDropList(files);
                    Alert("ok", L("Copied"), f.Name, 2);
                    return;
                }
                var bi = new BitmapImage();
                bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.UriSource = new Uri(path); bi.EndInit(); bi.Freeze();
                _selfImageUntil = DateTime.Now.AddSeconds(2);
                CopyImage(bi);
                Alert("ok", L("Copied"), f.Name, 2);
            }
            catch { }
        };
        return tile;
    }

    private void RecentShotsFolder_Click(object sender, RoutedEventArgs e) => OpenScreenshotsFolder();

    // =====================================================================
    //  "Playing on another device" (Spotify Connect, casting…)
    // =====================================================================

    /// <summary>The player says "playing" but its sound hasn't reached this PC for a few seconds.</summary>
    private bool PlayingElsewhere => _settings.ElsewhereBadge && _media.HasMedia && _media.IsPlaying && _media.PlayingElsewhere;
    private bool _wasElsewhere;

    private void CheckElsewhere()
    {
        bool now = PlayingElsewhere;
        if (now == _wasElsewhere) return;
        _wasElsewhere = now;
        UpdateCompact();
        UpdateSourceLabel();
    }

    /// <summary>"SPOTIFY" above the song, or "SPOTIFY · ON ANOTHER DEVICE".</summary>
    private void UpdateSourceLabel()
    {
        var t = _media.HasMedia ? _media.AppName.ToUpperInvariant() : "";
        if (t.Length > 0 && PlayingElsewhere) t += " · " + L("On another device").ToUpperInvariant();
        SourceLabel.Text = SourceLabelC.Text = t;
    }

    // =====================================================================
    //  Windows notifications in the island
    // =====================================================================

    private NotificationService _notifier;

    private void ApplyNotifications()
    {
        if (_settings.Notifications)
        {
            if (_notifier == null)
            {
                _notifier = new NotificationService();
                _notifier.Arrived += n => Dispatcher.InvokeAsync(() => ShowNotification(n));
                _notifier.Start();
            }
        }
        else if (_notifier != null) { _notifier.Dispose(); _notifier = null; }
    }

    public string NotificationsStatus => _notifier == null ? null : _notifier.Working ? "ok" : _notifier.LastError;

    private bool NotifyMutedApp(IncomingNotification n) =>
        (_settings.NotifyMuted ?? new()).Any(m => !string.IsNullOrWhiteSpace(m) &&
            (string.Equals(m, n.App, StringComparison.OrdinalIgnoreCase) || string.Equals(m, n.AppId, StringComparison.OrdinalIgnoreCase)));

    private void ShowNotification(IncomingNotification n)
    {
        if (!_settings.Notifications || NotifyMutedApp(n)) return;
        if (n.AppId.Contains("Isle", StringComparison.OrdinalIgnoreCase)) return;
        if (n.IsCall && _settings.CallCards) { ShowCall(n); return; }

        ImageSource pic = null;
        if (n.ImagePath != null)
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.DecodePixelWidth = 80; bi.UriSource = new Uri(n.ImagePath); bi.EndInit(); bi.Freeze();
                pic = bi;
            }
            catch { }

        bool hide = _settings.NotifyHideText;
        string title = n.Title == n.App || string.IsNullOrEmpty(n.Title) ? n.App : $"{n.Title}";
        string sub = hide ? n.App + " · " + L("new notification")
                   : string.IsNullOrWhiteSpace(n.Body) ? n.App
                   : (n.Title == n.App ? n.Body : n.App + " · " + n.Body);
        var card = new AlertData
        {
            Kind = "notify", Title = hide ? n.App : title, Sub = sub, Thumb = pic, ThumbIsIcon = pic != null, RoundThumb = pic != null,
            OnClick = () => OpenAppById(n.AppId)
        };
        var app = n.App;
        card.Actions.Add((null, "\uE7ED", false, () =>
        {
            // mute this app's notifications in the island (Windows still shows its own banner)
            _settings.NotifyMuted ??= new();
            if (!_settings.NotifyMuted.Contains(app)) _settings.NotifyMuted.Add(app);
            SaveSettings();
            DismissCard(card);
            Alert("info", string.Format(L("{0} won't show in the island"), app), L("Undo in Settings → Notifications"), 3);
        }));
        ShowCard(card, Math.Clamp(_settings.NotifySeconds, 2, 30));
    }

    /// <summary>
    /// Somebody is calling (Telegram, Teams, WhatsApp, Discord when it uses Windows notifications): a green card that waits
    /// until you answer it in the app, open it from here, or wave it away. Answering itself happens in the app — Windows
    /// doesn't let other programs press its call buttons.
    /// </summary>
    private void ShowCall(IncomingNotification n)
    {
        ImageSource pic = null;
        if (n.ImagePath != null)
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.DecodePixelWidth = 80; bi.UriSource = new Uri(n.ImagePath); bi.EndInit(); bi.Freeze();
                pic = bi;
            }
            catch { }
        var card = new AlertData
        {
            Kind = "call", Title = n.Title, Sub = $"{n.App} · {L("calling")}", Thumb = pic, ThumbIsIcon = pic != null, RoundThumb = pic != null,
            Sticky = true, Rings = 99, OnClick = () => OpenAppById(n.AppId)
        };
        // the banner's own Accept / Decline, pressed for the app; without them: open the app
        static bool Like(string label, params string[] words) => words.Any(w => label.Contains(w, StringComparison.OrdinalIgnoreCase));
        var accept = n.Actions.FirstOrDefault(a => Like(a.Label, "accept", "answer", "прин", "ответ", "прий", "відпов", "répondre", "accepter", "join"));
        var decline = n.Actions.FirstOrDefault(a => Like(a.Label, "decline", "reject", "ignore", "dismiss", "отклон", "сброс", "відхил", "refuser", "ignorer"));
        if (accept.Label != null)
            card.Actions.Add((null, "\uE717", true, (Action)(() =>
            {
                if (!Isle.Services.ToastActions.Invoke(n.AppId, accept.Args, accept.Type)) OpenAppById(n.AppId);
                DismissCard(card);
            })));
        else
            card.Actions.Add((null, "\uE717", true, () => { OpenAppById(n.AppId); DismissCard(card); }));
        card.Actions.Add((null, "\uE711", false, (Action)(() =>
        {
            if (decline.Label != null) Isle.Services.ToastActions.Invoke(n.AppId, decline.Args, decline.Type);
            DismissCard(card);
        })));
        ShowCard(card);
        // calls stop ringing on their own after about half a minute
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(40) };
        t.Tick += (_, _) => { t.Stop(); DismissCard(card); };
        t.Start();
    }

    /// <summary>Opens / brings forward the app behind a notification by its app id (works for Store and ordinary apps).</summary>
    private static void OpenAppById(string appId)
    {
        if (string.IsNullOrEmpty(appId)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{appId}") { UseShellExecute = true });
        }
        catch { }
    }

    // =====================================================================
    //  Screen recording
    // =====================================================================

    private ScreenRecorder _recorder;
    private AlertData _recCard;

    private async Task StartRecording(Int32Rect r)
    {
        if (_recorder != null) return;
        var path = System.IO.Path.Combine(ShotsFolder, $"Recording {DateTime.Now:yyyy-MM-dd HHmmss}.mp4");
        var rec = new ScreenRecorder(r.X, r.Y, r.Width, r.Height, path, _settings.RecordFps, _settings.RecordCursor, _settings.RecordAudio) { MicId = _settings.MicDevice };
        try
        {
            // the REC pill itself must not end up in the video
            Native.HideFromCapture(_hwnd, true);
            await rec.StartAsync();
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Native.HideFromCapture(_hwnd, _settings.HideFromCapture);
            Alert("error", L("Recording didn't start"), ex.Message, 6);
            return;
        }
        _recorder = rec;
        _recCard = new AlertData { Kind = "rec", Title = L("Recording") + " · 0:00", Sub = L("Click the island or press the shortcut again to stop"), Sticky = true, OnClick = StopRecording, Rings = 99 };   // no reminder chime while recording
        _recCard.Actions.Add((null, "\uE71A", true, StopRecording));
        ShowCard(_recCard);
    }

    private void RecordingTick()
    {
        if (_recorder == null || _recCard == null) return;
        var t = _recorder.Elapsed;
        _recCard.Title = L("Recording") + " · " + (t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss"));
        if (ReferenceEquals(CurrentAlert, _recCard)) ToastTitle.Text = _recCard.Title;
    }

    private async void StopRecording()
    {
        var rec = _recorder;
        if (rec == null) return;
        _recorder = null;
        if (_recCard != null) { _sticky.Remove(_recCard); DismissCard(_recCard); _recCard = null; }
        Native.HideFromCapture(_hwnd, _settings.HideFromCapture);
        Alert("info", L("Saving the recording…"), null, 3);
        try
        {
            var path = await rec.StopAsync();
            DebugLog("recording: audio=" + _settings.RecordAudio + rec.AudioInfo);
            var len = new FileInfo(path).Length;
            var card = new AlertData
            {
                Kind = "ok", Title = L("Recording saved"),
                Sub = $"{rec.Elapsed:m\\:ss} · {len / 1024.0 / 1024.0:0.0} MB" + (rec.Dropped > rec.Frames / 10 ? " · " + L("some frames skipped") : ""),
                Thumb = rec.FirstFrame, OpenPath = path, DragPath = path
            };
            card.Actions.Add((null, "\uE838", false, () => { ShowInFolder(path); DismissCard(card); }));
            card.Actions.Add((null, "\uE8C8", false, () =>
            {
                Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { path });
                Alert("ok", L("Copied"), L("Paste it into a chat or a folder"), 2);
            }));
            if (!PeekShot(path, rec.FirstFrame, L("Recording saved"), card.Sub)) ShowCard(card, 8);
            if (PageShelf.IsVisible) RefreshRecentShots();
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Alert("error", L("Couldn't save the recording"), ex.Message, 6);
        }
    }
}
