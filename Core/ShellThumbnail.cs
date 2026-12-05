using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Isle.Core;

/// <summary>The picture Explorer shows for a file (first frame of a video, a document's page…).</summary>
public static class ShellThumbnail
{
    private static readonly System.Collections.Concurrent.BlockingCollection<(string Path, int Size, Action<BitmapSource> Done, System.Windows.Threading.Dispatcher D)> Queue = new();
    private static Thread _worker;

    /// <summary>
    /// The picture, made on a background thread of its own (one at a time); <paramref name="done"/> runs back on the
    /// UI thread. Explorer's thumbnail makers can be slow — never on the UI thread.
    /// </summary>
    public static void GetAsync(string path, int size, Action<BitmapSource> done)
    {
        var d = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        lock (Queue)
        {
            if (_worker == null)
            {
                _worker = new Thread(() =>
                {
                    foreach (var job in Queue.GetConsumingEnumerable())
                    {
                        BitmapSource bmp = null;
                        try { bmp = Get(job.Path, job.Size); } catch { }
                        job.D.InvokeAsync(() => job.Done(bmp), System.Windows.Threading.DispatcherPriority.Background);
                    }
                }) { IsBackground = true, Name = "Isle thumbnails", Priority = ThreadPriority.BelowNormal };
                _worker.SetApartmentState(ApartmentState.STA);
                _worker.Start();
            }
        }
        Queue.Add((path, size, done, d));
    }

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
