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

    public void Start()
    {
        if (_cap != null) return;
        try
        {
            _deviceId = DefaultId();
            _died = false;
            _cap = new WasapiLoopbackCapture();
            _cap.DataAvailable += OnData;
            _cap.RecordingStopped += (_, _) => _died = true;     // device unplugged / changed
            _cap.StartRecording();
        }
        catch { _cap = null; }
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

    /// <summary>Call every few seconds: follows a switch between speakers and headphones (otherwise the waves would freeze).</summary>
    public void FollowDefaultDevice()
    {
        if (_cap == null) return;
        if (_died || DefaultId() != _deviceId) { Stop(); Start(); }
    }

    public void Stop()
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

    private void OnData(object sender, WaveInEventArgs e)
    {
        var fmt = _cap?.WaveFormat;
        if (fmt == null || fmt.BitsPerSample != 32) return;
        int ch = Math.Max(1, fmt.Channels);
        int frames = e.BytesRecorded / (4 * ch);
        for (int i = 0; i < frames; i++)
        {
            float sum = 0;
            for (int c = 0; c < ch; c++) sum += BitConverter.ToSingle(e.Buffer, (i * ch + c) * 4);
            _buf[_fill++] = sum / ch;
            if (_fill == N) { Analyze(fmt.SampleRate); _fill = N / 2; Array.Copy(_buf, N / 2, _buf, 0, N / 2); }
        }
    }

    private void Analyze(int rate)
    {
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

    public void Dispose() => Stop();
}
