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

    /// <summary>The pill itself, for the live preview in Settings.</summary>
    public FrameworkElement PillElement => Pill;

    // =====================================================================
    //  Recent screenshots (Shelf tab)
    // =====================================================================

    private string ShotsFolder => string.IsNullOrWhiteSpace(_settings.ScreenshotFolder)
        ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots", "Isle")
        : _settings.ScreenshotFolder;

    private readonly Dictionary<string, (DateTime At, BitmapSource Thumb)> _thumbCache = new();

    private void RefreshRecentShots()
    {
        if (RecentShots == null) return;
        List<FileInfo> files;
        try
        {
            var dir = new DirectoryInfo(ShotsFolder);
            files = !dir.Exists ? new() : dir.EnumerateFiles("*.*")
                .Where(f => f.Extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".mp4" or ".gif")
                .OrderByDescending(f => f.LastWriteTime).Take(8).ToList();
        }
        catch { files = new(); }

        RecentShots.Children.Clear();
        foreach (var f in files) RecentShots.Children.Add(ShotTile(f));
        RecentShotsBox.Visibility = files.Count > 0 && _settings.RecentShots ? Visibility.Visible : Visibility.Collapsed;
    }

    private BitmapSource Thumb(FileInfo f)
    {
        if (_thumbCache.TryGetValue(f.FullName, out var c) && c.At == f.LastWriteTime) return c.Thumb;
        BitmapSource bmp = null;
        try
        {
            if (f.Extension.ToLowerInvariant() is ".mp4")
                bmp = null;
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

    private FrameworkElement ShotTile(FileInfo f)
    {
        var path = f.FullName;
        var thumb = Thumb(f);
        var grid = new Grid { Width = 92, Height = 58 };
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
        var rec = new ScreenRecorder(r.X, r.Y, r.Width, r.Height, path, _settings.RecordFps, _settings.RecordCursor);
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
            ShowCard(card, 8);
            if (PageShelf.IsVisible) RefreshRecentShots();
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Alert("error", L("Couldn't save the recording"), ex.Message, 6);
        }
    }
}
