using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Isle.Services;

/// <summary>Tiny HTTP server on the home network. The phone opens the QR link in its browser and can
/// send photos/files/text to the PC (they land on the shelf) and download files from the shelf.
/// Every request must carry the random key from the QR code.</summary>
public class PhoneServer : IDisposable
{
    private TcpListener _listener;
    private CancellationTokenSource _cts;
    private readonly string _key;
    private MdnsResponder _mdns;

    /// <param name="key">Kept in the settings, so the link saved on the phone's home screen keeps working.</param>
    public PhoneServer(string key) => _key = string.IsNullOrEmpty(key) ? Guid.NewGuid().ToString("N")[..10] : key;

    /// <summary>The link for the phone: http://isle.local:8765 when the name works on this network.</summary>
    public string Url { get; private set; }
    /// <summary>The same link with the PC's number, for phones that can't find isle.local.</summary>
    public string NumericUrl { get; private set; }
    public bool HasName => _mdns != null;
    public string NameStatus => _mdns == null ? "no mDNS" : $"mdns packets={_mdns.Seen} asked={_mdns.Asked} by={_mdns.LastAsker}";
    /// <summary>Isle's icon for the phone's home screen.</summary>
    public static byte[] Icon { get; set; }
    public bool Running => _listener != null;
    public DateTime LastSeen { get; private set; }
    public string SaveFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Isle from phone");

    /// <summary>Files the phone may download (the shelf).</summary>
    public Func<IReadOnlyList<string>> Shelf { get; set; } = () => Array.Empty<string>();

    public event Action<string> FileReceived;
    public event Action<string> TextReceived;
    public event Action Seen;

    public bool Start()
    {
        if (Running) return true;
        var ip = LanAddress();
        if (ip == null) return false;
        foreach (var port in new[] { 8765, 8766, 8787, 9876, 0 })
        {
            try
            {
                _listener = new TcpListener(IPAddress.Any, port);
                _listener.Start();
                int p = ((IPEndPoint)_listener.LocalEndpoint).Port;
                NumericUrl = $"http://{ip}:{p}/?k={_key}";
                _mdns = new MdnsResponder(IPAddress.Parse(ip));
                if (!_mdns.Start()) _mdns = null;
                Url = _mdns != null ? $"http://{MdnsResponder.Name}:{p}/?k={_key}" : NumericUrl;
                _cts = new CancellationTokenSource();
                _ = AcceptLoop(_cts.Token);
                return true;
            }
            catch { _listener = null; }
        }
        return false;
    }

    public void Stop()
    {
        try { _cts?.Cancel(); _listener?.Stop(); } catch { }
        _mdns?.Dispose(); _mdns = null;
        _listener = null;
        Url = NumericUrl = null;
    }

    public void Dispose() => Stop();

    private static string LanAddress()
    {
        try
        {
            var best = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                            n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet &&
                            !n.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) &&
                            !n.Description.Contains("VPN", StringComparison.OrdinalIgnoreCase) &&
                            n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
            return best?.ToString();
        }
        catch { return null; }
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync(ct); }
            catch { break; }
            _ = Task.Run(() => Handle(c), ct);
        }
    }

    private async Task Handle(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 30000;
                var s = client.GetStream();

                // ---- read request line + headers ----
                var head = new List<byte>(1024);
                while (true)
                {
                    int b = s.ReadByte();
                    if (b < 0) return;
                    head.Add((byte)b);
                    int n = head.Count;
                    if (n >= 4 && head[n - 4] == 13 && head[n - 3] == 10 && head[n - 2] == 13 && head[n - 1] == 10) break;
                    if (n > 16384) return;
                }
                var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n");
                var parts = lines[0].Split(' ');
                if (parts.Length < 2) return;
                string method = parts[0], target = parts[1];
                long length = 0;
                foreach (var l in lines.Skip(1))
                    if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) long.TryParse(l[15..].Trim(), out length);

                var path = target.Split('?')[0];
                var query = System.Web.HttpUtility.ParseQueryString(target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "");
                // the home-screen icon and its description don't need the key (they carry nothing private)
                if (method == "GET" && path == "/icon.png" && Icon != null)
                {
                    var hdr = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: {Icon.Length}\r\nCache-Control: max-age=86400\r\nConnection: close\r\n\r\n");
                    await s.WriteAsync(hdr); await s.WriteAsync(Icon);
                    return;
                }
                if (method == "GET" && path == "/manifest.json")
                {
                    var k = query["k"] ?? "";
                    await Respond(s, 200, "application/manifest+json",
                        $"{{\"name\":\"Isle\",\"short_name\":\"Isle\",\"start_url\":\"/?k={k}\",\"display\":\"standalone\",\"background_color\":\"#000000\",\"theme_color\":\"#000000\",\"icons\":[{{\"src\":\"/icon.png\",\"sizes\":\"256x256\",\"type\":\"image/png\"}}]}}");
                    return;
                }
                if (query["k"] != _key) { await Respond(s, 403, "text/plain", "Scan the QR code on the island again."); return; }

                LastSeen = DateTime.Now;
                Seen?.Invoke();

                if (method == "GET" && path == "/")
                {
                    await Respond(s, 200, "text/html; charset=utf-8", Page());
                }
                else if (method == "GET" && path == "/list")
                {
                    var items = Shelf().Where(File.Exists).Select((p, i) =>
                        $"{{\"i\":{i},\"name\":{System.Text.Json.JsonSerializer.Serialize(Path.GetFileName(p))},\"size\":{new FileInfo(p).Length}}}");
                    await Respond(s, 200, "application/json", "[" + string.Join(",", items) + "]");
                }
                else if (method == "GET" && path == "/f")
                {
                    var list = Shelf().Where(File.Exists).ToList();
                    if (!int.TryParse(query["i"], out int i) || i < 0 || i >= list.Count) { await Respond(s, 404, "text/plain", "Not found"); return; }
                    var fi = new FileInfo(list[i]);
                    var hdr = $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {fi.Length}\r\n" +
                              $"Content-Disposition: attachment; filename*=UTF-8''{Uri.EscapeDataString(fi.Name)}\r\nConnection: close\r\n\r\n";
                    var hb = Encoding.ASCII.GetBytes(hdr);
                    await s.WriteAsync(hb);
                    using var fs = fi.OpenRead();
                    await fs.CopyToAsync(s);
                }
                else if (method == "POST" && path == "/upload")
                {
                    var name = SafeName(query["name"] ?? "photo.jpg");
                    Directory.CreateDirectory(SaveFolder);
                    var dest = Unique(Path.Combine(SaveFolder, name));
                    using (var fs = File.Create(dest))
                    {
                        var buf = new byte[81920];
                        long left = length;
                        while (left > 0)
                        {
                            int r = await s.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, left)));
                            if (r <= 0) break;
                            await fs.WriteAsync(buf.AsMemory(0, r));
                            left -= r;
                        }
                    }
                    FileReceived?.Invoke(dest);
                    await Respond(s, 200, "text/plain", "ok");
                }
                else if (method == "POST" && path == "/text")
                {
                    var buf = new byte[Math.Min(length, 1_000_000)];
                    int read = 0;
                    while (read < buf.Length)
                    {
                        int r = await s.ReadAsync(buf.AsMemory(read, buf.Length - read));
                        if (r <= 0) break;
                        read += r;
                    }
                    var text = Encoding.UTF8.GetString(buf, 0, read);
                    if (text.Trim().Length > 0) TextReceived?.Invoke(text);
                    await Respond(s, 200, "text/plain", "ok");
                }
                else await Respond(s, 404, "text/plain", "Not found");
            }
            catch { /* phone went away */ }
        }
    }

    private static string SafeName(string n)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
        return n.Length == 0 ? "file" : n.Length > 120 ? n[..120] : n;
    }

    private static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path); var name = Path.GetFileNameWithoutExtension(path); var ext = Path.GetExtension(path);
        for (int i = 2; ; i++) { var p = Path.Combine(dir, $"{name} ({i}){ext}"); if (!File.Exists(p)) return p; }
    }

    private static async Task Respond(Stream s, int code, string type, string body)
    {
        var b = Encoding.UTF8.GetBytes(body);
        var status = code switch { 200 => "OK", 403 => "Forbidden", _ => "Not Found" };
        var h = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {status}\r\nContent-Type: {type}\r\nContent-Length: {b.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        await s.WriteAsync(h);
        await s.WriteAsync(b);
    }

    private string Page() => """
<!doctype html><html><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
<meta name="apple-mobile-web-app-capable" content="yes"><meta name="mobile-web-app-capable" content="yes">
<meta name="apple-mobile-web-app-status-bar-style" content="black-translucent"><meta name="apple-mobile-web-app-title" content="Isle">
<meta name="theme-color" content="#000000">
<link rel="apple-touch-icon" href="/icon.png"><link rel="icon" href="/icon.png">
<link rel="manifest" id="mf">
<title>Isle</title><style>
*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
body{margin:0;background:#000;color:#f5f5f7;font:16px -apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif;
 padding:calc(env(safe-area-inset-top) + 18px) 18px calc(env(safe-area-inset-bottom) + 24px)}
.top{display:flex;align-items:center;gap:12px;margin:0 0 22px}
.pill{width:118px;height:34px;border-radius:17px;background:#000;border:1px solid #2c2c2e;display:flex;align-items:center;justify-content:center;gap:7px;font-size:13px;font-weight:600}
.dot{width:8px;height:8px;border-radius:4px;background:#30d158;box-shadow:0 0 8px #30d158}
h1{font-size:28px;margin:0;font-weight:700;letter-spacing:-.4px}
.card{background:#1c1c1e;border-radius:22px;padding:18px;margin-bottom:14px}
.card b{font-size:17px}.dim{color:#8e8e93;font-size:13.5px;margin-top:3px}
button{display:flex;align-items:center;justify-content:center;gap:8px;width:100%;border:0;border-radius:14px;padding:15px;font-size:16px;font-weight:600;
 background:#0a84ff;color:#fff;margin-top:14px}
button.sec{background:#2c2c2e}
button:active{opacity:.7}
textarea{width:100%;min-height:92px;border-radius:14px;border:0;background:#2c2c2e;color:#fff;padding:13px;font:15px inherit;margin-top:12px;resize:vertical}
.f{display:flex;justify-content:space-between;align-items:center;padding:12px 0;border-bottom:1px solid #2c2c2e;gap:10px}
.f:last-child{border-bottom:0}.f span{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.f a{color:#0a84ff;text-decoration:none;font-weight:600;flex:none}
#st{margin-top:10px}.bar{height:4px;border-radius:2px;background:#2c2c2e;margin-top:10px;overflow:hidden;display:none}
.bar i{display:block;height:100%;width:0;background:#0a84ff;transition:width .2s}
.tip{color:#8e8e93;font-size:12.5px;text-align:center;margin-top:18px;line-height:1.5}
</style></head><body>
<div class="top"><h1>Isle</h1><div style="flex:1"></div><div class="pill"><span class="dot"></span>connected</div></div>
<div class="card"><b>Send to the PC</b><div class="dim">Photos and files land on the island's Shelf</div>
<input id="file" type="file" multiple hidden><button onclick="file.click()">📷 Choose photos or files</button>
<div class="bar" id="bar"><i id="prog"></i></div><div id="st" class="dim"></div></div>
<div class="card"><b>Send text</b><div class="dim">Lands on the PC's clipboard — paste it anywhere</div>
<textarea id="t" placeholder="Paste or type…"></textarea><button class="sec" onclick="sendText()">Send text</button></div>
<div class="card"><b>From the PC's Shelf</b><div id="list" class="dim">Loading…</div></div>
<div class="tip">Tip: Share → <b>Add to Home Screen</b> — Isle then opens like an app.</div>
<script>
const k=new URLSearchParams(location.search).get('k');
mf.href='/manifest.json?k='+k;
function up(f){return new Promise(res=>{const x=new XMLHttpRequest();x.open('POST','/upload?k='+k+'&name='+encodeURIComponent(f.name));
 x.upload.onprogress=e=>{if(e.lengthComputable)prog.style.width=(e.loaded/e.total*100)+'%'};x.onload=()=>res(x.status==200);x.onerror=()=>res(false);x.send(f);});}
file.onchange=async()=>{bar.style.display='block';for(const f of file.files){st.textContent='Sending '+f.name+'…';prog.style.width='0';
 const ok=await up(f);st.textContent=ok?'✓ '+f.name+' is on the Shelf':'✗ '+f.name+' — try again';}file.value='';setTimeout(()=>bar.style.display='none',800);};
async function sendText(){if(!t.value.trim())return;const r=await fetch('/text?k='+k,{method:'POST',body:t.value});
 if(r.ok){t.value='';t.placeholder='✓ On the PC clipboard';}}
async function load(){try{const r=await fetch('/list?k='+k);const a=await r.json();
 list.innerHTML=a.length?a.map(x=>`<div class="f"><span>${x.name}</span><a href="/f?k=${k}&i=${x.i}">Save</a></div>`).join(''):'The Shelf is empty';}catch(e){}}
load();setInterval(load,5000);
</script></body></html>
""";
}
