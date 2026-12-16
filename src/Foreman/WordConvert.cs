using System.Runtime.InteropServices;

namespace Foreman;

/// <summary>
/// Turns the shop's old .doc blank layout into .docx once, using Word in the background (never shown),
/// so Foreman can fill it in itself. The copy is kept in %APPDATA%\Foreman and remade only when the blank changes.
/// </summary>
internal static class WordConvert
{
    public static string CachedTemplate => Path.Combine(Core.SettingsStore.DefaultFolder, "layout-template.docx");

    public static Task<byte[]> TemplateBytesAsync(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
            throw new InvalidOperationException("Pick the blank layout first: Configuration > Folders > Blank layout.");
        if (!File.Exists(source))
            throw new FileNotFoundException("Can't find the blank layout at " + source + ". Pick it again in Configuration > Folders.");
        if (Path.GetExtension(source).Equals(".docx", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(ReadShared(source));

        var cache = CachedTemplate;
        if (File.Exists(cache) && File.GetLastWriteTimeUtc(cache) >= File.GetLastWriteTimeUtc(source))
            return Task.FromResult(File.ReadAllBytes(cache));

        var done = new TaskCompletionSource<byte[]>();
        var thread = new Thread(() =>
        {
            dynamic? word = null;
            try
            {
                var type = Type.GetTypeFromProgID("Word.Application")
                           ?? throw new InvalidOperationException("Word isn't installed on this PC, so Foreman can't read the .doc blank. Open it in Word once, save it as .docx, and pick that file instead.");
                word = Activator.CreateInstance(type)!;
                word.Visible = false;
                word.DisplayAlerts = 0;
                var temp = Path.Combine(Path.GetTempPath(), "Foreman blank layout" + Path.GetExtension(source));
                File.Copy(source, temp, overwrite: true);
                File.SetAttributes(temp, FileAttributes.Normal);
                dynamic doc = word.Documents.Open(temp, false, true, false); // ConfirmConversions, ReadOnly, AddToRecentFiles
                Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
                doc.SaveAs2(cache, 16); // wdFormatXMLDocument
                doc.Close(false);
                try { File.Delete(temp); } catch { }
                done.SetResult(File.ReadAllBytes(cache));
            }
            catch (Exception ex) { done.SetException(ex); }
            finally
            {
                try { word?.Quit(false); } catch { }
                if (word is not null) try { Marshal.FinalReleaseComObject(word); } catch { }
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    public static byte[] ReadShared(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        f.CopyTo(ms);
        return ms.ToArray();
    }
}
