using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Isle.Services;

/// <summary>
/// Song recognition through Shazam's song database, free and without a key: the sound is turned into Shazam's
/// fingerprint ("signature") right here, and only that fingerprint is sent — never the sound itself.
/// Not an official API: Shazam may change or block it, so <see cref="SongService"/> falls back to AudD.
/// The signature format follows the open-source shazamio-core / ShazamIO projects (MIT).
/// </summary>
public static class ShazamService
{
    // ---------------------------------------------------------------- the fingerprint (16 kHz mono)

    private const int Rate = 16000, FrameLen = 2048, Hop = 128, Bins = FrameLen / 2 + 1, History = 256;
    private const int PeakLag = 45, RefLag = 48, FirstBin = 10, LastBin = 1014;
    private const float MinPower = 1f / 64f;
    private static readonly int[] FreqNeighbours = { 2, 3, 6, 9 };
    private static readonly int[] TimeNeighbours = { 4, 7, 14, 21, 28, 35, 42 };
    private static readonly int[] SpreadBack = { 1, 3, 6 };

    public readonly record struct Peak(uint Frame, ushort Magnitude, ushort RefinedBin);

    /// <summary>Spectrogram peaks by band (0: 250–520 Hz, 1: 520–1450, 2: 1450–3500, 3: 3500–5500).</summary>
    public static List<Peak>[] Peaks(short[] samples)
    {
        var bands = new List<Peak>[4];
        for (int i = 0; i < 4; i++) bands[i] = new List<Peak>();

        var window = new float[FrameLen];
        for (int i = 0; i < FrameLen; i++) { double v = Math.Sin(Math.PI * (i + 1) / (FrameLen + 1)); window[i] = (float)(v * v); }

        var power = new float[History][];
        var spread = new float[History][];
        for (int i = 0; i < History; i++) { power[i] = new float[Bins]; spread[i] = new float[Bins]; }
        int count = 0;
        int Slot(int lag) => (count + History - 1 - lag) % History;

        var ring = new short[FrameLen];
        var re = new double[FrameLen];
        var im = new double[FrameLen];
        var p = new float[Bins];
        var sp = new float[Bins];

        for (int h = 0; h + Hop <= samples.Length; h += Hop)
        {
            Array.Copy(ring, Hop, ring, 0, FrameLen - Hop);
            Array.Copy(samples, h, ring, FrameLen - Hop, Hop);

            for (int i = 0; i < FrameLen; i++) { re[i] = ring[i] * window[i]; im[i] = 0; }
            Fft(re, im);
            for (int b = 0; b < Bins; b++) p[b] = (float)Math.Max((re[b] * re[b] + im[b] * im[b]) / 131072.0, 1e-10);

            Array.Copy(p, sp, Bins);
            for (int b = 0; b + 2 < Bins; b++) sp[b] = Math.Max(p[b], Math.Max(p[b + 1], p[b + 2]));

            count++;
            foreach (var lag in SpreadBack)
            {
                var e = spread[Slot(lag)];
                for (int b = 0; b < Bins; b++) if (sp[b] > e[b]) e[b] = sp[b];
            }
            int now = Slot(0);
            Array.Copy(p, power[now], Bins);
            Array.Copy(sp, spread[now], Bins);

            if (count > PeakLag) PickPeaks();
        }
        return bands;

        void PickPeaks()
        {
            uint frame = (uint)(count - 1 - PeakLag);
            var cand = power[Slot(PeakLag)];
            var refr = spread[Slot(RefLag)];
            var times = new float[TimeNeighbours.Length * 2][];
            for (int i = 0; i < TimeNeighbours.Length; i++)
            {
                times[i * 2] = spread[Slot(RefLag - TimeNeighbours[i])];
                times[i * 2 + 1] = spread[Slot(RefLag + TimeNeighbours[i])];
            }
            for (int bin = FirstBin; bin <= LastBin; bin++)
            {
                float pw = cand[bin];
                int below = bin - 1;
                if (pw < MinPower || pw < refr[below]) continue;
                bool ok = true;
                foreach (var d in FreqNeighbours) if (!(pw > refr[below - d] && pw > refr[below + d])) { ok = false; break; }
                if (!ok) continue;
                foreach (var t in times) if (!(pw > t[below])) { ok = false; break; }
                if (!ok) continue;

                float mag = LogMag(pw);
                float lo = LogMag(cand[bin - 1]), hi = LogMag(cand[bin + 1]);
                float curv = mag * 2 - lo - hi;
                float offset = curv == 0 ? 0 : (hi - lo) * 32f / curv;
                if (float.IsNaN(offset)) offset = 0;
                ushort refined = (ushort)(bin * 64 + (int)Math.Clamp(offset, -1e6f, 1e6f));
                uint hz = refined * 125u / 1024u;
                int band = hz >= 250 && hz <= 519 ? 0 : hz >= 520 && hz <= 1449 ? 1 : hz >= 1450 && hz <= 3499 ? 2 : hz >= 3500 && hz <= 5500 ? 3 : -1;
                if (band < 0) continue;
                bands[band].Add(new Peak(frame, (ushort)mag, refined));
            }
        }
    }

    private static float LogMag(float power) => Math.Max(MathF.Log(power), 1f / 64f) * 1477.3f + 6144f;

    private static void Fft(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len, wr = Math.Cos(ang), wi = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = a + len / 2;
                    double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - tr; im[b] = im[a] - ti;
                    re[a] += tr; im[a] += ti;
                    double ncr = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = ncr;
                }
            }
        }
    }

    /// <summary>The fingerprint as Shazam's "data:audio/vnd.shazam.sig;base64,…" URI.</summary>
    public static string SignatureUri(short[] samples) => "data:audio/vnd.shazam.sig;base64," + Convert.ToBase64String(Encode(Peaks(samples), samples.Length));

    public static byte[] Encode(List<Peak>[] bands, int sampleCount)
    {
        var body = new List<byte>();
        for (int band = 0; band < 4; band++)
        {
            if (bands[band].Count == 0) continue;
            var enc = new List<byte>();
            uint prev = 0;
            foreach (var pk in bands[band])
            {
                uint delta = pk.Frame - prev;
                if (delta >= 0xFF) { enc.Add(0xFF); enc.AddRange(BitConverter.GetBytes(pk.Frame)); delta = 0; }
                enc.Add((byte)delta);
                enc.AddRange(BitConverter.GetBytes(pk.Magnitude));
                enc.AddRange(BitConverter.GetBytes(pk.RefinedBin));
                prev = pk.Frame;
            }
            body.AddRange(BitConverter.GetBytes(0x60030040u + (uint)band));
            body.AddRange(BitConverter.GetBytes((uint)enc.Count));
            body.AddRange(enc);
            while (body.Count % 4 != 0) body.Add(0);
        }
        uint bodyLen = (uint)(body.Count + 8);
        uint padded = (uint)sampleCount + Rate * 24 / 100;
        uint[] words = { 0xCAFE2580, 0, bodyLen, 0x94119C00, 0, 0, 0, 3u << 27, 0, 0, padded, 0x007C0000, 0x40000000, bodyLen };
        var sig = new List<byte>(56 + body.Count);
        foreach (var w in words) sig.AddRange(BitConverter.GetBytes(w));
        sig.AddRange(body);
        var arr = sig.ToArray();
        var crc = Crc32(arr, 8);
        BitConverter.GetBytes(crc).CopyTo(arr, 4);
        return arr;
    }

    private static uint[] _crc;
    private static uint Crc32(byte[] data, int from)
    {
        if (_crc == null)
        {
            var t = new uint[256];
            for (uint i = 0; i < 256; i++) { uint c = i; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1; t[i] = c; }
            _crc = t;
        }
        uint crc = 0xFFFFFFFF;
        for (int i = from; i < data.Length; i++) crc = _crc[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    // ---------------------------------------------------------------- the request

    private static readonly HttpClient Http = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate })
    { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>Asks Shazam. (null, null) = Shazam doesn't know it; (null, error) = Shazam couldn't be asked.</summary>
    public static async Task<(SongMatch Match, string Error)> RecognizeAsync(short[] samples, CancellationToken ct = default)
    {
        string uri;
        try { uri = await Task.Run(() => SignatureUri(samples), ct); }
        catch (Exception ex) { return (null, "signature: " + ex.Message); }

        string tz = "Europe/Paris";
        try { if (TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana)) tz = iana; } catch { }
        var payload = JsonSerializer.Serialize(new
        {
            timezone = tz,
            signature = new { uri, samplems = (int)(samples.Length / (float)Rate * 1000f) },
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            context = new { },
            geolocation = new { }
        });
        var url = $"https://amp.shazam.com/discovery/v5/en-US/GB/iphone/-/tag/{Guid.NewGuid().ToString().ToUpperInvariant()}/{Guid.NewGuid().ToString().ToUpperInvariant()}" +
                  "?sync=true&webv3=true&sampling=true&connected=&shazamapiversion=v3&sharehub=true&hubv5minorversion=v5.1&hidelb=true&video=v3";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            req.Headers.TryAddWithoutValidation("X-Shazam-Platform", "IPHONE");
            req.Headers.TryAddWithoutValidation("X-Shazam-AppVersion", "14.1.0");
            req.Headers.TryAddWithoutValidation("Accept", "*/*");
            req.Headers.TryAddWithoutValidation("Accept-Language", "en-US");
            req.Headers.TryAddWithoutValidation("User-Agent", "Dalvik/2.1.0 (Linux; U; Android 6.0.1; SM-G920F Build/MMB29K)");
            using var resp = await Http.SendAsync(req, ct);
            var json = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) return (null, $"Shazam {(int)resp.StatusCode}");
            return (Parse(json), null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { return (null, ex.Message); }
    }

    private static SongMatch Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("track", out var t) || t.ValueKind != JsonValueKind.Object) return null;
        string S(JsonElement e, string p) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        string cover = null, apple = null, spotify = null, album = null;
        if (t.TryGetProperty("images", out var img)) cover = S(img, "coverarthq") ?? S(img, "coverart");
        if (t.TryGetProperty("hub", out var hub))
        {
            try
            {
                if (hub.TryGetProperty("options", out var opts) && opts.GetArrayLength() > 0 &&
                    opts[0].TryGetProperty("actions", out var acts) && acts.GetArrayLength() > 0)
                {
                    var a = S(acts[0], "uri");
                    if (a != null && a.StartsWith("http")) apple = a.Split('?')[0];
                }
                if (hub.TryGetProperty("providers", out var provs))
                    foreach (var pv in provs.EnumerateArray())
                        if (S(pv, "type") == "SPOTIFY" && pv.TryGetProperty("actions", out var pa) && pa.GetArrayLength() > 0)
                        {
                            var u = S(pa[0], "uri");
                            if (u != null && u.StartsWith("spotify:search:")) spotify = "https://open.spotify.com/search/" + u["spotify:search:".Length..];
                            else if (u != null) spotify = u;
                        }
            }
            catch { }
        }
        if (t.TryGetProperty("sections", out var secs) && secs.ValueKind == JsonValueKind.Array)
            foreach (var s in secs.EnumerateArray())
                if (s.TryGetProperty("metadata", out var md) && md.ValueKind == JsonValueKind.Array)
                    foreach (var m in md.EnumerateArray())
                        if (S(m, "title") == "Album") album = S(m, "text");
        var key = t.TryGetProperty("key", out var k) ? k.ToString() : null;
        var link = S(t, "url") ?? (key != null ? "https://www.shazam.com/track/" + key : null);
        return new SongMatch(S(t, "title"), S(t, "subtitle"), album, link, spotify, apple, cover);
    }
}
