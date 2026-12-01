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

    private readonly int _x, _y, _w, _h, _fps;
    private readonly bool _cursor;
    private readonly Stopwatch _clock = new();
    private readonly BlockingCollection<(byte[] Px, TimeSpan At)> _queue = new(new ConcurrentQueue<(byte[], TimeSpan)>(), 12);
    private volatile bool _stop;
    private Thread _grab;
    private Task _encode;

    public ScreenRecorder(int x, int y, int w, int h, string outputPath, int fps = 30, bool cursor = true)
    {
        // H.264 wants even sizes
        _x = x; _y = y; _w = Math.Max(16, w & ~1); _h = Math.Max(16, h & ~1);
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
        var source = new MediaStreamSource(new VideoStreamDescriptor(props)) { BufferTime = TimeSpan.Zero, CanSeek = false };
        source.Starting += (_, e) => e.Request.SetActualStartPosition(TimeSpan.Zero);
        source.SampleRequested += OnSampleRequested;

        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
        profile.Audio = null;
        profile.Video.Width = (uint)_w;
        profile.Video.Height = (uint)_h;
        profile.Video.FrameRate.Numerator = (uint)_fps;
        profile.Video.FrameRate.Denominator = 1;
        // enough for crisp text: ~0.12 bits per pixel per frame, at least 4 Mbit/s
        profile.Video.Bitrate = (uint)Math.Max(4_000_000, Math.Min(40_000_000, _w * (long)_h * _fps / 8));

        var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true, AlwaysReencode = true };
        var prep = await transcoder.PrepareMediaStreamSourceTranscodeAsync(source, stream, profile);
        if (!prep.CanTranscode) { stream.Dispose(); throw new InvalidOperationException("Windows can't encode this video: " + prep.FailureReason); }

        _clock.Start();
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
        _queue.CompleteAdding();
        if (_encode != null) await _encode;
        return OutputPath;
    }

    private void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        // Windows asks for the next frame; wait for one (or for the end)
        var def = args.Request.GetDeferral();
        try
        {
            if (_queue.TryTake(out var f, Timeout.Infinite))
            {
                var sample = MediaStreamSample.CreateFromBuffer(f.Px.AsBuffer(), f.At);
                sample.Duration = TimeSpan.FromSeconds(1.0 / _fps);
                args.Request.Sample = sample;
            }
            else args.Request.Sample = null;   // finished
        }
        catch (InvalidOperationException) { args.Request.Sample = null; }   // queue completed
        finally { def.Complete(); }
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

                BitBlt(mem, 0, 0, _w, _h, screen, _x, _y, 0x00CC0020);
                if (_cursor) DrawCursor(mem);
                var px = new byte[size];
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
                else Dropped++;                      // the encoder is busy: skip a frame rather than stall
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
        DrawIconEx(dc, ci.x - _x - hx, ci.y - _y - hy, ci.hCursor, 0, 0, 0, IntPtr.Zero, 3);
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
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO ci);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr icon, out ICONINFO ii);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, int step, IntPtr brush, int flags);
}
