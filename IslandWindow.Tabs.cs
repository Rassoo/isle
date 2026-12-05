using System.Collections.ObjectModel;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Isle.Core;
using Isle.Services;
using QRCoder;
using Windows.Devices.Radios;

namespace Isle;

public class StripItem
{
    public string Label { get; set; }
    public string Icon { get; set; }
    public ImageSource Img { get; set; }
    public string Hi { get; set; }
    public string Lo { get; set; }
    public string Precip { get; set; }
    public FontWeight Weight { get; set; } = FontWeights.Normal;
    public Brush LabelBrush { get; set; }
}

public class MixerItem : System.ComponentModel.INotifyPropertyChanged
{
    private readonly List<NAudio.CoreAudioApi.AudioSessionControl> _sessions;
    public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
    public string Name { get; }
    public ImageSource Icon { get; }

    public MixerItem(string name, string exe, List<NAudio.CoreAudioApi.AudioSessionControl> sessions)
    {
        Name = name;
        _sessions = sessions;
        if (!string.IsNullOrEmpty(exe)) Icon = ShellIcons.Get(exe);
    }

    public double Volume
    {
        get { try { return Math.Round(_sessions.Max(s => s.SimpleAudioVolume.Volume) * 100); } catch { return 0; } }
        set
        {
            foreach (var s in _sessions) try { s.SimpleAudioVolume.Volume = (float)Math.Clamp(value / 100, 0, 1); } catch { }
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Percent)));
        }
    }

    public string Percent => $"{Math.Round(Volume)}";
}

public class NoteTabVm
{
    public Note Note { get; set; }
    public string Title => Note.Title;
    public Brush TabBrush { get; set; }
}

/// <summary>Clipboard extras, Shelf + phone, Text, Notes (timer, reminders), Weather and Control tabs.</summary>
public partial class IslandWindow
{
    private bool _ddcProbed;
    private static readonly Brush DimBrush = new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93));
    private static readonly Brush FgBrush = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2));
    private static readonly Brush AccentOn = new SolidColorBrush(Color.FromRgb(0x7C, 0x83, 0xF5));
    private static readonly Brush TileOff = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2E));

    private PhoneServer _phone;
    private readonly SystemControl _sys = new();
    private List<Reminder> _reminders = new();
    private bool _textFromClipboard = true, _settingText;
    private int _presetMinutes = 45;
    private TimeSpan? _customSpan;
    private IsleTimer _bigTimer;
    private DispatcherTimer _wxAnim, _brightDebounce;
    private MonitorBrightness _pendingBright;
    private volatile bool _brightBusy;
    private int _pendingBrightValue;
    private string _particleKind;
    private readonly List<(FrameworkElement El, double Speed, double Drift)> _particles = new();
    private readonly Random _prnd = new();
    private bool _sampling;
    private Point _dragAllStart;
    private bool _dragAllDown;

    private void InitTabs()
    {
        TextToolsList.ItemsSource = TextTools.All.Select(t => Tuple.Create(t.Key, L(t.Title))).ToList();

        if (_notes.Count == 0) _notes.Add(new Note());
        RefreshNoteTabs();
        ShowNote(_notes[0]);

        _reminders = Store.Load<List<Reminder>>("reminders.json");
        RefreshReminders();

        Preset45.IsChecked = true;
        UpdateBigTimer();

        _wxAnim = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _wxAnim.Tick += (_, _) => AnimateParticles();

        _brightDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _brightDebounce.Tick += (_, _) =>
        {
            _brightDebounce.Stop();
            var m = _pendingBright; int v = _pendingBrightValue;
            if (m == null) return;
            // one DDC conversation at a time; the monitor ignores (or chokes on) overlapping ones
            if (_brightBusy) { _brightDebounce.Start(); return; }
            _brightBusy = true;
            Task.Run(() => SystemControl.SetBrightness(m, v)).ContinueWith(_ => _brightBusy = false);
        };

        _weather.Changed += () => Dispatcher.InvokeAsync(() => { if (PageWeather.IsVisible) UpdateWeatherTab(); });
        UpdateTextStats();
    }

    private void OnTabShown(object tab)
    {
        if (tab == TabClip) _clipView?.Refresh();
        if (tab == TabShelf) RefreshRecentShots();
        if (tab == TabWeather) { UpdateWeatherTab(); _wxAnim?.Start(); } else _wxAnim?.Stop();
        if (tab == TabControl) { RefreshControl(); RefreshFocusTile(); }
        if (tab == TabCalendar) RenderCalendar();
        if (tab == TabText) UpdateTextStats();
        if (tab != TabControl && BtPanel != null) BtPanel.Visibility = Visibility.Collapsed;
        DisarmPower();
    }

    /// <summary>Every second.</summary>
    private void TabsTick()
    {
        // reminders
        var now = DateTime.Now;
        bool changed = false;
        foreach (var r in _reminders.Where(r => r.Due <= now).ToList())
        {
            SystemSounds.Asterisk.Play();
            var text = r.Text;
            var card = new AlertData { Kind = "remind", Title = text, Sub = L("Reminder"), Sticky = true };
            card.Actions.Add(("+10 " + L("min"), null, false, () =>
            {
                DismissCard(card);
                _reminders.Add(new Reminder { Text = text, Due = DateTime.Now.AddMinutes(10) });
                SaveReminders(); RefreshReminders();
            }));
            card.Actions.Add((null, "\uE73E", true, () => DismissCard(card)));
            ShowCard(card);
            if (r.Daily) { while (r.Due <= now) r.Due = r.Due.AddDays(1); }
            else _reminders.Remove(r);
            changed = true;
        }
        if (changed) { SaveReminders(); RefreshReminders(); }

        UpdateBigTimer();
        UpdatePhoneStatus();

        if (_expanded && PageControl.Visibility == Visibility.Visible && !_sampling)
        {
            _sampling = true;
            Task.Run(() => _sys.Sample()).ContinueWith(_ => Dispatcher.InvokeAsync(() => { _sampling = false; UpdateStats(); }));
        }
        if (_expanded && PageWeather.Visibility == Visibility.Visible && _secs % 30 == 0) UpdateWeatherTab();
    }

    private void Placeholder_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox { Tag: string hint } tb && FindName(hint) is UIElement h)
            h.Visibility = tb.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public bool IsPinned => PinBtn.IsChecked == true;

    public void TogglePin()
    {
        PinBtn.IsChecked = !IsPinned;
        if (IsPinned) { Native.KeepOnTop(_hwnd); Expand(); }
        else Collapse();
    }

    public void OpenFromTray()
    {
        Pill.Visibility = Visibility.Visible;
        Native.KeepOnTop(_hwnd);
        if (_expanded && !IsPinned) Collapse(); else Expand();
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        if (PinBtn.IsChecked != true && !IsCursorOverPill()) _collapse.Start();
    }

    // =====================================================================
    //  Clipboard keyboard navigation
    // =====================================================================

    private void ClipSearch_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        int n = ClipList.Items.Count;
        if (n == 0) return;
        if (e.Key == Key.Down) { ClipList.SelectedIndex = Math.Min(n - 1, ClipList.SelectedIndex + 1); ClipList.ScrollIntoView(ClipList.SelectedItem); e.Handled = true; }
        else if (e.Key == Key.Up) { ClipList.SelectedIndex = Math.Max(0, ClipList.SelectedIndex - 1); ClipList.ScrollIntoView(ClipList.SelectedItem); e.Handled = true; }
        else if (e.Key == Key.Enter)
        {
            var item = (ClipList.SelectedItem ?? ClipList.Items[0]) as ClipItem;
            if (item != null)
            {
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) SetClipboard(item.Text, "Copied");
                else PasteItem(item);
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape) { ClipSearch.Text = ""; Collapse(); e.Handled = true; }
    }

    // =====================================================================
    //  Shelf: drag all + phone
    // =====================================================================

    private void DragAll_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragAllStart = e.GetPosition(this);
        _dragAllDown = true;
    }

    private void DragAll_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragAllDown || e.LeftButton != MouseButtonState.Pressed) { _dragAllDown = false; return; }
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _dragAllStart.X) < 4 && Math.Abs(p.Y - _dragAllStart.Y) < 4) return;
        _dragAllDown = false;
        var paths = _shelf.Select(s => s.FullPath).Where(x => File.Exists(x) || Directory.Exists(x)).ToArray();
        if (paths.Length == 0) return;
        _draggingOut = true;
        try
        {
            var res = DragDrop.DoDragDrop(DragAllBtn, new DataObject(DataFormats.FileDrop, paths), DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
            if (res == DragDropEffects.Move) { _shelf.Clear(); SaveShelf(); }
        }
        finally { _draggingOut = false; }
    }

    private bool _phoneBusy;

    // starting the little web server, finding the home network and the isle.local name can take a moment:
    // all of it happens in the background now, the button just says "Starting…" (before, the island froze)
    private async void PhoneConnect_Click(object sender, RoutedEventArgs e)
    {
        if (_phoneBusy) return;
        _phoneBusy = true;
        try { await PhoneConnectAsync(); }
        finally { _phoneBusy = false; }
    }

    private async Task PhoneConnectAsync()
    {
        if (_phone?.Running == true)
        {
            var ph = _phone;
            await Task.Run(ph.Stop);
            PhoneQrBox.Visibility = Visibility.Collapsed;
            PhoneHint.Visibility = Visibility.Visible;
            PhoneBtnText.Text = L("Connect");
            UpdatePhoneStatus();
            return;
        }

        if (_phone == null)
        {
            if (string.IsNullOrEmpty(_settings.PhoneKey)) { _settings.PhoneKey = Guid.NewGuid().ToString("N")[..12]; SaveSettings(); }
            try
            {
                var res = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/isle.png"));
                using var ms0 = new MemoryStream(); res?.Stream.CopyTo(ms0); PhoneServer.Icon = ms0.ToArray();
            }
            catch { }
            // the phone asks from a background thread: the Shelf list is read on the UI thread, where it changes
            _phone = new PhoneServer(_settings.PhoneKey) { Shelf = () => Dispatcher.Invoke(() => _shelf.Select(s => s.FullPath).ToList()) };
            _phone.FileReceived += path => Dispatcher.InvokeAsync(() =>
            {
                _phoneFiles.Insert(0, new ShelfItem { FullPath = path, FromPhone = true, Added = DateTime.Now });
                _phoneShowCode = false;
                SaveShelf();
                UpdatePhoneArea();
                Flash("📱", L("From phone") + " · " + System.IO.Path.GetFileName(path), 4);
            });
            _phone.TextReceived += text => Dispatcher.InvokeAsync(() => SetClipboard(text, "Text from phone · copied"));
            _phone.Seen += () => Dispatcher.InvokeAsync(UpdatePhoneStatus);
        }

        PhoneBtnText.Text = L("Starting…");
        var srv = _phone;
        bool started = await Task.Run(srv.Start);
        if (!started)
        {
            PhoneBtnText.Text = L("Connect");
            Flash("📵", L("No home network found"), 3);
            return;
        }
        _phoneNumeric = false;
        await ShowPhoneQrAsync();
        PhoneHint.Visibility = Visibility.Collapsed;
        PhoneQrBox.Visibility = Visibility.Visible;
        PhoneBtnText.Text = L("Disconnect");
        UpdatePhoneStatus();
    }

    private bool _phoneNumeric;

    /// <summary>The QR code: isle.local when the name works here, or the PC's number for phones that can't find the name.</summary>
    private void ShowPhoneQr() => _ = ShowPhoneQrAsync();

    private async Task ShowPhoneQrAsync()
    {
        if (_phone?.Running != true) return;
        var url = _phoneNumeric || !_phone.HasName ? _phone.NumericUrl : _phone.Url;
        try
        {
            // the code itself is made in the background
            var png = await Task.Run(() =>
            {
                using var gen = new QRCodeGenerator();
                using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
                return new PngByteQRCode(data).GetGraphic(6, new byte[] { 0, 0, 0, 255 }, new byte[] { 255, 255, 255, 255 }, false);
            });
            var bi = new BitmapImage();
            using (var ms = new MemoryStream(png))
            {
                bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.StreamSource = ms; bi.EndInit();
            }
            bi.Freeze();
            PhoneQr.Source = bi;
        }
        catch { }
        PhoneAddr.Text = _phone.HasName && !_phoneNumeric ? MdnsResponder.Name : L("by the PC's network address");
        PhoneAlt.Visibility = _phone.HasName ? Visibility.Visible : Visibility.Collapsed;
        PhoneAlt.Text = _phoneNumeric ? L("Use isle.local") : L("Doesn't open? Another code");
    }

    private void PhoneAlt_Click(object sender, MouseButtonEventArgs e)
    {
        _phoneNumeric = !_phoneNumeric;
        ShowPhoneQr();
    }

    // ---------- files from the phone: their own list in the phone card ----------

    private ObservableCollection<ShelfItem> _phoneFiles;
    private bool _phoneShowCode;

    /// <summary>The phone card shows the received files, or the code to connect (or the hint when not connected).</summary>
    private void UpdatePhoneArea()
    {
        if (PhoneList.ItemsSource == null) PhoneList.ItemsSource = _phoneFiles;
        bool files = _phoneFiles.Count > 0 && !_phoneShowCode;
        bool on = _phone?.Running == true;
        PhoneFilesBox.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        PhoneQrBox.Visibility = !files && on ? Visibility.Visible : Visibility.Collapsed;
        PhoneHint.Visibility = !files && !on ? Visibility.Visible : Visibility.Collapsed;
        PhoneCodeBtn.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        PhoneFilesTitle.Text = $"{L("From phone")} · {_phoneFiles.Count}";
        PhoneBackToFiles.Text = $"← {L("From phone")} ({_phoneFiles.Count})";
        PhoneBackToFiles.Visibility = _phoneFiles.Count > 0 && !files ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PhoneShowCode_Click(object sender, RoutedEventArgs e) { _phoneShowCode = true; UpdatePhoneArea(); }
    private void PhoneShowFiles_Click(object sender, MouseButtonEventArgs e) { _phoneShowCode = false; UpdatePhoneArea(); }

    private void PhoneFilesFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = _phone?.SaveFolder ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Isle from phone");
        try { Directory.CreateDirectory(dir); System.Diagnostics.Process.Start("explorer.exe", $"\"{dir}\""); } catch { }
    }

    private void PhoneFilesClear_Click(object sender, RoutedEventArgs e)
    {
        _phoneFiles.Clear();
        SaveShelf();
        UpdatePhoneArea();
    }

    private Point? _phoneDown;
    private ShelfItem _phoneItem;

    private void PhoneList_Down(object sender, MouseButtonEventArgs e)
    {
        _phoneItem = (e.OriginalSource as FrameworkElement)?.DataContext as ShelfItem;
        _phoneDown = _phoneItem != null ? e.GetPosition(PhoneList) : null;
    }

    private void PhoneList_Move(object sender, MouseEventArgs e)
    {
        if (_phoneDown == null || _phoneItem == null || e.LeftButton != MouseButtonState.Pressed) return;
        if ((e.GetPosition(PhoneList) - _phoneDown.Value).Length < 5) return;
        _phoneDown = null;
        try { DragDrop.DoDragDrop(PhoneList, new DataObject(DataFormats.FileDrop, new[] { _phoneItem.FullPath }), DragDropEffects.Copy); } catch { }
    }

    private void PhoneList_Up(object sender, MouseButtonEventArgs e)
    {
        if (_phoneDown != null && _phoneItem != null) LauncherService.Open(_phoneItem.FullPath);       // a click opens it
        _phoneDown = null;
    }

    private void PhoneList_Right(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not ShelfItem it) return;
        e.Handled = true;
        var menu = new ContextMenu();
        var open = new MenuItem { Header = L("Open") }; open.Click += (_, _) => LauncherService.Open(it.FullPath);
        var shelf = new MenuItem { Header = L("Move to the Shelf") };
        shelf.Click += (_, _) => { _phoneFiles.Remove(it); it.FromPhone = false; _shelf.Insert(0, it); SaveShelf(); UpdatePhoneArea(); };
        var copy = new MenuItem { Header = L("Copy") };
        copy.Click += (_, _) => { try { var sc = new System.Collections.Specialized.StringCollection { it.FullPath }; Clipboard.SetFileDropList(sc); } catch { } };
        var remove = new MenuItem { Header = L("Remove from the list") };
        remove.Click += (_, _) => { _phoneFiles.Remove(it); SaveShelf(); UpdatePhoneArea(); };
        menu.Items.Add(open); menu.Items.Add(copy); menu.Items.Add(shelf); menu.Items.Add(remove);
        menu.IsOpen = true;
    }

    private void UpdatePhoneStatus()
    {
        UpdatePhoneArea();
        if (_phone?.Running != true)
        {
            PhoneStatus.Text = L("not linked"); PhoneDots.Text = "– –"; PhoneDots.Foreground = FgBrush;
            return;
        }
        bool linked = DateTime.Now - _phone.LastSeen < TimeSpan.FromSeconds(30);
        PhoneStatus.Text = linked ? L("connected") : L("scan the code");
        PhoneDots.Text = linked ? "● ●" : "– –";
        PhoneDots.Foreground = linked ? new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58)) : FgBrush;
    }

    // =====================================================================
    //  Text tab
    // =====================================================================

    private void OnClipboardText(string text)
    {
        if (!_textFromClipboard && TextEditor.Text.Length > 0) return;   // the user is editing: leave it
        _settingText = true;
        TextEditor.Text = text;
        _settingText = false;
        _textFromClipboard = true;
    }

    private void TextEditor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_settingText) _textFromClipboard = TextEditor.Text.Length == 0;
        UpdateTextStats();
    }

    private void UpdateTextStats()
    {
        if (TextHint == null) return;
        TextHint.Visibility = TextEditor.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        TextStats.Text = TextTools.Stats(TextEditor.Text);
    }

    private void TextTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key }) return;
        if (TextEditor.Text.Length == 0) { Flash("✍", "Copy or paste some text first", 2); return; }
        try
        {
            var result = TextTools.Apply(key, TextEditor.Text);
            _settingText = true;
            TextEditor.Text = result;
            _settingText = false;
            _textFromClipboard = true;
            SetClipboard(result, "Done · copied");
        }
        catch (Exception ex)
        {
            Flash("⚠", key.Contains("json") ? "That isn't valid JSON" : key.Contains("base64") ? "That isn't valid Base64" : ex.Message, 3);
        }
    }

    private void TextPaste_Click(object sender, RoutedEventArgs e)
    {
        try { if (Clipboard.ContainsText()) TextEditor.Text = Clipboard.GetText(); } catch { }
    }

    private void TextCopy_Click(object sender, RoutedEventArgs e)
    {
        if (TextEditor.Text.Length > 0) SetClipboard(TextEditor.Text, "Copied");
    }

    // =====================================================================
    //  Notes (rich text, tabs)
    // =====================================================================

    private void RefreshNoteTabs()
    {
        NoteTabs.ItemsSource = _notes.Select(n => new NoteTabVm
        {
            Note = n,
            TabBrush = n == _currentNote ? new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3C)) : new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1E))
        }).ToList();
    }

    private string NotePlainText() =>
        new TextRange(NoteEditor.Document.ContentStart, NoteEditor.Document.ContentEnd).Text.TrimEnd('\r', '\n');

    private void ShowNote(Note n)
    {
        if (_noteSave?.IsEnabled == true) { _noteSave.Stop(); SaveNotes(); }
        _currentNote = n;
        _loadingNote = true;
        try
        {
            var doc = new FlowDocument();
            if (n != null && !string.IsNullOrEmpty(n.Xaml))
            {
                try
                {
                    var range = new TextRange(doc.ContentStart, doc.ContentEnd);
                    using var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(n.Xaml));
                    range.Load(ms, DataFormats.Xaml);
                }
                catch { doc = PlainDoc(n.Text); }
            }
            else doc = PlainDoc(n?.Text ?? "");
            NoteEditor.Document = doc;
        }
        finally { _loadingNote = false; }
        NoteHint.Visibility = string.IsNullOrWhiteSpace(n?.Text) ? Visibility.Visible : Visibility.Collapsed;
        NoteStatus.Text = "";
        _deleteArmed = false;
        RefreshNoteTabs();
    }

    private static FlowDocument PlainDoc(string text)
    {
        var doc = new FlowDocument();
        foreach (var line in (text ?? "").Replace("\r", "").Split('\n'))
            doc.Blocks.Add(new Paragraph(new Run(line)));
        return doc;
    }

    private void NoteEditor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingNote || _currentNote == null) return;
        _currentNote.Text = NotePlainText();
        try
        {
            var range = new TextRange(NoteEditor.Document.ContentStart, NoteEditor.Document.ContentEnd);
            using var ms = new MemoryStream();
            range.Save(ms, DataFormats.Xaml);
            _currentNote.Xaml = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        }
        catch { }
        _currentNote.Updated = DateTime.Now;
        NoteHint.Visibility = string.IsNullOrWhiteSpace(_currentNote.Text) ? Visibility.Visible : Visibility.Collapsed;
        NoteStatus.Text = "";
        _noteSave.Stop();
        _noteSave.Start();
    }

    private void SaveNotes()
    {
        Store.Save("notes.json", _notes);
        if (NoteStatus != null && _currentNote != null) NoteStatus.Text = "✓";
        RefreshNoteTabs();
    }

    private void NoteNew_Click(object sender, RoutedEventArgs e)
    {
        var n = new Note();
        _notes.Add(n);
        ShowNote(n);
        ActivateForTyping();
        NoteEditor.Focus();
    }

    private void NoteTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: NoteTabVm vm }) ShowNote(vm.Note);
    }

    private void NoteTab_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is Button { Tag: NoteTabVm vm }) ShowNote(vm.Note);
        e.Handled = true;
    }

    private void NoteCopy_Click(object sender, RoutedEventArgs e)
    {
        var t = NotePlainText();
        if (t.Length > 0) SetClipboard(t, "Note copied");
    }

    private void NoteDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_currentNote == null) return;
        if (!_deleteArmed && !string.IsNullOrWhiteSpace(_currentNote.Text))
        {
            _deleteArmed = true;
            Flash("🗑", "Click delete again to remove this note", 3);
            return;
        }
        int i = _notes.IndexOf(_currentNote);
        _notes.Remove(_currentNote);
        if (_notes.Count == 0) _notes.Add(new Note());
        _currentNote = null;
        Store.Save("notes.json", _notes);
        ShowNote(_notes[Math.Clamp(i - 1, 0, _notes.Count - 1)]);
    }

    private void NoteRemind_Click(object sender, RoutedEventArgs e)
    {
        var first = NotePlainText().Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
        ReminderInput.Text = first.TrimStart('☐', '☑', ' ') + (first.Length > 0 ? " " : "");
        ActivateForTyping();
        ReminderInput.Focus();
        ReminderInput.CaretIndex = ReminderInput.Text.Length;
        Flash("🔔", "Add when: «tomorrow at 9», «in 20 minutes»…", 3);
    }

    private void NoteFormat_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string what }) return;
        ActivateForTyping();
        NoteEditor.Focus();
        var sel = NoteEditor.Selection;
        switch (what)
        {
            case "bold": EditingCommands.ToggleBold.Execute(null, NoteEditor); break;
            case "italic": EditingCommands.ToggleItalic.Execute(null, NoteEditor); break;
            case "bullets": EditingCommands.ToggleBullets.Execute(null, NoteEditor); break;
            case "numbers": EditingCommands.ToggleNumbering.Execute(null, NoteEditor); break;
            case "strike":
                bool struck = sel.GetPropertyValue(Inline.TextDecorationsProperty) is TextDecorationCollection tdc && tdc.Count > 0;
                sel.ApplyPropertyValue(Inline.TextDecorationsProperty, struck ? new TextDecorationCollection() : TextDecorations.Strikethrough);
                break;
            case "mark":
                var markBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xD6, 0x0A));
                bool marked = sel.GetPropertyValue(TextElement.BackgroundProperty) is SolidColorBrush b && b.Color.A > 0;
                sel.ApplyPropertyValue(TextElement.BackgroundProperty, marked ? Brushes.Transparent : markBrush);
                break;
            case "check":
                var para = sel.Start.Paragraph;
                if (para != null)
                {
                    var text = new TextRange(para.ContentStart, para.ContentEnd).Text;
                    if (text.StartsWith("☐ ") || text.StartsWith("☑ "))
                        new TextRange(para.ContentStart, para.ContentStart.GetPositionAtOffset(2)).Text = "";
                    else
                        para.ContentStart.InsertTextInRun("☐ ");
                }
                break;
        }
    }

    /// <summary>Clicking a ☐ ticks it.</summary>
    private void NoteEditor_Click(object sender, MouseButtonEventArgs e)
    {
        var pos = NoteEditor.GetPositionFromPoint(e.GetPosition(NoteEditor), false);
        if (pos == null) return;
        foreach (var dir in new[] { LogicalDirection.Forward, LogicalDirection.Backward })
        {
            var run = pos.GetTextInRun(dir);
            if (string.IsNullOrEmpty(run)) continue;
            char c = dir == LogicalDirection.Forward ? run[0] : run[^1];
            if (c is not ('☐' or '☑')) continue;
            var start = dir == LogicalDirection.Forward ? pos : pos.GetPositionAtOffset(-1);
            var end = start?.GetPositionAtOffset(1);
            if (start == null || end == null) return;
            new TextRange(start, end).Text = c == '☐' ? "☑" : "☐";
            return;
        }
    }

    // =====================================================================
    //  Big timer
    // =====================================================================

    private void Preset_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string t } && int.TryParse(t, out int m))
        {
            _presetMinutes = m;
            _customSpan = null;
            UpdateBigTimer();
        }
    }

    private TimeSpan ChosenSpan => _customSpan ?? TimeSpan.FromMinutes(_presetMinutes);

    private void BigStart_Click(object sender, RoutedEventArgs e)
    {
        if (_bigTimer == null || !_timers.Contains(_bigTimer))
        {
            var span = ChosenSpan;
            var label = TimerLabel.Text.Trim();
            if (label.Length == 0) label = span.TotalHours >= 1 ? $"{(int)span.TotalHours}h {span.Minutes:00}m" : $"{(int)Math.Ceiling(span.TotalMinutes)} min";
            _bigTimer = new IsleTimer { Label = label, End = DateTime.Now + span, Total = span };
            _timers.Add(_bigTimer);
        }
        else if (_bigTimer.Paused) _bigTimer.Resume();
        else _bigTimer.Pause();
        UpdateBigTimer();
        UpdateCompact();
    }

    private void BigCustom_Click(object sender, RoutedEventArgs e)
    {
        if (_bigTimer != null && _timers.Contains(_bigTimer))
        {
            _timers.Remove(_bigTimer);   // Stop
            _bigTimer = null;
            UpdateBigTimer();
            UpdateCompact();
            return;
        }
        BigCustomBtn.Visibility = Visibility.Collapsed;
        BigTimerInput.Visibility = Visibility.Visible;
        BigTimerInput.Text = "";
        ActivateForTyping();
        BigTimerInput.Focus();
    }

    private void BigTimerInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            var span = ParseDuration(BigTimerInput.Text);
            if (span != null && span.Value > TimeSpan.Zero && span.Value < TimeSpan.FromDays(1)) _customSpan = span;
            CloseBigInput();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape) { CloseBigInput(); e.Handled = true; }
    }

    private void BigTimerInput_LostFocus(object sender, RoutedEventArgs e) => CloseBigInput();

    private void CloseBigInput()
    {
        BigTimerInput.Visibility = Visibility.Collapsed;
        BigCustomBtn.Visibility = Visibility.Visible;
        UpdateBigTimer();
    }

    private void UpdateBigTimer()
    {
        if (BigTimerText == null) return;
        if (_bigTimer != null && !_timers.Contains(_bigTimer)) _bigTimer = null;
        // a timer started some other way (voice, command bar) shows here too, so it can be paused and stopped
        _bigTimer ??= _timers.OrderBy(t => t.End).FirstOrDefault();
        if (_bigTimer != null)
        {
            BigTimerText.Text = _bigTimer.LeftText;
            BigRing.Data = ArcGeometry(35, 35, 32.5, _bigTimer.Fraction);
            BigStartText.Text = _bigTimer.Paused ? L("Resume") : L("Pause");
            BigStartGlyph.Text = _bigTimer.Paused ? "" : "";
            BigCustomText.Text = L("Stop");
            BigCustomGlyph.Text = "";
        }
        else
        {
            var s = ChosenSpan;
            BigTimerText.Text = s.TotalHours >= 1 ? s.ToString(@"h\:mm\:ss") : s.ToString(@"mm\:ss");
            BigRing.Data = ArcGeometry(35, 35, 32.5, 1);
            BigStartText.Text = L("Start");
            BigStartGlyph.Text = "";
            BigCustomText.Text = L("Custom time");
            BigCustomGlyph.Text = "";
        }
    }

    // =====================================================================
    //  Reminders
    // =====================================================================

    private void SaveReminders() => Store.Save("reminders.json", _reminders);

    private void RefreshReminders()
    {
        ReminderList.ItemsSource = _reminders.OrderBy(r => r.Due).ToList();
        ReminderHint.Visibility = _reminders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ReminderInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        var r = ReminderParser.Parse(ReminderInput.Text, DateTime.Now);
        if (r == null) { Flash("🔔", "Add when: «tomorrow at 9», «in 20 minutes», «every day at 23:00»", 4); return; }
        _reminders.Add(r);
        SaveReminders();
        RefreshReminders();
        ReminderInput.Text = "";
        Flash("🔔", $"{r.Text} · {r.When}", 3);
    }

    private void ReminderDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Reminder r }) _reminders.RemoveAll(x => x.Id == r.Id);
        SaveReminders();
        RefreshReminders();
    }

    // =====================================================================
    //  Weather tab
    // =====================================================================

    private void WxRefresh_Click(object sender, RoutedEventArgs e) => ReloadWeather();

    private void WxMode_Checked(object sender, RoutedEventArgs e) { if (WxStrip != null) UpdateWeatherTab(); }

    private void UpdateWeatherTab()
    {
        var w = _weather;
        bool f = _settings.UseFahrenheit;
        string T(double v) => WeatherService.FormatTemp(v, f);

        WxCity.Text = w.City ?? _settings.City;
        if (w.Temp == null)
        {
            WxTemp.Text = "—"; WxCond.Text = L(w.Error ?? "Loading…"); WxFeels.Text = WxToday.Text = ""; WxIcon.Source = null;
            return;
        }
        WxIcon.Source = WeatherIcons.Get(w.Symbol);
        WxTemp.Text = T(w.Temp.Value);
        WxCond.Text = L(w.Summary);
        WxFeels.Text = w.FeelsLike != null ? L("Feels like") + " " + T(w.FeelsLike.Value) : "";
        WxToday.Text = w.TodayMin != null ? $"{L("Today")} {T(w.TodayMin.Value)}…{T(w.TodayMax.Value)}" : "";
        WxOutlook.Text = WeatherService.LocalizeOutlook(w.Outlook);
        WxOutlookBox.Visibility = string.IsNullOrEmpty(w.Outlook) ? Visibility.Collapsed : Visibility.Visible;

        // card colours + particles
        var sym = w.Symbol ?? "";
        bool night = sym.EndsWith("_night") || (w.Sunrise != null && w.Sunset != null && (DateTime.Now < w.Sunrise || DateTime.Now > w.Sunset));
        (string top, string bottom, string kind) look =
            sym.Contains("snow") || sym.Contains("sleet") ? ("#2E3D5A", "#25324A", "snow")
            : sym.Contains("rain") || sym.Contains("thunder") || sym.Contains("drizzle") ? ("#2B3A4E", "#1F2A3A", "rain")
            : night ? ("#1A2440", "#0F1830", "")
            : sym.StartsWith("cloudy") || sym.Contains("fog") ? ("#3A4250", "#2A303A", "")
            : sym.StartsWith("partlycloudy") ? ("#3C6A9E", "#2E5480", "")
            : ("#2F6FB8", "#4A90D9", "");
        WxTop.Color = (Color)ColorConverter.ConvertFromString(look.top);
        WxBottom.Color = (Color)ColorConverter.ConvertFromString(look.bottom);
        if (look.kind != _particleKind) BuildParticles(look.kind);

        // strip
        if (WxHoursBtn.IsChecked == true)
        {
            WxStrip.ItemsSource = w.Hours24.Select((h, i) => new StripItem
            {
                Label = i == 0 ? L("Now") : h.Time.ToString(Use12h ? "h tt" : "HH:mm"),
                Icon = h.Icon, Img = WeatherIcons.Get(h.Symbol), Hi = T(h.Temp), Lo = "",
                Precip = h.Precip >= 0.1 ? $"{h.Precip:0.#} {L("mm")}" : "",
                Weight = i == 0 ? FontWeights.SemiBold : FontWeights.Normal,
                LabelBrush = i == 0 ? FgBrush : DimBrush
            }).ToList();
        }
        else
        {
            WxStrip.ItemsSource = w.Days.Select((d, i) => new StripItem
            {
                Label = i == 0 ? L("Today") : Loc.Culture.TextInfo.ToTitleCase(d.Date.ToString("ddd", Loc.Culture)),
                Icon = d.Icon, Img = WeatherIcons.Get(d.Symbol), Hi = T(d.Max) + " ", Lo = T(d.Min),
                Precip = d.Precip >= 0.1 ? $"{d.Precip:0.#} {L("mm")}" : "",
                Weight = i == 0 ? FontWeights.SemiBold : FontWeights.Normal,
                LabelBrush = i == 0 ? FgBrush : DimBrush
            }).ToList();
        }

        // wind
        if (w.WindMs != null)
        {
            WindSpeed.Text = f ? $"{Math.Round(w.WindMs.Value * 2.237)}" : $"{Math.Round(w.WindMs.Value)}";
            WindUnit.Text = " " + L(f ? "mph" : "m/s");
            WindDir.Text = w.WindFrom != null ? L(WeatherService.Compass(w.WindFrom.Value)) : "";
            WindArrow.Angle = (w.WindFrom ?? 0) + 180;
        }

        // humidity
        if (w.Humidity != null)
        {
            HumText.Text = $"{Math.Round(w.Humidity.Value)}%";
            HumScale.ScaleX = Math.Clamp(w.Humidity.Value / 100, 0, 1);
        }
        DewText.Text = w.DewPoint != null ? L("Dew point") + " " + T(w.DewPoint.Value) : "";

        // pressure
        if (w.Pressure != null)
        {
            PressText.Text = $"{Math.Round(w.Pressure.Value)}";
            double fr = Math.Clamp((w.Pressure.Value - 960) / 100.0, 0, 1);
            PressNeedle.Angle = (fr - 0.5) * 180;
            double a = Math.PI * (1 - fr);
            var end = new Point(23 + 20 * Math.Cos(a), 26 - 20 * Math.Sin(a));
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(3, 26), false, false);
                if (fr > 0.001) c.ArcTo(end, new Size(20, 20), 0, false, SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            PressArc.Data = g;
            PressTrend.Text = w.PressureTrend > 0 ? "↑ " + L("rising") : w.PressureTrend < 0 ? "↓ " + L("falling") : "→ " + L("steady");
        }

        // sun
        string HM(DateTime? t) => t?.ToString(Use12h ? "h:mm tt" : "H:mm") ?? "—";
        SunriseText.Text = "↑ " + HM(w.Sunrise);
        SunsetText.Text = "↓ " + HM(w.Sunset);
        double st = 1;
        if (w.Sunrise != null && w.Sunset != null)
            st = Math.Clamp((DateTime.Now - w.Sunrise.Value).TotalMinutes / (w.Sunset.Value - w.Sunrise.Value).TotalMinutes, 0, 1);
        double x = (1 - st) * (1 - st) * 4 + 2 * (1 - st) * st * 50 + st * st * 96;
        double y = (1 - st) * (1 - st) * 38 + 2 * (1 - st) * st * -14 + st * st * 38;
        Canvas.SetLeft(SunDot, x - 3.5);
        Canvas.SetTop(SunDot, y - 3.5);

        // precipitation
        PrecipVal.Text = w.PrecipToday < 0.05 ? "0" : w.PrecipToday.ToString("0.#");
        PrecipUnit.Text = " " + L("mm today");
        PrecipDots.ItemsSource = w.PrecipHoursToday.Select(p => 2 + Math.Min(12, p * 8)).ToList();

        // UV
        double uv = w.Uv ?? 0;
        UvVal.Text = $"{Math.Round(uv)}";
        UvLevel.Text = "  " + L(uv < 3 ? "low" : uv < 6 ? "moderate" : uv < 8 ? "high" : uv < 11 ? "very high" : "extreme");
        Canvas.SetLeft(UvDot, Math.Clamp(uv / 11, 0, 1) * Math.Max(0, UvTrack.ActualWidth - 10));
        UvTomorrow.Text = w.UvTomorrowMax != null ? string.Format(L("Tomorrow up to {0}"), Math.Round(w.UvTomorrowMax.Value)) : "";
    }

    private void BuildParticles(string kind)
    {
        _particleKind = kind;
        WxParticles.Children.Clear();
        _particles.Clear();
        if (string.IsNullOrEmpty(kind)) return;
        for (int i = 0; i < 26; i++)
        {
            FrameworkElement el = kind == "snow"
                ? new Ellipse { Width = 3 + _prnd.NextDouble() * 3, Height = 3 + _prnd.NextDouble() * 3, Fill = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)) }
                : new Rectangle { Width = 1.2, Height = 9 + _prnd.NextDouble() * 6, Fill = new SolidColorBrush(Color.FromArgb(0x88, 0xA8, 0xC8, 0xFF)) };
            Canvas.SetLeft(el, _prnd.NextDouble() * 200);
            Canvas.SetTop(el, _prnd.NextDouble() * 350);
            WxParticles.Children.Add(el);
            _particles.Add((el, kind == "snow" ? 0.4 + _prnd.NextDouble() * 0.6 : 5 + _prnd.NextDouble() * 3, kind == "snow" ? (_prnd.NextDouble() - 0.5) * 0.4 : -0.6));
        }
    }

    private void AnimateParticles()
    {
        double h = WxParticles.ActualHeight, wdt = WxParticles.ActualWidth;
        if (h <= 0) return;
        foreach (var (el, speed, drift) in _particles)
        {
            double y = Canvas.GetTop(el) + speed, x = Canvas.GetLeft(el) + drift;
            if (y > h) { y = -12; x = _prnd.NextDouble() * wdt; }
            if (x < -5) x = wdt; if (x > wdt + 5) x = 0;
            Canvas.SetTop(el, y);
            Canvas.SetLeft(el, x);
        }
    }

    // =====================================================================
    //  Control tab
    // =====================================================================

    private bool _ctrlBusy, _ctrlAgain;

    /// <summary>One refresh at a time; asked again while running = one more afterwards. Never crashes the island.</summary>
    private async void RefreshControl()
    {
        if (_ctrlBusy) { _ctrlAgain = true; return; }
        _ctrlBusy = true;
        try
        {
            do { _ctrlAgain = false; await RefreshControlCore(); } while (_ctrlAgain);
        }
        catch (Exception ex) { DebugLog("control refresh: " + ex.Message); }
        finally { _ctrlBusy = false; }
    }

    private async Task RefreshControlCore()
    {
        var (kind, up) = _sys.Network();
        NetTitle.Text = kind;
        NetIcon.Text = kind == "Wi-Fi" ? "" : "";
        NetState.Text = L(up ? "On" : "Off");
        NetIconBg.Background = up ? AccentOn : TileOff;

        bool dark = SystemControl.DarkTheme;
        ThemeState.Text = L(dark ? "On" : "Off");
        ThemeIconBg.Background = dark ? AccentOn : TileOff;

        var bt = await _sys.RadioOn(RadioKind.Bluetooth);
        BtState.Text = L(bt == null ? "Not available" : bt.Value ? "On" : "Off");
        BtIconBg.Background = bt == true ? AccentOn : TileOff;

        var mons = await Task.Run(() => _sys.Monitors());
        BrightnessList.ItemsSource = mons;
        if (!_ddcProbed)
        {
            _ddcProbed = true;
            _ = Task.Run(() =>
            {
                // one-off report for the "switch the monitor's input" idea
                var sb = new System.Text.StringBuilder();
                foreach (var m in mons)
                {
                    var cur = SystemControl.CurrentInput(m);
                    sb.AppendLine($"{m.Name} (x={m.Left}): input now = {(cur == null ? "unreadable" : SystemControl.InputName(cur.Value) + $" (0x{cur:X2})")}");
                    sb.AppendLine("  caps: " + SystemControl.Capabilities(m));
                }
                try { File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "monitors.txt"), sb.ToString()); } catch { }
            });
        }
        BrightnessHint.Text = mons.Count == 0 ? "No monitors with brightness control (DDC/CI)" : "";
        BrightnessHint.Visibility = mons.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStats();
    }

    private void UpdateStats()
    {
        CpuText.Text = $"{Math.Round(_sys.Cpu)} %"; CpuBar.ScaleX = _sys.Cpu / 100;
        RamText.Text = $"{Math.Round(_sys.Memory)} %"; RamBar.ScaleX = _sys.Memory / 100;
        GpuText.Text = _sys.Gpu == null ? "—" : $"{Math.Round(_sys.Gpu.Value)} %"; GpuBar.ScaleX = (_sys.Gpu ?? 0) / 100;
        NetDown.Text = "↓ " + SystemControl.Speed(_sys.DownBps);
        NetUp.Text = "↑ " + SystemControl.Speed(_sys.UpBps);
    }

    // =====================================================================
    //  Home tools
    // =====================================================================

    private void Tool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string t }) RunTool(t);
    }

    private static string Short(string t)
    {
        t = (t ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return t.Length > 40 ? t[..40] + "…" : t;
    }

    private async void RunTool(string tool)
    {
        if (CaptureOverlay.IsOpen) return;
        if (tool == "record" && _recorder != null) { StopRecording(); return; }
        bool wasOpen = _expanded;
        Collapse();
        bool hid = false;
        if (wasOpen && tool is "area" or "full" or "ocr" or "qr" or "color" or "draw" or "record")
        {
            // instead of waiting for the close animation: make the open panel invisible at once (one frame), then capture
            Opacity = 0;
            hid = true;
            await Task.Delay(50);
        }
        try { RunToolCore(tool); }
        finally
        {
            if (hid) _ = Dispatcher.InvokeAsync(async () => { await Task.Delay(tool == "full" ? 0 : 120); Opacity = 1; });
        }
        // like Island: the pill stays visible above the frozen screen
        if (CaptureOverlay.IsOpen) { await Task.Delay(150); Native.KeepOnTop(_hwnd); }
    }

    private void RunToolCore(string tool)
    {
        switch (tool)
        {
            case "draw":
                DrawOverlay.Toggle(ScreenshotDone);
                break;
            case "area":
                CaptureOverlay.SelectArea(L("Select an area · Esc to cancel"), ScreenshotDone, _settings.AnnotateScreenshots, CopyTextFrom);
                break;
            case "full":
                ScreenshotDone(ScreenCapture.CaptureAll());
                break;
            case "ocr":
                CaptureOverlay.SelectArea(L("Select the text to recognise · Esc to cancel"), CopyTextFrom);
                break;
            case "qr":
                CaptureOverlay.SelectArea(L("Select the QR code · Esc to cancel"), bmp =>
                {
                    string text = null;
                    try { text = ScreenTools.DecodeQr(bmp); } catch (Exception ex) { DebugLog("qr: " + ex.Message); }
                    if (string.IsNullOrEmpty(text)) { Alert("error", L("QR code not found"), L("Select the whole code, with its white margin"), 4); return; }
                    SetClipboard(text, null);
                    bool link = Uri.TryCreate(text, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https");
                    Alert("ok", link ? L("Link copied") : L("QR code copied"), Short(text), 5);
                });
                break;
            case "color":
                CaptureOverlay.PickColor(c =>
                {
                    var hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
                    SetClipboard(hex, null);
                    var history = _settings.ColorHistory.Where(h => h != hex).Take(4)
                        .Select(h => Theme.Parse(h, Colors.Black)).ToList();
                    _settings.ColorHistory.Remove(hex);
                    _settings.ColorHistory.Insert(0, hex);
                    if (_settings.ColorHistory.Count > 12) _settings.ColorHistory.RemoveRange(12, _settings.ColorHistory.Count - 12);
                    SaveSettings();
                    var card = new AlertData { Kind = "ok", Title = hex + "  " + L("copied"), Sub = $"rgb({c.R}, {c.G}, {c.B})", Swatch = c, History = history };
                    card.Actions.Add((null, "\uE8C8", false, () => SetClipboard(hex, null)));
                    ShowCard(card, 6);
                });
                break;
            case "plain":
                try
                {
                    if (Clipboard.ContainsText()) { SetClipboard(Clipboard.GetText(), null); Alert("ok", L("Plain text"), L("Formatting removed from the clipboard"), 3); }
                    else Alert("info", L("Nothing to clean"), L("There is no text in the clipboard"), 3);
                }
                catch { }
                break;
            case "record":
                if (_recorder != null) { StopRecording(); break; }
                if (_settings.RecordWithSnippingTool)
                {
                    Thread.Sleep(150);
                    InputHelper.PressCombo(0x5B, 0x10, 0x52);   // Win+Shift+R: Windows screen recorder (Snipping Tool)
                    break;
                }
                CaptureOverlay.SelectRegion(L("Drag to record an area · or pick below · Esc to cancel"), r => _ = StartRecording(r),
                    _settings.RecordAudio, v => { _settings.RecordAudio = v; SaveSettings(); },
                    _audio.Microphones().Select(d => (d.Name, d.Id)).ToList(), _settings.RecordMic,
                    id => { _settings.RecordMic = id; SaveSettings(); });
                break;
            case "command":
                _cmd?.Toggle();
                break;
        }
    }

    private async void CopyTextFrom(BitmapSource bmp)
    {
        try
        {
            var text = await ScreenTools.RecognizeText(bmp);
            if (string.IsNullOrWhiteSpace(text)) { Alert("error", L("No text found"), L("Select the text with a little margin around it"), 4); return; }
            SetClipboard(text, null);
            Alert("ok", L("Text copied"), Short(text), 4);
        }
        catch (Exception ex) { Alert("error", L("Text recognition failed"), ex.Message, 5); }
    }

    private async void ScreenshotDone(BitmapSource bmp)
    {
        _selfImageUntil = DateTime.Now.AddSeconds(3);
        // the card shows at once; the PNG is made once, off the UI thread, and used for both the file and the clipboard
        string folder = _settings.ScreenshotFolder;
        var card = new AlertData
        {
            Kind = "ok", Title = L("Screenshot ready"), Sub = $"{bmp.PixelWidth}×{bmp.PixelHeight}", Thumb = bmp
        };
        string path = null;
        try
        {
            var (png, saved) = await Task.Run(() =>
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                var ms = new MemoryStream();
                enc.Save(ms);
                string pth = null;
                try { pth = ScreenCapture.SavePng(ms.ToArray(), folder); } catch { }
                return (ms, pth);
            });
            path = saved;
            bool copied = CopyImage(bmp, png);
            card.Sub = (copied && path != null ? L("On the clipboard and in the folder") : path != null ? L("In the folder") : L("On the clipboard")) + $" · {bmp.PixelWidth}×{bmp.PixelHeight}";
            card.OpenPath = path; card.DragPath = path;
            if (path != null) card.Actions.Add((null, "\uE838", false, () => { ShowInFolder(path); DismissCard(card); }));
            // the little island next to the big one takes over from the card when it's on
            if (!PeekShot(path, bmp, L("Screenshot"), card.Sub)) ShowCard(card, 6);
            if (PageShelf.IsVisible) RefreshRecentShots();
        }
        catch (Exception ex) { Alert("error", L("Couldn't save the screenshot"), ex.Message, 5); }
    }

    private static bool CopyImage(BitmapSource bmp, MemoryStream png = null)
    {
        BitmapSource opaque = bmp;
        if (bmp.Format != PixelFormats.Bgr32)
        {
            var conv = new FormatConvertedBitmap(bmp, PixelFormats.Bgr32, null, 0);
            conv.Freeze();
            opaque = conv;
        }
        if (png == null)
        {
            png = new MemoryStream();
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(opaque));
            enc.Save(png);
        }
        for (int i = 0; i < 10; i++)
        {
            try
            {
                var data = new DataObject();
                data.SetImage(opaque);
                data.SetData("PNG", png, false);
                Clipboard.SetDataObject(data, true);
                return true;
            }
            catch (Exception ex)
            {
                if (i == 9) { DebugLog("clipboard image failed: " + ex.Message); return false; }
                Thread.Sleep(60);
            }
        }
        return false;
    }

    // =====================================================================
    //  Mixer
    // =====================================================================

    private void Mixer_Click(object sender, RoutedEventArgs e)
    {
        if (MixerPanel.Visibility == Visibility.Visible) { MixerPanel.Visibility = Visibility.Collapsed; return; }
        OutputPanel.Visibility = Visibility.Collapsed;
        PlayersPanel.Visibility = Visibility.Collapsed;
        var items = _audio.AppsWithSound().Select(a => new MixerItem(a.Name, a.ExePath, a.Sessions)).ToList();
        MixerList.ItemsSource = items;
        MixerEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MixerPanel.Visibility = Visibility.Visible;
    }

    private void MixerClose_Click(object sender, RoutedEventArgs e) => MixerPanel.Visibility = Visibility.Collapsed;

    // =====================================================================
    //  Header: microphone / camera switches
    // =====================================================================

    private void RefreshPrivacyToggles()
    {
        MicToggle.IsChecked = _audio.MicMuted(_settings.MicDevice);
        CamToggle.IsChecked = CameraSwitch.Blocked;
        MicToggle.ToolTip = MicToggle.IsChecked == true ? L("Microphone is off · click to turn on") : L("Microphone is on · click to mute");
        CamToggle.ToolTip = CamToggle.IsChecked == true ? L("Camera is blocked · click to allow") : L("Camera is allowed · click to block");
    }

    private void MicToggle_Click(object sender, RoutedEventArgs e)
    {
        bool muted = _audio.ToggleMicMute(_settings.MicDevice);
        RefreshPrivacyToggles();
        Alert(muted ? "warn" : "ok", muted ? L("Microphone off") : L("Microphone on"), null, 2);
    }

    private void CamToggle_Click(object sender, RoutedEventArgs e)
    {
        CameraSwitch.Blocked = !CameraSwitch.Blocked;
        RefreshPrivacyToggles();
        Alert(CameraSwitch.Blocked ? "warn" : "ok", CameraSwitch.Blocked ? L("Camera blocked") : L("Camera allowed"),
              CameraSwitch.Blocked ? L("Apps can't use the camera until you turn it back on") : null, 3);
    }

    private void Stats_Click(object sender, MouseButtonEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("taskmgr.exe") { UseShellExecute = true }); } catch { }
        Collapse();
    }

    private void StatsCard_Hover(object sender, MouseEventArgs e) =>
        StatsCard.Background = StatsCard.IsMouseOver ? (Brush)FindResource("CardHover") : (Brush)FindResource("Card");

    private async void NetTile_Click(object sender, RoutedEventArgs e)
    {
        var (kind, _) = _sys.Network();
        if (kind == "Wi-Fi")
        {
            var on = await _sys.ToggleRadio(RadioKind.WiFi);
            if (on == null) LauncherService.Open("ms-settings:network-wifi");
            else Flash("📶", on.Value ? "Wi-Fi on" : "Wi-Fi off", 2);
        }
        else LauncherService.Open("ms-settings:network-ethernet");
        await Task.Delay(800);
        RefreshControl();
    }

    private async void BtTile_Click(object sender, RoutedEventArgs e)
    {
        var on = await _sys.ToggleRadio(RadioKind.Bluetooth);
        if (on == null) { LauncherService.Open("ms-settings:bluetooth"); return; }
        Flash("ᛒ", on.Value ? "Bluetooth on" : "Bluetooth off", 2);
        RefreshControl();
    }

    private async void BtList_Click(object sender, RoutedEventArgs e)
    {
        BtPanel.Visibility = Visibility.Visible;
        BtList.ItemsSource = null;
        var on = await _sys.RadioOn(RadioKind.Bluetooth);
        if (on != true) { BtEmpty.Text = on == null ? "No Bluetooth adapter" : "Bluetooth is off"; BtEmpty.Visibility = Visibility.Visible; return; }
        BtEmpty.Text = L("Looking for devices…");
        BtEmpty.Visibility = Visibility.Visible;
        var list = await _sys.BluetoothDevices();
        BtList.ItemsSource = list;
        BtEmpty.Text = L("No paired devices");
        BtEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtPanelClose_Click(object sender, RoutedEventArgs e) => BtPanel.Visibility = Visibility.Collapsed;
    private void BtSettings_Click(object sender, RoutedEventArgs e) => LauncherService.Open("ms-settings:bluetooth");

    private void ThemeTile_Click(object sender, RoutedEventArgs e)
    {
        SystemControl.DarkTheme = !SystemControl.DarkTheme;
        RefreshControl();
    }

    private void Brightness_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is not Slider { Tag: MonitorBrightness m } s || !(s.IsMouseOver || s.IsMouseCaptureWithin)) return;
        m.Value = (int)Math.Round(e.NewValue);
        _pendingBright = m;
        _pendingBrightValue = m.Value;
        _brightDebounce.Stop();
        _brightDebounce.Start();
    }

    private Button _powerArmedBtn;
    private object _powerArmedContent;
    private DispatcherTimer _powerTimer;

    /// <summary>
    /// The button itself asks: the first click turns it into a coloured "Shut down?" ✓, the second click does it.
    /// It goes back to normal after 4 seconds or when another button is clicked.
    /// </summary>
    private void Power_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string what } btn) return;
        if (ReferenceEquals(_powerArmedBtn, btn))
        {
            DisarmPower();
            Collapse();
            switch (what)
            {
                case "lock": SystemControl.Lock(); break;
                case "sleep": SystemControl.Sleep(); break;
                case "restart": SystemControl.Restart(); break;
                case "shutdown": SystemControl.Shutdown(); break;
            }
            return;
        }
        DisarmPower();
        var (label, color) = what switch
        {
            "lock" => ("Lock?", Color.FromRgb(0x0A, 0x84, 0xFF)),
            "sleep" => ("Sleep?", Color.FromRgb(0x5E, 0x5C, 0xE6)),
            "restart" => ("Restart?", Color.FromRgb(0xFF, 0x9F, 0x0A)),
            _ => ("Shut down?", Color.FromRgb(0xFF, 0x45, 0x3A)),
        };
        _powerArmedBtn = btn;
        _powerArmedContent = btn.Content;
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = "\uE73E", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center });
        sp.Children.Add(new TextBlock { Text = L(label), FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Center });
        btn.Content = sp;
        btn.Background = new SolidColorBrush(color);
        btn.ToolTip = L("Click again to confirm");
        _powerTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _powerTimer.Tick -= PowerTimeout;
        _powerTimer.Tick += PowerTimeout;
        _powerTimer.Stop();
        _powerTimer.Start();
    }

    private void PowerTimeout(object sender, EventArgs e) => DisarmPower();

    private void DisarmPower()
    {
        _powerTimer?.Stop();
        if (_powerArmedBtn == null) return;
        _powerArmedBtn.Content = _powerArmedContent;
        _powerArmedBtn.ClearValue(Control.BackgroundProperty);
        _powerArmedBtn.ToolTip = null;
        _powerArmedBtn = null;
    }
}
