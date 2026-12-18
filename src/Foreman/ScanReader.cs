using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Foreman;

/// <summary>
/// Reads the words off a scanned page with Windows' own text reader (offline, built into Windows 10 and 11).
/// Returns each word with its box as a fraction of the page, so the page can work out which form box it sits in.
/// </summary>
internal static class ScanReader
{
    public sealed record Word(string Text, double X, double Y, double W, double H, int Line);

    public static async Task<(List<Word> Words, double Angle, string Language)> ReadAsync(byte[] image)
    {
        var engine = OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"))
                     ?? OcrEngine.TryCreateFromUserProfileLanguages()
                     ?? throw new InvalidOperationException("Windows' text reader isn't available. In Windows Settings > Time & language > Language, add English (United States) with its optical character recognition feature.");
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(image);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        if (bitmap.PixelWidth > OcrEngine.MaxImageDimension || bitmap.PixelHeight > OcrEngine.MaxImageDimension)
            throw new InvalidOperationException($"The page picture is too big to read ({bitmap.PixelWidth}×{bitmap.PixelHeight}).");
        var result = await engine.RecognizeAsync(bitmap);
        double w = bitmap.PixelWidth, h = bitmap.PixelHeight;
        var words = new List<Word>();
        int line = 0;
        foreach (var l in result.Lines)
        {
            foreach (var word in l.Words)
            {
                var r = word.BoundingRect;
                words.Add(new Word(word.Text, r.X / w, r.Y / h, r.Width / w, r.Height / h, line));
            }
            line++;
        }
        return (words, result.TextAngle ?? 0, engine.RecognizerLanguage.LanguageTag);
    }

    private static OcrEngine? _engine;
    private static bool _noEngineLogged;

    /// <summary>
    /// The words on a scanned print (each page of a PDF, up to a few) or a picture, for searching prints by size.
    /// Blank when Windows' text reader isn't installed.
    /// </summary>
    public static async Task<string> ReadFileTextAsync(string path, byte[] bytes, CancellationToken ct)
    {
        _engine ??= OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US")) ?? OcrEngine.TryCreateFromUserProfileLanguages();
        if (_engine is null)
        {
            if (!_noEngineLogged) { _noEngineLogged = true; Core.Log.Warn("Prints search: Windows' text reader isn't available, so scanned prints can't be searched. Add English (United States) with its optical character recognition feature in Windows Settings > Time & language > Language."); }
            return "";
        }
        var sb = new System.Text.StringBuilder();
        using var stream = await ToStreamAsync(bytes);
        if (Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            var pdf = await PdfDocument.LoadFromStreamAsync(stream);
            for (uint i = 0; i < Math.Min(pdf.PageCount, 4u); i++)
            {
                ct.ThrowIfCancellationRequested();
                using var page = pdf.GetPage(i);
                // Big enough for the small print on a drawing, within what the text reader takes.
                var longSide = Math.Max(page.Size.Width, page.Size.Height);
                var scale = Math.Min(4000, (double)OcrEngine.MaxImageDimension) / Math.Max(1, longSide);
                using var png = new InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(png, new PdfPageRenderOptions
                {
                    DestinationWidth = (uint)Math.Max(1, page.Size.Width * scale),
                    DestinationHeight = (uint)Math.Max(1, page.Size.Height * scale),
                });
                await AppendAsync(sb, png);
            }
        }
        else await AppendAsync(sb, stream);
        return sb.ToString();
    }

    private static async Task AppendAsync(System.Text.StringBuilder sb, IRandomAccessStream stream)
    {
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        uint w = decoder.PixelWidth, h = decoder.PixelHeight, max = OcrEngine.MaxImageDimension;
        var transform = new BitmapTransform();
        if (w > max || h > max)
        {
            var k = (double)max / Math.Max(w, h);
            transform.ScaledWidth = (uint)(w * k); transform.ScaledHeight = (uint)(h * k);
        }
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        var result = await _engine!.RecognizeAsync(bitmap);
        foreach (var line in result.Lines) sb.Append(line.Text).Append('\n');
    }

    private static async Task<InMemoryRandomAccessStream> ToStreamAsync(byte[] bytes)
    {
        var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        return stream;
    }
}
