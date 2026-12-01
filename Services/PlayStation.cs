using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Isle.Services;

/// <summary>
/// PS5 on the home network.
/// • Status (on / rest mode) — Sony's discovery protocol (UDP 9302), works without any setup.
/// • Wake / rest mode — through the free "playactor" tool (Node.js), after a one-time pairing with the console.
/// The PS5 can't be fully powered off over the network, only put into rest mode.
/// </summary>
public static class PlayStation
{
    public sealed record Info(string Ip, string Name, string Id, bool On);

    private static readonly byte[] Search = Encoding.ASCII.GetBytes("SRCH * HTTP/1.1\ndevice-discovery-protocol-version:00030010\n");

    /// <summary>Finds a PlayStation on the network (asks the last known address first, then everyone).</summary>
    public static async Task<Info> FindAsync(string lastIp, int timeoutMs = 2500)
    {
        var quick = await FindUdpAsync(lastIp, timeoutMs);
        if (quick != null || !Ready || string.IsNullOrEmpty(lastIp)) return quick;
        return await CheckAsync(lastIp);      // playactor's own check: proven to see the PS5 in rest mode too
    }

    /// <summary>"playactor check --ip" prints JSON with "status": "AWAKE" | "STANDBY".</summary>
    public static async Task<Info> CheckAsync(string ip)
    {
        var (ok, output) = await RunAsync("check", ip, 12000, log: false);
        if (!ok || !output.Contains("\"status\"")) return null;
        string Field(string k)
        {
            var m = System.Text.RegularExpressions.Regex.Match(output, "\"" + k + "\":\\s*\"([^\"]*)\"");
            return m.Success ? m.Groups[1].Value : null;
        }
        var status = System.Text.RegularExpressions.Regex.Matches(output, "\"status\":\\s*\"([A-Z]+)\"").LastOrDefault()?.Groups[1].Value;
        return new Info(ip, Field("name") ?? "PlayStation", Field("id") ?? "", status == "AWAKE");
    }

    private static async Task<Info> FindUdpAsync(string lastIp, int timeoutMs)
    {
        try
        {
            using var udp = new UdpClient(0) { EnableBroadcast = true };
            async Task Ask()
            {
                if (!string.IsNullOrEmpty(lastIp) && IPAddress.TryParse(lastIp, out var ip))
                    await udp.SendAsync(Search, Search.Length, new IPEndPoint(ip, 9302));
                await udp.SendAsync(Search, Search.Length, new IPEndPoint(IPAddress.Broadcast, 9302));
            }
            await Ask();
            _ = Task.Delay(900).ContinueWith(_ => { try { Ask().Wait(); } catch { } });   // ask twice, rest mode answers slower

            var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < until)
            {
                var recv = udp.ReceiveAsync();
                var done = await Task.WhenAny(recv, Task.Delay(until - DateTime.UtcNow));
                if (done != recv) break;
                var r = recv.Result;
                var text = Encoding.UTF8.GetString(r.Buffer);
                if (!text.StartsWith("HTTP/1.1")) continue;
                string Field(string k) => text.Split('\n').Select(l => l.Trim())
                    .FirstOrDefault(l => l.StartsWith(k + ":", StringComparison.OrdinalIgnoreCase))?[(k.Length + 1)..].Trim();
                return new Info(r.RemoteEndPoint.Address.ToString(), Field("host-name") ?? "PlayStation", Field("host-id") ?? "",
                                text.StartsWith("HTTP/1.1 200"));
            }
        }
        catch { }
        return null;
    }

    // ---------------- playactor ----------------

    public static string PlayactorPath
    {
        get
        {
            var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "playactor.cmd");
            return File.Exists(p) ? p : null;
        }
    }

    /// <summary>playactor keeps the pairing here after "playactor login".</summary>
    public static bool Paired =>
        File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "playactor", "credentials.json"));

    public static bool Ready => PlayactorPath != null && Paired;

    /// <summary>Runs "playactor wake|standby" for the console at <paramref name="ip"/>.</summary>
    public static string LogPath;   // set by the app: where playactor's answers are written for troubleshooting

    public static async Task<(bool Ok, string Output)> RunAsync(string verb, string ip, int timeoutMs = 40000, bool log = true)
    {
        var r = await RunRawAsync(verb, ip, timeoutMs);
        if (log && LogPath != null)
        {
            var clean = string.Join("\n", r.Output.Split('\n').Where(l => !l.Contains("Regist", StringComparison.OrdinalIgnoreCase)
                                                                     && !l.Contains("credential", StringComparison.OrdinalIgnoreCase)));
            try { File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss}] playactor {verb} → {(r.Ok ? "ok" : "FAILED")}\n{clean}\n\n"); } catch { }
        }
        return r;
    }

    private static async Task<(bool Ok, string Output)> RunRawAsync(string verb, string ip, int timeoutMs)
    {
        var exe = PlayactorPath;
        if (exe == null) return (false, "playactor is not installed");
        var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{exe}\" {verb} --ip {ip}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        try
        {
            using var p = Process.Start(psi);
            p.StandardInput.Close();                 // never wait for typing in the background
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            var exited = await Task.Run(() => p.WaitForExit(timeoutMs));
            if (!exited) { try { p.Kill(true); } catch { } return (false, "timed out"); }
            var output = (await outTask + "\n" + await errTask).Trim();
            return (p.ExitCode == 0, output);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    /// <summary>Writes and opens the one-time setup: installs Node.js + playactor, then pairs with the PS5.</summary>
    public static void OpenSetup(string dataDir, string ip)
    {
        Directory.CreateDirectory(dataDir);
        var bat = Path.Combine(dataDir, "ps5-setup.bat");
        File.WriteAllText(bat, SetupScript, new UTF8Encoding(false));
        var args = string.IsNullOrWhiteSpace(ip) ? "" : " --ip " + ip.Trim();
        Process.Start(new ProcessStartInfo("cmd.exe", $"/k \"\"{bat}\"{args}\"") { UseShellExecute = true });
    }

    private const string SetupScript = """
@echo off
chcp 65001 >nul
title Isle - PS5 setup
echo.
echo  ===  Isle: PS5 control setup (one time)  ===
echo.
where node >nul 2>nul
if errorlevel 1 (
  echo  Installing Node.js...
  winget install --id OpenJS.NodeJS.LTS -e --accept-source-agreements --accept-package-agreements
)
set "PATH=%PATH%;%ProgramFiles%\nodejs;%APPDATA%\npm"
echo.
echo  Installing playactor...
call npm install -g playactor
if not exist "%APPDATA%\npm\playactor.cmd" (
  echo.
  echo  playactor did not install. Close this window and run the setup again from Isle.
  goto :eof
)
echo.
echo  ------------------------------------------------------------------
echo   1. Turn the PS5 ON (not rest mode).
echo   2. On the PS5: Settings - System - Remote Play - turn on Enable Remote Play.
echo   3. Settings - System - Power Saving - Features Available in Rest Mode:
echo      turn on "Stay Connected to the Internet" and "Enable Turning On PS5 from Network".
echo   4. Below: open the link it prints, sign in to PlayStation, paste back
echo      the address the page ends on ("redirect"), then type the code from
echo      PS5 - Settings - System - Remote Play - Pair Device.
echo  ------------------------------------------------------------------
echo.
pause
call "%APPDATA%\npm\playactor.cmd" login --no-open-urls %*
if errorlevel 1 (
  echo.
  echo  Pairing did not finish. Check the steps above and run the setup again from Isle.
  goto :eof
)
echo.
echo  Done. You can close this window - the PS5 buttons in Isle are ready.
""";
}
