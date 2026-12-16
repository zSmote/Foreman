using System.Net;
using System.Text.RegularExpressions;

namespace Foreman.Core;

/// <summary>
/// Fetches a part's photo from Davenport's parts portal (portal.brinkmanig.com), the same picture
/// the portal shows next to the part. No login is needed; the portal only wants a session cookie,
/// which it hands out when its home page is opened.
/// </summary>
public sealed class DavenportPictures : IDisposable
{
    private const string Portal = "https://portal.brinkmanig.com";
    private readonly CookieContainer _cookies = new();
    private readonly HttpClient _http;
    private string? _dataSource; // the portal's "DS" value for item pictures, read from its home page
    private readonly SemaphoreSlim _lock = new(1, 1);

    public DavenportPictures()
    {
        _http = new HttpClient(new HttpClientHandler { CookieContainer = _cookies, UseCookies = true })
        {
            Timeout = TimeSpan.FromSeconds(20),
            // The portal's server only answers properly over HTTP/2; over HTTP/1.1 it drops the connection.
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Foreman/1.0");
    }

    /// <summary>Returns the picture bytes and extension, or null if the portal has no picture for that part.</summary>
    public async Task<(byte[] Bytes, string Ext)?> FetchAsync(string partNumber, CancellationToken ct = default)
    {
        partNumber = partNumber.Trim();
        if (partNumber.Length == 0) return null;

        await EnsureSessionAsync(ct);
        using (var response = await _http.GetAsync(PictureUrl(partNumber), ct))
        {
            if (response.StatusCode != HttpStatusCode.InternalServerError) return await ReadAsync(response, ct);
        }
        // The session may have expired. Start a new one and try once more.
        _dataSource = null;
        await EnsureSessionAsync(ct);
        return await FetchOnceAsync(PictureUrl(partNumber), ct);
    }

    private string PictureUrl(string partNumber) =>
        $"{Portal}/ipf/StaticImageFetcher?Class=SLItem&Width=800&Height=800&CropToAspectRatio=False" +
        $"&Item={Uri.EscapeDataString(partNumber)}&DS={_dataSource}";

    private async Task<(byte[] Bytes, string Ext)?> FetchOnceAsync(string url, CancellationToken ct)
    {
        using var response = await _http.GetAsync(url, ct);
        return await ReadAsync(response, ct);
    }

    private static async Task<(byte[] Bytes, string Ext)?> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Davenport's site answered {(int)response.StatusCode}.");
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        var type = response.Content.Headers.ContentType?.MediaType ?? "";
        Log.Info($"Download: picture answered {(int)response.StatusCode} {type} {bytes.Length:N0} bytes");
        return Interpret(type, bytes);
    }

    /// <summary>Parts with no photo get a small blank PNG. Real photos come back as JPEGs.</summary>
    public static (byte[] Bytes, string Ext)? Interpret(string contentType, byte[] bytes)
    {
        var type = contentType.Split(';')[0].Trim().ToLowerInvariant();
        if (!type.StartsWith("image/") || bytes.Length == 0) return null;
        if (type == "image/png" && bytes.Length < 8_000) return null;
        var ext = type switch { "image/png" => ".png", "image/gif" => ".gif", _ => ".jpg" };
        return (bytes, ext);
    }

    private async Task EnsureSessionAsync(CancellationToken ct)
    {
        if (_dataSource is not null) return;
        await _lock.WaitAsync(ct);
        try
        {
            if (_dataSource is not null) return;
            var html = await _http.GetStringAsync($"{Portal}/IPFSitePages/Main.aspx", ct);
            var m = Regex.Match(html, @"Class=SLItem(?:&amp;|&)[^""\\\s<>]{0,200}?DS=([A-Za-z0-9%]+)");
            _dataSource = m.Success ? m.Groups[1].Value : "LlOqk%2BhkIluX0PeOboDuUUSD0qI%3D";
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Dispose() => _http.Dispose();
}
