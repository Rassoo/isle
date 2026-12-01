using System.Diagnostics;
using System.Windows;
using Microsoft.Win32;

namespace Isle.Core;

/// <summary>
/// Isle is one file. Started from Downloads (or anywhere else), it offers to install itself — no separate setup program:
/// copies itself to %LocalAppData%\Programs\Isle, adds the Start menu entry, starts with Windows and shows up in
/// Windows Settings → Apps, where "Uninstall" removes it cleanly. Updates then replace that installed copy.
/// </summary>
public static class Installer
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Isle";

    public static string InstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Isle");

    public static string InstalledExe => Path.Combine(InstallDir, "Isle.exe");

    public static bool IsInstalled => File.Exists(InstalledExe);

    public static bool RunningInstalled =>
        string.Equals(Path.GetFullPath(Environment.ProcessPath ?? ""), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase);

    /// <summary>A developer build (publish folder next to the project) or a copy marked "portable" never installs itself.</summary>
    private static bool IsDevOrPortable(string[] args)
    {
        if (args.Contains("--portable")) return true;
        var dir = Path.GetDirectoryName(Environment.ProcessPath ?? "");
        if (string.IsNullOrEmpty(dir)) return true;
        if (File.Exists(Path.Combine(dir, "portable.txt"))) return true;
        for (var d = new DirectoryInfo(dir); d != null && d.Parent != null; d = d.Parent)
            if (d.EnumerateFiles("*.csproj").Any()) return true;
        return false;
    }

    /// <summary>Called first thing at startup. True = this process should quit (installed copy started, or uninstalled).</summary>
    public static bool Handle(string[] args, Mutex single)
    {
        try
        {
            if (args.Contains("--uninstall")) { Uninstall(); return true; }
            if (RunningInstalled || IsDevOrPortable(args)) return false;

            var s = Store.Load<Settings>("settings.json");
            if (IsInstalled)
            {
                // an installed Isle exists: an older download was started again — run the installed one instead
                if (VersionOf(InstalledExe) >= VersionOf(Environment.ProcessPath)) { Restart(single, InstalledExe); return true; }
            }
            else if (s.InstallDeclined) return false;

            var answer = MessageBox.Show(
                Loc.T("Install Isle on this computer?") + "\n\n" +
                Loc.T("It goes to the Start menu, starts with Windows, updates itself and can be removed in Windows Settings → Apps.") + "\n\n" +
                Loc.T("No — just run it from here this time."),
                "Isle", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                s.InstallDeclined = true;
                Store.Save("settings.json", s);
                return false;
            }
            Install();
            Restart(single, InstalledExe, "--installed");
            return true;
        }
        catch (Exception ex) { App.Log(ex); return false; }
    }

    private static Version VersionOf(string exe)
    {
        try { return Version.Parse(FileVersionInfo.GetVersionInfo(exe).FileVersion ?? "0.0"); } catch { return new Version(0, 0); }
    }

    private static void Restart(Mutex single, string exe, string args = "")
    {
        try { single.ReleaseMutex(); } catch { }
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Arguments = (args + " --updated").Trim() });
    }

    private static void Install()
    {
        Directory.CreateDirectory(InstallDir);
        // an Isle already running from there (an older copy) has to let go of the file first
        foreach (var p in Process.GetProcessesByName("Isle"))
        {
            try { if (p.Id != Environment.ProcessId && string.Equals(p.MainModule?.FileName, InstalledExe, StringComparison.OrdinalIgnoreCase)) { p.Kill(); p.WaitForExit(3000); } }
            catch { }
            finally { p.Dispose(); }
        }
        File.Copy(Environment.ProcessPath!, InstalledExe, true);
        Register();
    }

    /// <summary>The entry in Windows Settings → Apps (also refreshed by every update, so the version stays right).</summary>
    public static void Register()
    {
        if (!File.Exists(InstalledExe)) return;
        using var k = Registry.CurrentUser.CreateSubKey(UninstallKey);
        var ver = FileVersionInfo.GetVersionInfo(InstalledExe).ProductVersion ?? "";
        if (ver.Contains('+')) ver = ver[..ver.IndexOf('+')];
        k.SetValue("DisplayName", "Isle");
        k.SetValue("DisplayVersion", ver);
        k.SetValue("Publisher", "Rassoo");
        k.SetValue("DisplayIcon", InstalledExe + ",0");
        k.SetValue("InstallLocation", InstallDir);
        k.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
        k.SetValue("URLInfoAbout", "https://github.com/Rassoo/isle");
        k.SetValue("NoModify", 1, RegistryValueKind.DWord);
        k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        k.SetValue("EstimatedSize", (int)(new FileInfo(InstalledExe).Length / 1024), RegistryValueKind.DWord);
    }

    private static void Uninstall()
    {
        if (MessageBox.Show(Loc.T("Remove Isle from this computer?"), "Isle", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        bool wipe = MessageBox.Show(Loc.T("Also delete your Isle settings, notes and clipboard history?"), "Isle",
                                    MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

        foreach (var p in Process.GetProcessesByName("Isle"))
        {
            try { if (p.Id != Environment.ProcessId) { p.Kill(); p.WaitForExit(3000); } } catch { }
            finally { p.Dispose(); }
        }
        try { using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true); run?.DeleteValue("Isle", false); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
        foreach (var dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.Programs) })
            try { File.Delete(Path.Combine(dir, "Isle.lnk")); } catch { }
        if (wipe) try { Directory.Delete(Store.Dir, true); } catch { }

        // the running exe can't delete itself: a short-lived cmd does it a moment after we quit
        var target = RunningInstalled ? InstallDir : null;
        if (target != null)
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 2 /nobreak >nul & rmdir /s /q \"{target}\"")
            { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
        else try { Directory.Delete(InstallDir, true); } catch { }
        MessageBox.Show(Loc.T("Isle has been removed."), "Isle", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---------------- settings export / import ----------------

    /// <summary>Settings (and, if wanted, notes, launcher and calendar plans) in one .isle file to move to another PC or share.</summary>
    public static void Export(string file, bool everything)
    {
        var names = everything
            ? Directory.Exists(Store.Dir) ? Directory.GetFiles(Store.Dir, "*.json").Select(Path.GetFileName).ToArray() : Array.Empty<string>()
            : new[] { "settings.json" };
        if (File.Exists(file)) File.Delete(file);
        using var zip = System.IO.Compression.ZipFile.Open(file, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var n in names)
        {
            var p = Path.Combine(Store.Dir, n!);
            if (File.Exists(p)) System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(zip, p, n!);
        }
    }

    /// <summary>Puts the files from an .isle export in place; Isle restarts afterwards.</summary>
    public static int Import(string file)
    {
        Directory.CreateDirectory(Store.Dir);
        int n = 0;
        using var zip = System.IO.Compression.ZipFile.OpenRead(file);
        foreach (var e in zip.Entries)
        {
            if (!e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || e.Name != e.FullName) continue;   // flat .json files only
            var dest = Path.Combine(Store.Dir, e.Name);
            if (File.Exists(dest)) File.Copy(dest, dest + ".before-import", true);
            System.IO.Compression.ZipFileExtensions.ExtractToFile(e, dest, true);
            n++;
        }
        return n;
    }

    /// <summary>"Install" in Settings: copy this exe into place and switch to the installed copy.</summary>
    public static void InstallAndRestart()
    {
        Install();
        Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = true, Arguments = "--installed --updated" });
        Application.Current.Shutdown();
    }

    public static void RestartIsle()
    {
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Arguments = "--updated" });
        Application.Current.Shutdown();
    }
}
