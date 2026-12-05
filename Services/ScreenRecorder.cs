using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace Isle.Services;

/// <summary>
/// Records a part of the screen to an .mp4 (H.264), using the video encoder built into Windows (on the graphics card
/// when it has one) — no ffmpeg, nothing to install. Frames are grabbed with BitBlt on a background thread, the mouse
/// pointer drawn in, and handed to Windows' transcoder as they come.
/// </summary>
public sealed class ScreenRecorder
{
    public string OutputPath { get; }
    public TimeSpan Elapsed => _clock.Elapsed;
    public BitmapSource FirstFrame { get; private set; }
    public int Frames { get; private set; }
    public int Dropped { get; private set; }
    public string AudioInfo { get; private set; } = "";

    private readonly int _x, _y, _w, _h, _fps;
    private readonly int _srcW, _srcH;              // what is grabbed; _w/_h is what's encoded (smaller for very wide areas)
    private readonly bool _cursor;
    private readonly Stopwatch _clock = new();
    private readonly ConcurrentBag<byte[]> _pool = new();
    private readonly BlockingCollection<(byte[] Px, TimeSpan At)> _queue = new(new ConcurrentQueue<(byte[], TimeSpan)>(), 12);
    private readonly BlockingCollection<(byte[] Pcm, TimeSpan At)> _audioQ = new(new ConcurrentQueue<(byte[], TimeSpan)>(), 400);
    private readonly string _audio;                 // "none", "pc", "mic", "pcmic"
    private readonly List<AudioTap> _taps = new();
    private Thread _audioPump;
    private volatile bool _stop;
    private Thread _grab;
    private Task _encode;

    public ScreenRecorder(int x, int y, int w, int h, string outputPath, int fps = 30, bool cursor = true, string audio = "none")
    {
        _audio = audio ?? "none";
        // H.264 wants even sizes
        _x = x; _y = y; _srcW = Math.Max(16, w); _srcH = Math.Max(16, h);
        // video encoders stop at 4K: all screens side by side are scaled down to fit
        double k = Math.Min(1.0, Math.Min(3840.0 / _srcW, 2160.0 / _srcH));
        _w = Math.Max(16, (int)(_srcW * k) & ~1); _h = Math.Max(16, (int)(_srcH * k) & ~1);
        _fps = Math.Clamp(fps, 10, 60);
        _cursor = cursor;
        OutputPath = outputPath;
    }

    public async Task StartAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(OutputPath)!);
        File.Create(OutputPath).Dispose();
        var file = await StorageFile.GetFileFromPathAsync(OutputPath);
        var stream = await file.OpenAsync(FileAccessMode.ReadWrite);

        var props = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)_w, (uint)_h);
        bool withSound = _audio != "none";
        var source = withSound
            ? new MediaStreamSource(new VideoStreamDescriptor(props), new AudioStreamDescriptor(AudioEncodingProperties.CreatePcm(AudioTap.Rate, 2, 16)))
            : new MediaStreamSource(new VideoStreamDescriptor(props));
        source.BufferTime = TimeSpan.Zero;
        source.CanSeek = false;
        source.Starting += (_, e) => e.Request.SetActualStartPosition(TimeSpan.Zero);
        source.SampleRequested += OnSampleRequested;

        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
        profile.Audio = withSound ? AudioEncodingProperties.CreateAac(AudioTap.Rate, 2, 192000) : null;
        profile.Video.Width = (uint)_w;
        profile.Video.Height = (uint)_h;
        profile.Video.FrameRate.Numerator = (uint)_fps;
        profile.Video.FrameRate.Denominator = 1;
        // enough for crisp text: ~0.12 bits per pixel per frame, at least 4 Mbit/s
        profile.Video.Bitrate = (uint)Math.Max(4_000_000, Math.Min(40_000_000, _w * (long)_h * _fps / 8));

        var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true, AlwaysReencode = true };
        var prep = await transcoder.PrepareMediaStreamSourceTranscodeAsync(source, stream, profile);
        if (!prep.CanTranscode) { stream.Dispose(); throw new InvalidOperationException("Windows can't encode this video: " + prep.FailureReason); }

        if (withSound)
        {
            // what the PC plays and/or the microphone, mixed; a device that can't be opened is just left out
            if (_audio is "pc" or "pcmic") try { _taps.Add(new AudioTap(true) { Label = "pc" }); } catch (Exception ex) { AudioInfo += " pc-fail:" + ex.Message; }
            // one or several microphones (e.g. a headset and a desk mic), all mixed in
            if (_audio is "mic" or "pcmic")
                foreach (var dev in MicDevices())
                    try { _taps.Add(new AudioTap(false, dev) { Label = "mic", Gain = 1.4f }); } catch (Exception ex) { AudioInfo += " mic-fail:" + ex.Message; }
            foreach (var t in _taps) try { t.Start(); } catch (Exception ex) { AudioInfo += $" {t.Label}-start-fail:" + ex.Message; }
        }
        _clock.Start();
        if (withSound)
        {
            _audioPump = new Thread(AudioPump) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Isle recorder sound" };
            _audioPump.Start();
        }
        _grab = new Thread(GrabLoop) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Isle recorder" };
        _grab.Start();
        _encode = Task.Run(async () =>
        {
            try { await prep.TranscodeAsync(); }
            finally { stream.Dispose(); }
        });
    }

    /// <summary>Stops grabbing, lets the encoder finish the file. Returns the file path.</summary>
    public async Task<string> StopAsync()
    {
        _stop = true;
        _grab?.Join(2000);
        _audioPump?.Join(2000);
        _queue.CompleteAdding();
        _audioQ.CompleteAdding();
        foreach (var t in _taps) { AudioInfo += $" {t.Label}: {t.Format} frames={t.Frames}"; t.Dispose(); }
        if (_encode != null) await _encode;
        return OutputPath;
    }

    private void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        // Windows asks for the next frame; wait for one (or for the end)
        var def = args.Request.GetDeferral();
        try
        {
            if (args.Request.StreamDescriptor is AudioStreamDescriptor)
            {
                if (_audioQ.TryTake(out var a, Timeout.Infinite))
                {
                    var smp = MediaStreamSample.CreateFromBuffer(a.Pcm.AsBuffer(), a.At);
                    smp.Duration = TimeSpan.FromSeconds(a.Pcm.Length / 4.0 / AudioTap.Rate);
                    args.Request.Sample = smp;
                }
                else args.Request.Sample = null;
                return;
            }
            if (_queue.TryTake(out var f, Timeout.Infinite))
            {
                var sample = MediaStreamSample.CreateFromBuffer(f.Px.AsBuffer(), f.At);
                sample.Duration = TimeSpan.FromSeconds(1.0 / _fps);
                var px = f.Px;
                sample.Processed += (_, _) => { if (_pool.Count < 16) _pool.Add(px); };     // the frame's memory is used again
                args.Request.Sample = sample;
            }
            else args.Request.Sample = null;   // finished
        }
        catch (InvalidOperationException) { args.Request.Sample = null; }   // queue completed
        finally { def.Complete(); }
    }

    /// <summary>Every 20 ms: as much sound as the clock says has passed — real sound where there is some, silence otherwise,
    /// so the sound never drifts away from the picture.</summary>
    private void AudioPump()
    {
        long made = 0;
        var mix = new float[AudioTap.Rate];
        try { PumpLoop(); }
        catch { }       // a sound device that disappears mid-recording must not take Isle down with it

        void PumpLoop()
        {
        while (!_stop)
        {
            Thread.Sleep(20);
            long due = (long)(_clock.Elapsed.TotalSeconds * AudioTap.Rate) - made;
            if (due <= 0) continue;
            int frames = (int)Math.Min(due, AudioTap.Rate / 2);
            Array.Clear(mix, 0, frames * 2);
            foreach (var t in _taps) t.MixInto(mix, frames);
            var pcm = new byte[frames * 4];
            for (int i = 0; i < frames * 2; i++)
            {
                short v = (short)Math.Clamp(mix[i] * 32767f, -32768f, 32767f);
                pcm[i * 2] = (byte)v; pcm[i * 2 + 1] = (byte)(v >> 8);
            }
            _audioQ.TryAdd((pcm, TimeSpan.FromSeconds(made / (double)AudioTap.Rate)));
            made += frames;
        }
        }
    }

    /// <summary>The microphone chosen in Isle's Sound settings, else the one Windows uses for calls (the one people talk into).</summary>
    public string MicId { get; set; }

    /// <summary>Microphones to record: ids separated by "|", empty = the default one.</summary>
    public string MicIds { get; set; }

    private List<NAudio.CoreAudioApi.MMDevice> MicDevices()
    {
        var list = new List<NAudio.CoreAudioApi.MMDevice>();
        var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        foreach (var id in (MicIds ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
            try { list.Add(en.GetDevice(id)); } catch { }
        if (list.Count == 0) try { list.Add(MicDevice()); } catch { }
        return list;
    }

    private NAudio.CoreAudioApi.MMDevice MicDevice()
    {
        var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        try
        {
            if (!string.IsNullOrEmpty(MicId)) return en.GetDevice(MicId);
        }
        catch { }
        try { return en.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.Role.Communications); }
        catch { return en.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.Role.Console); }
    }

    private void GrabLoop()
    {
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen);
        // bottom-up rows: the order Windows' video pipeline expects for uncompressed RGB
        var bi = new BITMAPINFO { biSize = 40, biWidth = _w, biHeight = _h, biPlanes = 1, biBitCount = 32 };
        IntPtr dib = CreateDIBSection(mem, ref bi, 0, out IntPtr bits, IntPtr.Zero, 0);
        var old = SelectObject(mem, dib);
        int size = _w * _h * 4;
        var frameTime = TimeSpan.FromSeconds(1.0 / _fps);
        var next = TimeSpan.Zero;
        try
        {
            while (!_stop)
            {
                var now = _clock.Elapsed;
                if (now < next) { Thread.Sleep(Math.Max(1, (int)(next - now).TotalMilliseconds)); continue; }
                next += frameTime;
                if (now - next > frameTime * 3) next = now + frameTime;   // fell behind: don't try to catch up with a burst

                if (_w == _srcW && _h == _srcH) BitBlt(mem, 0, 0, _w, _h, screen, _x, _y, 0x00CC0020);
                else { SetStretchBltMode(mem, 4 /*HALFTONE*/); StretchBlt(mem, 0, 0, _w, _h, screen, _x, _y, _srcW, _srcH, 0x00CC0020); }
                if (_cursor) DrawCursor(mem);
                // frames reuse a few big buffers instead of a new one each time (a 4K frame is 33 MB; 60 a second
                // of fresh ones kept the memory cleaner busy and made the recording stutter)
                if (!_pool.TryTake(out var px) || px.Length != size) px = new byte[size];
                Marshal.Copy(bits, px, 0, size);
                if (FirstFrame == null)
                {
                    // the preview wants top-down rows
                    var flip = new byte[size];
                    int stride = _w * 4;
                    for (int r = 0; r < _h; r++) Buffer.BlockCopy(px, (_h - 1 - r) * stride, flip, r * stride, stride);
                    var b = BitmapSource.Create(_w, _h, 96, 96, PixelFormats.Bgr32, null, flip, stride);
                    b.Freeze();
                    FirstFrame = b;
                }
                if (_queue.TryAdd((px, now))) Frames++;
                else { Dropped++; _pool.Add(px); }   // the encoder is busy: skip a frame rather than stall
            }
        }
        catch { }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(dib);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private void DrawCursor(IntPtr dc)
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || (ci.flags & 1) == 0) return;
        int hx = 0, hy = 0;
        if (GetIconInfo(ci.hCursor, out var ii))
        {
            hx = ii.xHotspot; hy = ii.yHotspot;
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }
        double kx = _w / (double)_srcW, ky = _h / (double)_srcH;
        DrawIconEx(dc, (int)((ci.x - _x) * kx) - hx, (int)((ci.y - _y) * ky) - hy, ci.hCursor, 0, 0, 0, IntPtr.Zero, 3);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        public int bmiColors;
    }
    [StructLayout(LayoutKind.Sequential)] private struct CURSORINFO { public int cbSize, flags; public IntPtr hCursor; public int x, y; }
    [StructLayout(LayoutKind.Sequential)] private struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, int rop);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO ci);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr icon, out ICONINFO ii);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, int step, IntPtr brush, int flags);
}
