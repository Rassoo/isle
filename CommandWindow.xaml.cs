using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Isle.Core;
using Isle.Services;

namespace Isle;

/// <summary>Spotlight-style launcher opened with Alt+Space.</summary>
public partial class CommandWindow : Window
{
    private readonly LauncherService _launcher;
    private int _queryVersion;

    public CommandWindow(LauncherService launcher)
    {
        _launcher = launcher;
        InitializeComponent();
        SourceInitialized += (_, _) => Native.MakeToolWindow(new WindowInteropHelper(this).Handle, noActivate: false);
    }

    public void Toggle()
    {
        if (IsVisible) { Hide(); return; }

        var area = SystemParameters.WorkArea;
        Query.Text = "";
        Results.ItemsSource = null;
        Results.Visibility = Visibility.Collapsed;
        Show();
        UpdateLayout();
        Left = area.Left + (area.Width - ActualWidth) / 2;
        Top = area.Top + area.Height * 0.22;

        Activate();
        Native.SetForegroundWindow(new WindowInteropHelper(this).Handle);
        Query.Focus();
        Keyboard.Focus(Query);
    }

    private void Window_Deactivated(object sender, EventArgs e) => Hide();

    private async void Query_TextChanged(object sender, TextChangedEventArgs e)
    {
        Placeholder.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        int version = ++_queryVersion;
        var q = Query.Text;

        if (q.Trim().Length == 0)
        {
            Results.ItemsSource = null;
            Results.Visibility = Visibility.Collapsed;
            return;
        }

        var list = _launcher.Search(q);
        ShowResults(list);

        if (_launcher.LooksLikeCurrency(q))
        {
            await Task.Delay(250); // wait until the user stops typing
            if (version != _queryVersion) return;
            var fx = await _launcher.CurrencyAsync(q);
            if (fx != null && version == _queryVersion)
            {
                list.Insert(0, fx);
                ShowResults(list);
            }
        }
    }

    private void ShowResults(List<CmdResult> list)
    {
        Results.ItemsSource = null;
        Results.ItemsSource = list;
        Results.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (list.Count > 0) Results.SelectedIndex = 0;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        int n = Results.Items.Count;
        switch (e.Key)
        {
            case Key.Escape:
                Hide();
                e.Handled = true;
                break;
            case Key.Down when n > 0:
                Results.SelectedIndex = (Results.SelectedIndex + 1) % n;
                Results.ScrollIntoView(Results.SelectedItem);
                e.Handled = true;
                break;
            case Key.Up when n > 0:
                Results.SelectedIndex = (Results.SelectedIndex - 1 + n) % n;
                Results.ScrollIntoView(Results.SelectedItem);
                e.Handled = true;
                break;
            case Key.Enter:
                Execute(Results.SelectedItem as CmdResult);
                e.Handled = true;
                break;
        }
    }

    private void Results_Click(object sender, MouseButtonEventArgs e)
    {
        DependencyObject d = e.OriginalSource as DependencyObject;
        while (d != null && d is not ListBoxItem)
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        if (d is ListBoxItem item) Execute(item.DataContext as CmdResult);
    }

    private void Execute(CmdResult r)
    {
        if (r == null) return;
        Hide();
        try { r.Run?.Invoke(); } catch (Exception ex) { App.Log(ex); }
    }
}
