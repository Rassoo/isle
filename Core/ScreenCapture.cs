using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Isle.Core;

/// <summary>Grabs the whole virtual desktop (all monitors) in physical pixels.</summary>
public static class ScreenCapture
{
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);

    public static Int32Rect VirtualScreen =>
        new(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bi, uint usage);

    /// <summary>
    /// The screen as it is now. Plain BitBlt (no CAPTUREBLT: with the desktop compositor it already includes
    /// transparent windows, and CAPTUREBLT makes the copy several times slower and the cursor flicker),
    /// read straight into a BGRA array — one copy, no lazy format conversion later.
    /// </summary>
    public static BitmapSource Capture(Int32Rect r) => Capture(r, out _);

    public static BitmapSource Capture(Int32Rect r, out byte[] pixels)
    {
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), bmp = CreateCompatibleBitmap(screen, r.Width, r.Height);
        var old = SelectObject(mem, bmp);
        try
        {
            BitBlt(mem, 0, 0, r.Width, r.Height, screen, r.X, r.Y, 0x00CC0020); // SRCCOPY
            SelectObject(mem, old);
            old = IntPtr.Zero;
            var bi = new BITMAPINFOHEADER { biSize = 40, biWidth = r.Width, biHeight = -r.Height, biPlanes = 1, biBitCount = 32 };
            pixels = new byte[r.Width * r.Height * 4];
            GetDIBits(mem, bmp, 0, (uint)r.Height, pixels, ref bi, 0);
            var src = BitmapSource.Create(r.Width, r.Height, 96, 96, PixelFormats.Bgr32, null, pixels, r.Width * 4);
            src.Freeze();
            return src;
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(mem, old);
            DeleteObject(bmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    public static BitmapSource CaptureAll() => Capture(VirtualScreen);

    public static string Save(BitmapSource bmp, string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
            folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots", "Isle");
        Directory.CreateDirectory(folder);
        var path = System.IO.Path.Combine(folder, $"Screenshot {DateTime.Now:yyyy-MM-dd HHmmss}.png");
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
        return path;
    }

    /// <summary>Writes an already encoded PNG; returns the path.</summary>
    public static string SavePng(byte[] png, string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
            folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots", "Isle");
        Directory.CreateDirectory(folder);
        var path = System.IO.Path.Combine(folder, $"Screenshot {DateTime.Now:yyyy-MM-dd HHmmss}.png");
        if (File.Exists(path)) path = path[..^4] + $"-{DateTime.Now:fff}.png";
        File.WriteAllBytes(path, png);
        return path;
    }

    public static byte[] Pixels(BitmapSource bmp)
    {
        int stride = bmp.PixelWidth * 4;
        var px = new byte[stride * bmp.PixelHeight];
        bmp.CopyPixels(px, stride, 0);
        return px;
    }
}
