using System.Collections.Concurrent;
using Foreman.Core;
using Microsoft.Web.WebView2.Core;

namespace Foreman;

/// <summary>
/// Hands files to the page's built-in viewer at https://foreman-files.example/, so prints and pictures
/// open inside Foreman instead of in Acrobat or Paint. Only files Foreman was asked to show get an
/// address (a random token), and only files inside the job prints folder are accepted. The PDF.js
/// library the viewer uses is served from inside Foreman.exe.
/// </summary>
public sealed class FileServer
{
    public const string Host = "foreman-files.example";
    private readonly ConcurrentDictionary<string, string> _files = new();

    public static string KindOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pdf" => "pdf",
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" => "image",
        _ => "",
    };

    /// <summary>Gives a file an address the viewer can load.</summary>
    public string Register(string path)
    {
        var token = Guid.NewGuid().ToString("N");
        _files[token] = path;
        return $"https://{Host}/f/{token}/{Uri.EscapeDataString(Path.GetFileName(path))}";
    }

    public void Attach(CoreWebView2 core)
    {
        core.AddWebResourceRequestedFilter($"https://{Host}/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += async (_, e) =>
        {
            if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri) || !uri.Host.Equals(Host, StringComparison.OrdinalIgnoreCase)) return;
            var deferral = e.GetDeferral();
            try
            {
                var parts = uri.AbsolutePath.Trim('/').Split('/');
                byte[]? bytes = null;
                var name = "";
                if (parts.Length == 2 && parts[0] == "lib")
                {
                    name = parts[1];
                    using var res = typeof(FileServer).Assembly.GetManifestResourceStream("Foreman.pdfjs." + name);
                    if (res is not null) { using var ms = new MemoryStream(); res.CopyTo(ms); bytes = ms.ToArray(); }
                }
                else if (parts.Length >= 2 && parts[0] == "f" && _files.TryGetValue(parts[1], out var path))
                {
                    name = Path.GetFileName(path);
                    // Read on a background thread: prints often sit on a network drive.
                    bytes = await Task.Run(() =>
                    {
                        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var ms = new MemoryStream();
                        fs.CopyTo(ms);
                        return ms.ToArray();
                    });
                }
                e.Response = bytes is null
                    ? core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "Access-Control-Allow-Origin: *")
                    : core.Environment.CreateWebResourceResponse(new MemoryStream(bytes, writable: false), 200, "OK",
                        $"Content-Type: {ContentType(name)}\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: no-store");
            }
            catch (Exception ex)
            {
                Log.Error($"Viewer: couldn't read {uri}", ex);
                e.Response = core.Environment.CreateWebResourceResponse(null, 500, "Error", "Access-Control-Allow-Origin: *");
            }
            finally { deferral.Complete(); }
        };
    }

    private static string ContentType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".mjs" or ".js" => "text/javascript",
        ".pdf" => "application/pdf",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".webp" => "image/webp",
        ".ttf" => "font/ttf",
        _ => "application/octet-stream",
    };
}
