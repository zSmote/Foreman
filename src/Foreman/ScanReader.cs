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
}
