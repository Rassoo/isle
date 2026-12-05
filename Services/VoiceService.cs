using System.Net.Http;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Whisper.net;

namespace Isle.Services;

/// <summary>
/// Isle's ears. Listens to a microphone until you stop talking, then turns what you said into text with Whisper —
/// on this PC, offline, in English, Ukrainian, Russian, French and ~90 other languages. The speech model (a single
/// file) is downloaded once, the first time it's needed.
/// </summary>
public sealed class VoiceService : IDisposable
{
    public const int Rate = 16000;

    /// <summary>"base" (fast, 142 MB) or "small" (more accurate, 466 MB).</summary>
    public string Model { get; set; } = "base";
    /// <summary>"auto" or a two-letter language ("uk", "en"…).</summary>
    public string Language { get; set; } = "auto";

    public static string ModelFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Isle", "models");
    public string ModelPath => Path.Combine(ModelFolder, $"ggml-{Model}.bin");
    public bool ModelReady => File.Exists(ModelPath) && new FileInfo(ModelPath).Length > 50_000_000;

    private WhisperFactory _factory;
    private string _factoryFor;
    private DateTime _lastUse;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Downloads the speech model if it isn't here yet; progress 0..1.</summary>
    public async Task<bool> EnsureModelAsync(Action<double> progress, CancellationToken ct = default)
    {
        if (ModelReady) return true;
        Directory.CreateDirectory(ModelFolder);
        var tmp = ModelPath + ".part";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Isle");
            var url = $"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-{Model}.bin";
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? 0, got = 0;
            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = File.Create(tmp))
            {
                var buf = new byte[1 << 16];
                int n; double last = -1;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    got += n;
                    if (total > 0)
                    {
                        double p = got / (double)total;
                        if (p - last > 0.01) { last = p; progress?.Invoke(p); }
                    }
                }
            }
            File.Move(tmp, ModelPath, true);
            return ModelReady;
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            return false;
        }
    }

    /// <summary>Speech (16 kHz mono) → text.</summary>
    public Task<string> TranscribeAsync(float[] samples, string prompt = null) =>
        Task.Run(() => TranscribeCoreAsync(samples, prompt));   // the model is heavy: never on the UI thread

    private async Task<string> TranscribeCoreAsync(float[] samples, string prompt)
    {
        if (samples == null || samples.Length < Rate / 4) return "";
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_factory == null || _factoryFor != ModelPath)
            {
                PrepareNativeLibraries();
                _factory?.Dispose();
                _factory = WhisperFactory.FromPath(ModelPath);
                _factoryFor = ModelPath;
            }
            _lastUse = DateTime.Now;
            var b = _factory.CreateBuilder()
                            .WithLanguage(string.IsNullOrEmpty(Language) ? "auto" : Language)
                            .WithThreads(Math.Clamp(Environment.ProcessorCount - 1, 2, 8));
            if (!string.IsNullOrWhiteSpace(prompt)) b = b.WithPrompt(prompt);
            using var processor = b.Build();
            using var wav = Wav(samples);
            var sb = new System.Text.StringBuilder();
            await foreach (var seg in processor.ProcessAsync(wav).ConfigureAwait(false)) sb.Append(seg.Text);
            return Clean(sb.ToString());
        }
        finally { _gate.Release(); }
    }

    private static bool _nativeReady;

    /// <summary>
    /// The one-file release unpacks whisper.dll and ggml*.dll into a temp folder, flat — Whisper.net only looks in
    /// "runtimes\win-x64" folders. Copy them into that layout once and point Whisper.net at it.
    /// </summary>
    private static void PrepareNativeLibraries()
    {
        if (_nativeReady) return;
        _nativeReady = true;
        var exeDir = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(exeDir, "runtimes", "win-x64", "whisper.dll"))) return;   // dev build: already there

        var asm = typeof(VoiceService).Assembly;
        var names = asm.GetManifestResourceNames().Where(n => n.StartsWith("whisper/")).ToList();
        if (names.Count == 0) return;
        var ver = typeof(WhisperFactory).Assembly.GetName().Version?.ToString() ?? "x";
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Isle", "whisper", ver);
        var dst = Path.Combine(root, "runtimes", "win-x64");
        Directory.CreateDirectory(dst);
        foreach (var n in names)
        {
            var to = Path.Combine(dst, n["whisper/".Length..]);
            using var rs = asm.GetManifestResourceStream(n);
            if (rs == null || (File.Exists(to) && new FileInfo(to).Length == rs.Length)) continue;
            try { using var fs = File.Create(to); rs.CopyTo(fs); } catch { }   // in use by another Isle: it's the same file
        }
        Whisper.net.LibraryLoader.RuntimeOptions.LibraryPath = Path.Combine(root, "whisper.dll");
    }

    /// <summary>Diagnostics: transcribes a 16 kHz mono 16-bit WAV with the downloaded model.</summary>
    public static string TestFile(string wav, string model)
    {
        var v = new VoiceService { Model = model };
        if (!v.ModelReady) return "no model at " + v.ModelPath;
        var bytes = File.ReadAllBytes(wav);
        int n = (bytes.Length - 44) / 2;
        var s = new float[n];
        for (int i = 0; i < n; i++) s[i] = BitConverter.ToInt16(bytes, 44 + i * 2) / 32768f;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var text = Task.Run(() => v.TranscribeAsync(s)).GetAwaiter().GetResult();
        return $"{sw.ElapsedMilliseconds} ms: {text}\nlib: {Whisper.net.LibraryLoader.RuntimeOptions.LibraryPath}\nsearch: {AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES")}";
    }

    /// <summary>Lets go of the model's memory (~200–500 MB) when it hasn't been used for a while.</summary>
    public void Trim()
    {
        if (_factory == null || (DateTime.Now - _lastUse).TotalMinutes < 10) return;
        if (!_gate.Wait(0)) return;
        try { _factory?.Dispose(); _factory = null; _factoryFor = null; }
        finally { _gate.Release(); }
    }

    private static string Clean(string t)
    {
        t = (t ?? "").Trim();
        // Whisper's habits when it hears nothing useful
        foreach (var junk in new[] { "[BLANK_AUDIO]", "(silence)", "[Music]", "[MUSIC]", "(music)", "[ Silence ]", "[музыка]", "[Музыка]" })
            t = t.Replace(junk, "", StringComparison.OrdinalIgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(t, @"\s+", " ").Trim();
    }

    private static MemoryStream Wav(float[] s)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        int bytes = s.Length * 2;
        w.Write("RIFF"u8.ToArray()); w.Write(36 + bytes); w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8.ToArray()); w.Write(bytes);
        foreach (var v in s) w.Write((short)Math.Clamp(v * 32767f, -32768f, 32767f));
        w.Flush();
        ms.Position = 0;
        return ms;
    }

    public void Dispose()
    {
        _factory?.Dispose();
        _factory = null;
    }
}

/// <summary>
/// One listening session on a microphone: collects 16 kHz mono sound, reports the level for the pill, and ends by
/// itself after you stop talking (or when told to). Nothing is saved anywhere.
/// </summary>
public sealed class VoiceListener : IDisposable
{
    private readonly WasapiCapture _cap;
    private readonly List<float> _buf = new();
    private readonly object _lock = new();
    private double _pos;                     // resampling position in source frames
    private float _noise = 0.004f;
    private bool _heard;
    private DateTime _lastVoice, _start;
    private readonly TimeSpan _max;

    public event Action<float> Level;        // 0..1, about 30 times a second
    public event Action Ended;               // silence after speech, nothing said, or the time limit
    public bool HeardSpeech => _heard;
    public string DeviceName { get; }

    public VoiceListener(string micId, TimeSpan max)
    {
        var en = new MMDeviceEnumerator();
        MMDevice dev = null;
        if (!string.IsNullOrEmpty(micId)) try { dev = en.GetDevice(micId); } catch { }
        dev ??= en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        DeviceName = dev.FriendlyName;
        _cap = new WasapiCapture(dev) { ShareMode = AudioClientShareMode.Shared };
        _cap.DataAvailable += OnData;
        _max = max;
    }

    public void Start()
    {
        _start = _lastVoice = DateTime.Now;
        _cap.StartRecording();
    }

    public float[] Stop()
    {
        try { _cap.StopRecording(); } catch { }
        lock (_lock) return _buf.ToArray();
    }

    private void OnData(object sender, WaveInEventArgs e)
    {
        var f = _cap.WaveFormat;
        int ch = f.Channels, bytesPer = f.BitsPerSample / 8, frame = ch * bytesPer;
        int frames = e.BytesRecorded / frame;
        if (frames == 0) return;
        bool isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat || (f.Encoding == WaveFormatEncoding.Extensible && f.BitsPerSample == 32);
        double step = f.SampleRate / (double)VoiceService.Rate;
        float peak = 0; double sum = 0;
        var mono = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            float v = 0;
            for (int c = 0; c < ch; c++)
            {
                int o = i * frame + c * bytesPer;
                v += isFloat ? BitConverter.ToSingle(e.Buffer, o)
                     : bytesPer == 2 ? BitConverter.ToInt16(e.Buffer, o) / 32768f
                     : bytesPer == 4 ? BitConverter.ToInt32(e.Buffer, o) / 2147483648f
                     : 0;
            }
            v /= ch;
            mono[i] = v;
            float a = Math.Abs(v); if (a > peak) peak = a;
            sum += v * v;
        }
        lock (_lock)
        {
            // simple resampling to 16 kHz (averaging over each step keeps it clean enough for speech)
            while (_pos < frames)
            {
                int a = (int)_pos, b = Math.Min(frames - 1, (int)(_pos + step));
                float acc = 0; int n = 0;
                for (int k = a; k <= b; k++) { acc += mono[k]; n++; }
                _buf.Add(n > 0 ? acc / n : 0);
                _pos += step;
            }
            _pos -= frames;
        }
        float rms = (float)Math.Sqrt(sum / frames);
        Level?.Invoke(Math.Min(1f, rms * 12f));
        // speaking or not: compared with the room's own noise
        if (!_heard) _noise = _noise * 0.95f + Math.Min(rms, 0.05f) * 0.05f;
        bool voice = rms > Math.Max(0.012f, _noise * 3.2f);
        var now = DateTime.Now;
        if (voice) { _heard = true; _lastVoice = now; }
        bool done = (_heard && (now - _lastVoice).TotalMilliseconds > 1300)
                    || (!_heard && (now - _start).TotalSeconds > 6)
                    || now - _start > _max;
        if (done) { var ev = Ended; Ended = null; ev?.Invoke(); }
    }

    public void Dispose()
    {
        try { _cap.StopRecording(); } catch { }
        _cap.Dispose();
    }
}
