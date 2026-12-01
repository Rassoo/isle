using NAudio.Dsp;
using NAudio.Wave;

namespace Isle.Services;

/// <summary>
/// Listens to what the speakers play (WASAPI loopback) and turns it into a few frequency bands:
/// low frequencies on the left, high on the right. Used for the "liquid edge" of the island.
/// </summary>
public sealed class SpectrumService : IDisposable
{
    public const int Bands = 26;
    private const int N = 2048, M = 11;

    private WasapiLoopbackCapture _cap;
    private readonly float[] _buf = new float[N];
    private int _fill;
    private readonly float[] _bands = new float[Bands];
    private readonly Complex[] _fft = new Complex[N];
    private double _peakDb = -40, _loudPeak = -30, _bassAvg = 1e-6;
    private float _energy, _beat;

    /// <summary>How loud the music is right now compared with the last few seconds, 0..1.</summary>
    public float Energy { get { lock (_lock) return _energy; } }

    /// <summary>A kick / bass hit, 0..1 — jumps on the beat and falls quickly.</summary>
    public float Beat { get { lock (_lock) return _beat; } }
    private readonly object _lock = new();

    public bool Running => _cap != null;

    private string _deviceId;
    private volatile bool _died;

    private readonly object _life = new();     // start / stop / follow can come from the UI and a background check

    public void Start()
    {
        lock (_life) StartCore();
    }

    private void StartCore()
    {
        if (_cap != null) return;
        try
        {
            using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            var dev = TargetDevice(en);
            _deviceId = dev?.ID;
            Format = null;
            _meter = dev;
            _died = false;
            var cap = dev != null ? new WasapiLoopbackCapture(dev) : new WasapiLoopbackCapture();
            cap.DataAvailable += OnData;
            // only this capture's own stop counts: an old one stopping late must not kill the new one
            cap.RecordingStopped += (_, e) => { if (e.Exception != null) LastError = e.Exception.Message; if (ReferenceEquals(cap, _cap)) _died = true; };
            Format = null; Packets = 0;
            StartInfo = $"{dev?.FriendlyName}: {cap.WaveFormat.Encoding} {cap.WaveFormat.SampleRate} Hz {cap.WaveFormat.BitsPerSample}-bit ×{cap.WaveFormat.Channels}";
            _cap = cap;
            _lastData = DateTime.Now;
            _started = DateTime.Now;
            cap.StartRecording();
        }
        catch (Exception ex) { _cap = null; LastError = ex.Message; }
    }

    public string LastError { get; private set; }
    public string StartInfo { get; private set; }
    public int Packets { get; private set; }
    public string DeviceName { get; private set; }
    public int Frames { get; private set; }
    private DateTime _lastData = DateTime.Now, _started = DateTime.Now;

    /// <summary>
    /// The output the music actually plays on: the default one, unless something is audible only on another output
    /// (Spotify set to headphones while Windows' default is the monitor, for example).
    /// </summary>
    private NAudio.CoreAudioApi.MMDevice TargetDevice(NAudio.CoreAudioApi.MMDeviceEnumerator en)
    {
        NAudio.CoreAudioApi.MMDevice def = null;
        try { def = en.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia); } catch { }
        try
        {
            if (def != null && Audible(def)) { DeviceName = def.FriendlyName; return def; }
            foreach (var d in en.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active))
                if (d.ID != def?.ID && Audible(d)) { DeviceName = d.FriendlyName; return d; }
        }
        catch { }
        DeviceName = def?.FriendlyName;
        return def;
    }

    private static bool Audible(NAudio.CoreAudioApi.MMDevice d)
    {
        try
        {
            if (d.AudioMeterInformation.MasterPeakValue > 0.001f) return true;
            var ss = d.AudioSessionManager.Sessions;
            for (int i = 0; i < ss.Count; i++)
                if (!ss[i].SimpleAudioVolume.Mute && ss[i].AudioMeterInformation.MasterPeakValue > 0.001f) return true;
        }
        catch { }
        return false;
    }

    private static string DefaultId()
    {
        try
        {
            using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            return en.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia).ID;
        }
        catch { return null; }
    }

    /// <summary>
    /// Call every few seconds while music plays: follows a switch between speakers and headphones, music playing on
    /// another output, and a capture that silently stopped delivering sound (otherwise the waves would freeze).
    /// </summary>
    public void FollowDefaultDevice()
    {
        lock (_life) FollowCore();
    }

    private void FollowCore()
    {
        if (_cap == null) return;
        bool stale = (DateTime.Now - _lastData).TotalSeconds > 3 && (DateTime.Now - _started).TotalSeconds > 3;
        string target = null;
        if (stale || _died || DefaultId() != _deviceId)
        {
            try { using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator(); target = TargetDevice(en)?.ID; } catch { }
        }
        // no sound on this output for a while: the check above already looked for the output the music really plays on
        if (_died || (target != null && target != _deviceId))
        {
            Restarts++;
            StopCore(); StartCore();
        }
    }

    public int Restarts { get; private set; }

    public void Stop()
    {
        lock (_life) StopCore();
    }

    private void StopCore()
    {
        var c = _cap;
        _cap = null;
        if (c == null) return;
        try { c.DataAvailable -= OnData; c.StopRecording(); c.Dispose(); } catch { }
        lock (_lock) { Array.Clear(_bands); _energy = _beat = 0; }
    }

    /// <summary>Copy of the latest band levels, 0..1.</summary>
    public float[] Read()
    {
        lock (_lock) return (float[])_bands.Clone();
    }

    public string Format { get; private set; }

    private void OnData(object sender, WaveInEventArgs e)
    {
        if (!ReferenceEquals(sender, _cap)) return;
        Packets++;
        var fmt = _cap?.WaveFormat;
        if (fmt == null || e.BytesRecorded <= 0) return;
        _lastData = DateTime.Now;
        // the output's own mix format: usually 32-bit float, but audio interfaces (Focusrite and co.) often give 24- or 32-bit integers
        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat
                       || (fmt is WaveFormatExtensible x && x.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));
        int bytes = fmt.BitsPerSample / 8;
        Format ??= $"{fmt.SampleRate} Hz {fmt.BitsPerSample}-bit {(isFloat ? "float" : "int")} ×{fmt.Channels}";
        if (bytes is not (2 or 3 or 4)) return;
        int ch = Math.Max(1, fmt.Channels);
        int frames = e.BytesRecorded / (bytes * ch);
        var buf = e.Buffer;
        for (int i = 0; i < frames; i++)
        {
            float sum = 0;
            for (int c = 0; c < ch; c++)
            {
                int o = (i * ch + c) * bytes;
                sum += bytes switch
                {
                    4 when isFloat => BitConverter.ToSingle(buf, o),
                    4 => BitConverter.ToInt32(buf, o) / 2147483648f,
                    3 => ((buf[o] << 8 | buf[o + 1] << 16 | buf[o + 2] << 24) >> 8) / 8388608f,
                    _ => BitConverter.ToInt16(buf, o) / 32768f,
                };
            }
            _buf[_fill++] = sum / ch;
            if (_fill == N) { Analyze(fmt.SampleRate); _fill = N / 2; Array.Copy(_buf, N / 2, _buf, 0, N / 2); }
        }
    }

    private void Analyze(int rate)
    {
        Frames++;
        // loudness of the newest half of the window, against a slowly falling recent peak
        double sq = 0;
        for (int i = N / 2; i < N; i++) sq += _buf[i] * _buf[i];
        double rmsDb = 10 * Math.Log10(sq / (N / 2) + 1e-12);
        _loudPeak = rmsDb > _loudPeak ? rmsDb : _loudPeak - 0.035;
        _loudPeak = Math.Max(_loudPeak, -60);
        float energy = (float)Math.Clamp((rmsDb - (_loudPeak - 22)) / 22, 0, 1);

        for (int i = 0; i < N; i++)
        {
            _fft[i].X = (float)(_buf[i] * FastFourierTransform.HannWindow(i, N));
            _fft[i].Y = 0;
        }
        FastFourierTransform.FFT(true, M, _fft);

        var db = new double[Bands];
        double lo = 40, hi = Math.Min(14000, rate / 2.0 - 100), maxDb = -200;
        for (int b = 0; b < Bands; b++)
        {
            double f0 = lo * Math.Pow(hi / lo, b / (double)Bands), f1 = lo * Math.Pow(hi / lo, (b + 1) / (double)Bands);
            int i0 = Math.Max(1, (int)(f0 * N / rate)), i1 = Math.Max(i0 + 1, (int)(f1 * N / rate));
            double m = 0;
            for (int i = i0; i < i1 && i < N / 2; i++)
                m = Math.Max(m, Math.Sqrt(_fft[i].X * _fft[i].X + _fft[i].Y * _fft[i].Y));
            db[b] = 20 * Math.Log10(m + 1e-9);
            maxDb = Math.Max(maxDb, db[b]);
        }

        // bass hits: low bands well above their recent average
        double bass = 0;
        for (int b = 0; b < 5; b++) bass += Math.Pow(10, db[b] / 10);
        double beat = Math.Clamp((bass / (_bassAvg + 1e-12) - 1.35) / 1.6, 0, 1);
        _bassAvg = _bassAvg * 0.94 + bass * 0.06;

        // the scale follows the loudest moment of the last seconds slowly, so quiet parts stay low and drops hit hard
        _peakDb = maxDb > _peakDb ? maxDb : _peakDb - 0.03;
        _peakDb = Math.Max(_peakDb, -75);
        lock (_lock)
        {
            for (int b = 0; b < Bands; b++)
                _bands[b] = (float)Math.Clamp((db[b] - (_peakDb - 36)) / 36, 0, 1);
            _energy = energy;
            _beat = Math.Max((float)beat, _beat * 0.6f);
        }
    }

    // ---- fallback: when the output gives no loopback stream at all (some USB audio interfaces), follow its level meter ----

    private NAudio.CoreAudioApi.MMDevice _meter;
    private double _mAvg = 1e-4, _mPeakDb = -30;
    private readonly float[] _mBands = new float[Bands];
    private readonly Random _rng = new();
    private double _mLast;
    public float LastPeak { get; private set; }

    /// <summary>True when the loopback stream has been silent for a while although it runs: use the meter instead.</summary>
    public bool UsingMeter => _cap != null && Format == null && (DateTime.Now - _started).TotalSeconds > 1.5;

    /// <summary>Call ~30 times a second from the UI when UsingMeter: turns the output's peak level into bands, energy and beat.</summary>
    public void PollMeter()
    {
        float peak;
        try { peak = _meter?.AudioMeterInformation.MasterPeakValue ?? 0; } catch { peak = 0; }
        LastPeak = Math.Max(peak, LastPeak * 0.98f);
        double db = 20 * Math.Log10(peak + 1e-6);
        _mPeakDb = db > _mPeakDb ? db : _mPeakDb - 0.05;
        _mPeakDb = Math.Max(_mPeakDb, -50);
        float energy = (float)Math.Clamp((db - (_mPeakDb - 24)) / 24, 0, 1);
        double beat = Math.Clamp((peak / (_mAvg + 1e-6) - 1.25) / 1.2, 0, 1);
        _mAvg = _mAvg * 0.93 + peak * 0.07;
        bool rising = peak > _mLast * 1.08;
        _mLast = peak;
        lock (_lock)
        {
            for (int b = 0; b < Bands; b++)
            {
                // low bands carry the hits, highs shimmer: a plausible spectrum shaped by the real level
                double tilt = 1.0 - 0.45 * b / (Bands - 1);
                double target = energy * tilt * (0.55 + 0.45 * _rng.NextDouble()) + beat * Math.Exp(-b / 5.0) * 0.6;
                if (!rising) target *= 0.92;
                _mBands[b] += (float)((target - _mBands[b]) * 0.5);
                _bands[b] = Math.Clamp(_mBands[b], 0, 1);
            }
            _energy = energy;
            _beat = Math.Max((float)beat, _beat * 0.6f);
        }
    }

    public void Dispose() => Stop();
}
