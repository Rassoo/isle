using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Isle.Services;

public class CmdResult
{
    public string Icon { get; set; }
    public string Title { get; set; }
    public string Subtitle { get; set; }
    public Action Run { get; set; }
    public int Score { get; set; }
}

/// <summary>Brains of the Alt+Space command bar: apps, files, math, currency, web.</summary>
public class LauncherService
{
    private record Entry(string Name, string Path, bool IsApp);

    private volatile List<Entry> _apps = new();
    private volatile List<Entry> _files = new();
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly Dictionary<string, (DateTime At, JsonElement Rates)> _fx = new(StringComparer.OrdinalIgnoreCase);

    public Action<string> CopyText { get; set; }   // provided by UI (clipboard)
    public Isle.Core.Settings Settings { get; set; }

    public void BuildIndexInBackground() => Task.Run(BuildIndex);

    private void BuildIndex()
    {
        var apps = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                     Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                     Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
                 })
        {
            foreach (var f in SafeFiles(root, 6))
            {
                var ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext is not (".lnk" or ".url" or ".appref-ms")) continue;
                var name = Path.GetFileNameWithoutExtension(f);
                var low = name.ToLowerInvariant();
                if (low.Contains("uninstall") || low.Contains("readme") || low.Contains("help")) continue;
                apps.TryAdd(name, new Entry(name, f, true));
            }
        }
        _apps = apps.Values.ToList();

        var files = new List<Entry>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var custom = (Settings?.SearchFolders ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(Directory.Exists).ToList();
        var roots = custom.Count > 0 ? custom : new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            DownloadsService.GetDownloadsFolder(),
            Path.Combine(home, "Pictures"),
            Path.Combine(home, "Videos"),
            Path.Combine(home, "Music")
        };
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var d in SafeDirs(root, 3)) files.Add(new Entry(Path.GetFileName(d), d, false));
            foreach (var f in SafeFiles(root, 3))
            {
                files.Add(new Entry(Path.GetFileName(f), f, false));
                if (files.Count > 40000) break;
            }
        }
        _files = files;
    }

    private static IEnumerable<string> SafeFiles(string root, int depth)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root) || depth < 0) yield break;
        string[] files = Array.Empty<string>(), dirs = Array.Empty<string>();
        try { files = Directory.GetFiles(root); } catch { }
        foreach (var f in files) yield return f;
        try { dirs = Directory.GetDirectories(root); } catch { }
        foreach (var d in dirs)
        {
            var n = Path.GetFileName(d);
            if (n.StartsWith(".") || n.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var f in SafeFiles(d, depth - 1)) yield return f;
        }
    }

    private static IEnumerable<string> SafeDirs(string root, int depth)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root) || depth <= 0) yield break;
        string[] dirs = Array.Empty<string>();
        try { dirs = Directory.GetDirectories(root); } catch { }
        foreach (var d in dirs)
        {
            var n = Path.GetFileName(d);
            if (n.StartsWith(".") || n.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
            yield return d;
            foreach (var s in SafeDirs(d, depth - 1)) yield return s;
        }
    }

    public static int Score(string name, string q)
    {
        var n = name.ToLowerInvariant();
        if (n == q) return 1000;
        if (n.StartsWith(q)) return 800 - Math.Min(n.Length, 200);
        var words = n.Split(new[] { ' ', '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(w => w.StartsWith(q))) return 600 - Math.Min(n.Length, 200);
        var initials = new string(words.Where(w => w.Length > 0).Select(w => w[0]).ToArray());
        if (q.Length >= 2 && initials.StartsWith(q)) return 500;
        if (n.Contains(q)) return 300 - Math.Min(n.Length, 200);
        return 0;
    }

    /// <summary>Isle's own actions (screenshot, OCR, settings …), supplied by the island.</summary>
    public Func<string, List<CmdResult>> ExtraCommands { get; set; }

    /// <summary>Instant (synchronous) results.</summary>
    public List<CmdResult> Search(string query)
    {
        var results = new List<CmdResult>();
        var q = (query ?? "").Trim();
        if (q.Length == 0) return results;
        var ql = q.ToLowerInvariant();

        // Math
        var math = TryMath(q);
        if (math != null)
            results.Add(new CmdResult
            {
                Icon = "🧮", Title = "= " + math, Subtitle = "Enter to copy the result", Score = 5000,
                Run = () => CopyText?.Invoke(math)
            });

        // Isle's own commands
        if (ExtraCommands != null) results.AddRange(ExtraCommands(ql));

        // Apps
        foreach (var a in _apps)
        {
            int s = Score(a.Name, ql);
            if (s > 0)
                results.Add(new CmdResult { Icon = "🚀", Title = a.Name, Subtitle = "Application", Score = 2000 + s, Run = () => Open(a.Path) });
        }

        // Files
        if (ql.Length >= 2 && (Settings?.FileSearch ?? true))
        {
            foreach (var f in _files)
            {
                int s = Score(f.Name, ql);
                if (s > 0)
                {
                    bool isDir = !Path.HasExtension(f.Path) && Directory.Exists(f.Path);
                    results.Add(new CmdResult
                    {
                        Icon = isDir ? "📁" : "📄", Title = f.Name, Subtitle = f.Path, Score = 1000 + s,
                        Run = () => Open(f.Path)
                    });
                }
            }
        }

        var top = results.OrderByDescending(r => r.Score).Take(8).ToList();

        // Web search is always the last option
        var engine = Settings?.SearchEngine ?? "Auto";
        if (engine is "Auto" or "Yandex") engine = BrowserEngine();
        var url = engine switch
        {
            "Bing" => "https://www.bing.com/search?q=",
            "DuckDuckGo" => "https://duckduckgo.com/?q=",
            "Yandex" => "https://yandex.com/search/?text=",
            "Brave" => "https://search.brave.com/search?q=",
            _ => "https://www.google.com/search?q="
        };
        top.Add(new CmdResult
        {
            Icon = "🔎", Title = string.Format(Isle.Core.Loc.T("Search the web for “{0}”"), q), Subtitle = engine, Score = 0,
            Run = () => Open(url + Uri.EscapeDataString(q))
        });
        return top;
    }

    private static readonly Regex FxRx = new(
        @"^\s*(\d+(?:[.,]\d+)?)\s*([a-zA-Z]{3})\s*(?:to|in|>|->|=)?\s*([a-zA-Z]{3})\s*$", RegexOptions.Compiled);

    public bool LooksLikeCurrency(string q) => FxRx.IsMatch(q ?? "");

    /// <summary>"100 usd to chf" → result row (network).</summary>
    public async Task<CmdResult> CurrencyAsync(string q)
    {
        var m = FxRx.Match(q ?? "");
        if (!m.Success) return null;
        try
        {
            double amount = double.Parse(m.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
            string from = m.Groups[2].Value.ToUpperInvariant(), to = m.Groups[3].Value.ToUpperInvariant();

            JsonElement rates;
            if (_fx.TryGetValue(from, out var cached) && DateTime.Now - cached.At < TimeSpan.FromHours(1))
                rates = cached.Rates;
            else
            {
                var json = await Http.GetStringAsync($"https://open.er-api.com/v6/latest/{from}");
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("rates", out var r)) return null;
                rates = r.Clone();
                _fx[from] = (DateTime.Now, rates);
            }
            if (!rates.TryGetProperty(to, out var rate)) return null;
            double value = amount * rate.GetDouble();
            string text = value.ToString(value >= 100 ? "N2" : "N4", CultureInfo.InvariantCulture);
            return new CmdResult
            {
                Icon = "💱", Title = $"{amount.ToString(CultureInfo.InvariantCulture)} {from} = {text} {to}",
                Subtitle = "Exchange rate (open.er-api.com) — Enter to copy", Score = 6000,
                Run = () => CopyText?.Invoke(value.ToString("0.##", CultureInfo.InvariantCulture))
            };
        }
        catch { return null; }
    }

    private static readonly Regex MathRx = new(@"^[\d\s\.\,\+\-\*/\(\)%]+$", RegexOptions.Compiled);

    public static string TryMath(string q)
    {
        if (!MathRx.IsMatch(q) || !q.Any(c => "+-*/%".Contains(c)) || !q.Any(char.IsDigit)) return null;
        try
        {
            var expr = q.Replace(',', '.');
            var v = new DataTable { Locale = CultureInfo.InvariantCulture }.Compute(expr, null);
            double d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
            if (double.IsNaN(d) || double.IsInfinity(d)) return null;
            return d.ToString("0.##########", CultureInfo.InvariantCulture);
        }
        catch { return null; }
    }

    /// <summary>The search engine that goes with the default browser: Edge → Bing, Brave → Brave, Yandex Browser → Yandex, the rest → Google.</summary>
    public static string BrowserEngine()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            var prog = (k?.GetValue("ProgId") as string ?? "").ToLowerInvariant();
            if (prog.Contains("msedge") || prog.StartsWith("appx")) return "Bing";
            if (prog.Contains("brave")) return "Brave";
            if (prog.Contains("yandex")) return "Yandex";
            if (prog.Contains("duckduckgo")) return "DuckDuckGo";
        }
        catch { }
        return "Google";
    }

    public static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch { }
    }
}
