using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Isle.Core;

/// <summary>The picture Explorer shows for a file (first frame of a video, a document's page…).</summary>
public static class ShellThumbnail
{
    public static BitmapSource Get(string path, int size)
    {
        IntPtr hbmp = IntPtr.Zero;
        try
        {
            var iid = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");   // IShellItemImageFactory
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory);
            ((IShellItemImageFactory)factory).GetImage(new SIZE { cx = size, cy = size }, 0x0 /*SIIGBF_RESIZETOFIT*/, out hbmp);
            var src = Imaging.CreateBitmapSourceFromHBitmap(hbmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            Marshal.ReleaseComObject(factory);
            return src;
        }
        catch { return null; }
        finally { if (hbmp != IntPtr.Zero) DeleteObject(hbmp); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        void GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr bindCtx, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object item);

    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);
}
