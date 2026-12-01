using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Isle.Services;

/// <summary>
/// Sound from one Windows device (what the PC plays, or a microphone), turned into 48 kHz stereo float as it arrives,
/// for mixing into a recording. Whatever the device's own format is (16/24/32-bit, float, mono, 5.1, 44.1/48/96 kHz).
/// </summary>
public sealed class AudioTap : IDisposable
{
    public const int Rate = 48000;
    private readonly WasapiCapture _cap;
    private readonly object _lock = new();
    private readonly Queue<float> _buf = new();     // interleaved L R
    private double _pos;                            // resampler position inside the incoming frames
    private float _lastL, _lastR;
    public float Gain = 1f;
    public string Label = "";
    public long Frames { get; private set; }
    public string Format => $"{_cap.WaveFormat.SampleRate}Hz {_cap.WaveFormat.BitsPerSample}bit {_cap.WaveFormat.Encoding} x{_cap.WaveFormat.Channels}";

    public AudioTap(bool loopback, MMDevice device = null)
    {
        _cap = loopback ? (device != null ? new WasapiLoopbackCapture(device) : new WasapiLoopbackCapture())
                        : (device != null ? new WasapiCapture(device) : new WasapiCapture());
        _cap.DataAvailable += OnData;
    }

    public void Start() => _cap.StartRecording();

    private void OnData(object sender, WaveInEventArgs e)
    {
        var fmt = _cap.WaveFormat;
        int bytes = fmt.BitsPerSample / 8, ch = Math.Max(1, fmt.Channels);
        if (bytes is not (2 or 3 or 4) || e.BytesRecorded <= 0) return;
        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat
                       || (fmt is WaveFormatExtensible x && x.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));
        int frames = e.BytesRecorded / (bytes * ch);
        Frames += frames;
        var b = e.Buffer;
        float S(int o) => bytes switch
        {
            4 when isFloat => BitConverter.ToSingle(b, o),
            4 => BitConverter.ToInt32(b, o) / 2147483648f,
            3 => ((b[o] << 8 | b[o + 1] << 16 | b[o + 2] << 24) >> 8) / 8388608f,
            _ => BitConverter.ToInt16(b, o) / 32768f,
        };
        double step = fmt.SampleRate / (double)Rate;
        lock (_lock)
        {
            for (int i = 0; i < frames; i++)
            {
                int o = i * ch * bytes;
                float l = S(o), r = ch > 1 ? S(o + bytes) : l;
                // linear resampling from the device's rate to 48 kHz
                while (_pos <= 1.0)
                {
                    float t = (float)_pos;
                    _buf.Enqueue((_lastL + (l - _lastL) * t) * Gain);
                    _buf.Enqueue((_lastR + (r - _lastR) * t) * Gain);
                    _pos += step;
                }
                _pos -= 1.0;
                _lastL = l; _lastR = r;
            }
            while (_buf.Count > Rate * 2 * 2) _buf.Dequeue();       // never more than 2 s behind
        }
    }

    /// <summary>Adds up to <paramref name="frames"/> stereo frames into dst (mixing); missing sound counts as silence.</summary>
    public void MixInto(float[] dst, int frames)
    {
        lock (_lock)
        {
            int n = Math.Min(frames * 2, _buf.Count);
            for (int i = 0; i < n; i++) dst[i] += _buf.Dequeue();
        }
    }

    public void Dispose()
    {
        try { _cap.StopRecording(); } catch { }
        try { _cap.Dispose(); } catch { }
    }
}
