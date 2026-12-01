using System.Windows;
using Isle.Core;

namespace Isle;

public partial class App : Application
{
    private static Mutex _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        _single = new Mutex(true, "Isle.SingleInstance.v1", out bool first);
        if (!first && e.Args.Contains("--updated"))
        {
            // started by the updater: wait for the old version to quit
            try { first = _single.WaitOne(TimeSpan.FromSeconds(10)); } catch (AbandonedMutexException) { first = true; }
        }
        if (!first) { Shutdown(); return; }
        if (Installer.Handle(e.Args, _single)) { Shutdown(); return; }
        Services.UpdateService.CleanUp();
        try
        {
            var st = Store.Load<Settings>("settings.json");
            if (e.Args.Contains("--installed"))
            {
                // the first start of the installed copy: shortcuts and autostart point here now
                st.StartWithWindows = true;
                st.ShortcutsMade = false;
                Store.Save("settings.json", st);
            }
            if (Installer.RunningInstalled) Installer.Register();
            if (st.StartWithWindows) Services.AutoStart.Set(true);   // keeps the autostart entry on the exe that runs now
        }
        catch (Exception ex) { Log(ex); }

        DispatcherUnhandledException += (_, ex) => { Log(ex.Exception); ex.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => Log(ex.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log(ex.Exception); ex.SetObserved(); };

        // Without the graphics card by default: a Direct3D app in the foreground makes the NVIDIA overlay
        // treat Isle (its Settings window) as a game and grab the next click. The island is small, so the CPU copes easily.
        var gpu = Store.Load<Settings>("settings.json");
        if (gpu.PillGpu && !gpu.GpuDrawing)
        {
            // only the island on the graphics card (smoother waves and animations); every other window
            // (Settings, overlays, the little island) stays on the CPU, which is what keeps NVIDIA's overlay calm
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
            {
                if (s is Window w and not IslandWindow && PresentationSource.FromVisual(w) is System.Windows.Interop.HwndSource hs)
                    hs.CompositionTarget.RenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            }));
        }
        else if (!gpu.GpuDrawing)
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        Theme.Install(Resources, System.Windows.Media.Colors.Black);   // defaults for every window; the island overrides its own
        base.OnStartup(e);
        new IslandWindow().Show();
    }

    public static void Log(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Store.Dir);
            File.AppendAllText(Path.Combine(Store.Dir, "error.log"), $"[{DateTime.Now:u}] {ex}\n\n");
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "debug.log"), $"[{DateTime.Now:u}] ERROR {ex}\n\n");
        }
        catch { }
    }
}
