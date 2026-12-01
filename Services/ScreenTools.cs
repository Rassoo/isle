using System.Windows.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Isle.Services;

/// <summary>Text recognition (built into Windows) and QR decoding for screenshots.</summary>
public static class ScreenTools
{
    public static async Task<string> RecognizeText(BitmapSource bmp)
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages()
                     ?? OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"));
        if (engine == null) throw new Exception("Text recognition isn't installed in Windows");

        // small selections read better when enlarged
        BitmapSource src = bmp;
        if (bmp.PixelHeight < 60 || bmp.PixelWidth < 200)
        {
            double k = Math.Min(3, Math.Max(60.0 / bmp.PixelHeight, 200.0 / bmp.PixelWidth));
            src = new TransformedBitmap(bmp, new System.Windows.Media.ScaleTransform(k, k));
        }
        double max = OcrEngine.MaxImageDimension;
        if (src.PixelWidth > max || src.PixelHeight > max)
        {
            double k = Math.Min(max / src.PixelWidth, max / src.PixelHeight);
            src = new TransformedBitmap(src, new System.Windows.Media.ScaleTransform(k, k));
        }

        using var sb = await ToSoftwareBitmap(src);
        var result = await engine.RecognizeAsync(sb);
        return string.Join("\n", result.Lines.Select(l => l.Text)).Trim();
    }

    private static async Task<SoftwareBitmap> ToSoftwareBitmap(BitmapSource bmp)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        byte[] png;
        using (var ms = new MemoryStream()) { enc.Save(ms); png = ms.ToArray(); }

        var ras = new InMemoryRandomAccessStream();
        var writer = new DataWriter(ras.GetOutputStreamAt(0));
        writer.WriteBytes(png);
        await writer.StoreAsync();
        await writer.FlushAsync();
        writer.DetachStream();
        ras.Seek(0);
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(ras);
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
    }

    public static string DecodeQr(BitmapSource bmp)
    {
        var conv = new FormatConvertedBitmap(bmp, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        int w = conv.PixelWidth, h = conv.PixelHeight, stride = w * 4;
        var px = new byte[stride * h];
        conv.CopyPixels(px, stride, 0);
        var reader = new ZXing.BarcodeReaderGeneric();
        reader.Options.TryHarder = true;
        reader.Options.PossibleFormats = new List<ZXing.BarcodeFormat> { ZXing.BarcodeFormat.QR_CODE, ZXing.BarcodeFormat.DATA_MATRIX, ZXing.BarcodeFormat.AZTEC };
        var res = reader.Decode(new ZXing.RGBLuminanceSource(px, w, h, ZXing.RGBLuminanceSource.BitmapFormat.BGRA32));
        return res?.Text;
    }
}
