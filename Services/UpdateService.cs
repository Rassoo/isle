using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace Isle.Services;

/// <summary>
/// Updates from GitHub Releases: the newest release's tag (v0.4.0) is compared with this build,
/// its Isle.exe is downloaded next to the running one and swapped in on restart.
/// Windows lets a running .exe be renamed, so no installer or helper script is needed.
/// </summary>
public sealed class UpdateService
{
    /// <summary>Where releases are published (owner/repo). Settings can override it.</summary>
    public const string DefaultRepo = "Rassoo/isle";

    private static readonly HttpClient Http = CreateClient();
    public Version Current { get; } = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 1);
    public Version Latest { get; private set; }
    public string Notes { get; private set; }
    public string Error { get; private set; }
    private string _assetUrl;

    private static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        h.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Isle", "1"));
        h.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return h;
    }

    public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Isle.exe");

    /// <summary>Removes the previous version left behind by the last update.</summary>
    public static void CleanUp()
    {
        try { var old = ExePath + ".old"; if (File.Exists(old)) File.Delete(old); } catch { }
    }

    /// <summary>True when a newer release with an Isle.exe exists.</summary>
    public async Task<bool> CheckAsync(string repo)
    {
        Error = null;
        repo = string.IsNullOrWhiteSpace(repo) ? DefaultRepo : repo.Trim();
        if (string.IsNullOrEmpty(repo)) { Error = "No update source set"; return false; }
        try
        {
            var json = await Http.GetStringAsync($"https://api.github.com/repos/{repo}/releases/latest");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V').Split('-')[0], out var v)) { Error = "Bad version tag " + tag; return false; }
            Latest = v;
            Notes = root.TryGetProperty("body", out var b) ? b.GetString() : null;
            _assetUrl = null;
            foreach (var a in root.GetProperty("assets").EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                if (name.Equals("Isle.exe", StringComparison.OrdinalIgnoreCase))
                    _assetUrl = a.GetProperty("browser_download_url").GetString();
            }
            if (_assetUrl == null) { Error = "The release has no Isle.exe"; return false; }
            return Normalize(v) > Normalize(Current);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { Error = "No releases yet"; return false; }
        catch (Exception ex) { Error = ex is HttpRequestException ? "No connection" : ex.Message; return false; }
    }

    private static Version Normalize(Version v) => new(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build));

    /// <summary>Downloads the new Isle.exe, swaps the files and starts it. The caller then quits.</summary>
    public async Task<bool> InstallAsync(IProgress<double> progress = null)
    {
        if (_assetUrl == null) return false;
        var exe = ExePath;
        var tmp = exe + ".new";
        try
        {
            using (var resp = await Http.GetAsync(_assetUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? 0, done = 0;
                await using var src = await resp.Content.ReadAsStreamAsync();
                await using var dst = File.Create(tmp);
                var buf = new byte[81920];
                int n;
                while ((n = await src.ReadAsync(buf)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n));
                    done += n;
                    if (total > 0) progress?.Report(done / (double)total);
                }
            }
            if (new FileInfo(tmp).Length < 100_000) throw new IOException("Download looks broken");

            var old = exe + ".old";
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);          // allowed while running
            File.Move(tmp, exe);
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Arguments = "--updated" });
            return true;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            try { if (!File.Exists(exe) && File.Exists(exe + ".old")) File.Move(exe + ".old", exe); } catch { }
            return false;
        }
    }
}
