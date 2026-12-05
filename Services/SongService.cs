using System.Net.Http;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Isle.Services;

public sealed record SongMatch(string Title, string Artist, string Album, string Link, string Spotify, string Apple, string CoverUrl);

/// <summary>
/// "What's this song?": listens for ~10 seconds — to what the PC plays, or the room through the microphone — then asks
/// Shazam (free, no key). If Shazam can't be reached or doesn't know it and you've added an AudD key, AudD is asked too.
/// </summary>
public static class SongService
{
    public static async Task<(SongMatch Match, string Error)> RecognizeAsync(string auddToken, bool fromMic, string micId, Action<float> level, CancellationToken ct = default)
    {
        short[] pcm;
        try { pcm = await Task.Run(() => Capture(fromMic, micId, TimeSpan.FromSeconds(10), level), ct); }
        catch (Exception ex) { return (null, "capture: " + ex.Message); }
        if (pcm.Length < 16000 * 3 || pcm.Max(v => Math.Abs((int)v)) < 300) return (null, "silent");

        var (match, err) = await ShazamService.RecognizeAsync(pcm, ct);
        if (match != null) return (match, null);
        if (err != null) IslandWindow.DebugLog("song: shazam " + err);

        if (!string.IsNullOrWhiteSpace(auddToken))
        {
            var (m2, e2) = await AudDAsync(auddToken, Wav(pcm), ct);
            if (m2 != null || e2 == null) return (m2, null);
            return (null, e2);
        }
        return (null, err);   // err null = nobody knows the song
    }

    private static async Task<(SongMatch Match, string Error)> AudDAsync(string token, byte[] wav, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            using var form = new MultipartFormDataContent
            {
                { new StringContent(token.Trim()), "api_token" },
                { new StringContent("spotify,apple_music"), "return" },
                { new ByteArrayContent(wav), "file", "sample.wav" }
            };
            using var resp = await http.PostAsync("https://api.audd.io/", form, ct);
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("status", out var st) && st.GetString() != "success")
            {
                var msg = root.TryGetProperty("error", out var er) && er.TryGetProperty("error_message", out var em) ? em.GetString() : "error";
                return (null, msg);
            }
            if (!root.TryGetProperty("result", out var r) || r.ValueKind != JsonValueKind.Object) return (null, null);   // nothing found
            string S(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            string spotify = null, apple = null, cover = null;
            if (r.TryGetProperty("spotify", out var sp) && sp.ValueKind == JsonValueKind.Object)
            {
                if (sp.TryGetProperty("external_urls", out var eu)) spotify = S(eu, "spotify");
                if (sp.TryGetProperty("album", out var al) && al.TryGetProperty("images", out var im) && im.ValueKind == JsonValueKind.Array && im.GetArrayLength() > 0)
                    cover = S(im[0], "url");
            }
            if (r.TryGetProperty("apple_music", out var am) && am.ValueKind == JsonValueKind.Object)
            {
                apple = S(am, "url");
                if (cover == null && am.TryGetProperty("artwork", out var aw))
                    cover = S(aw, "url")?.Replace("{w}", "300").Replace("{h}", "300");
            }
            return (new SongMatch(S(r, "title"), S(r, "artist"), S(r, "album"), S(r, "song_link"), spotify, apple, cover), null);
        }
        catch (Exception ex) { return (null, ex.Message); }
    }

    /// <summary>A few seconds of sound, 16 kHz mono.</summary>
    private static short[] Capture(bool fromMic, string micId, TimeSpan length, Action<float> level)
    {
        var en = new MMDeviceEnumerator();
        WasapiCapture cap;
        if (fromMic)
        {
            MMDevice dev = null;
            if (!string.IsNullOrEmpty(micId)) try { dev = en.GetDevice(micId); } catch { }
            dev ??= en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            cap = new WasapiCapture(dev);
        }
        else cap = new WasapiLoopbackCapture(en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia));
        var samples = new List<float>();
        double pos = 0;
        var done = new ManualResetEventSlim();
        var f = cap.WaveFormat;
        int ch = f.Channels, bp = f.BitsPerSample / 8, frame = ch * bp;
        bool isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat || (f.Encoding == WaveFormatEncoding.Extensible && f.BitsPerSample == 32);
        double step = f.SampleRate / 16000.0;
        var start = DateTime.Now;
        cap.DataAvailable += (_, e) =>
        {
            int frames = e.BytesRecorded / frame;
            float peak = 0;
            var mono = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                float v = 0;
                for (int c = 0; c < ch; c++)
                {
                    int o = i * frame + c * bp;
                    v += isFloat ? BitConverter.ToSingle(e.Buffer, o) : bp == 2 ? BitConverter.ToInt16(e.Buffer, o) / 32768f : 0;
                }
                mono[i] = v / ch;
                peak = Math.Max(peak, Math.Abs(mono[i]));
            }
            // average each 1/16000 s (a gentle low-pass, so high notes don't fold into the fingerprint)
            while (pos + step <= frames)
            {
                int a0 = (int)pos, a1 = Math.Max(a0 + 1, (int)(pos + step));
                float sum = 0; for (int k = a0; k < a1; k++) sum += mono[k];
                samples.Add(sum / (a1 - a0)); pos += step;
            }
            pos -= frames;
            level?.Invoke(Math.Min(1f, peak * 2f));
            if (DateTime.Now - start > length) done.Set();
        };
        cap.StartRecording();
        // loopback sends nothing while the PC is silent: give up after the time anyway
        done.Wait(length + TimeSpan.FromSeconds(1));
        try { cap.StopRecording(); } catch { }
        cap.Dispose();
        // normalise quiet captures (a distant room) so the fingerprint has something to hold on to
        float max = samples.Count == 0 ? 0 : samples.Max(Math.Abs);
        float gain = max > 0.001f ? Math.Min(0.9f / max, 8f) : 1f;
        return samples.Select(v => (short)Math.Clamp(v * gain * 32767f, -32768f, 32767f)).ToArray();
    }

    private static byte[] Wav(short[] samples)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        int bytes = samples.Length * 2;
        w.Write("RIFF"u8.ToArray()); w.Write(36 + bytes); w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(16000); w.Write(32000); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8.ToArray()); w.Write(bytes);
        foreach (var v in samples) w.Write(v);
        w.Flush();
        return ms.ToArray();
    }
}
