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
        Services.UpdateService.CleanUp();

        DispatcherUnhandledException += (_, ex) => { Log(ex.Exception); ex.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => Log(ex.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log(ex.Exception); ex.SetObserved(); };

        // Without the graphics card by default: a Direct3D app in the foreground makes the NVIDIA overlay
        // treat Isle (its Settings window) as a game and grab the next click. The island is small, so the CPU copes easily.
        if (!Store.Load<Settings>("settings.json").GpuDrawing)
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
