using System.Text.Json;
using System.Text.RegularExpressions;
using Foreman.Core;
using Microsoft.Web.WebView2.Core;

namespace Foreman;

/// <summary>
/// Finds an item's picture on MSC from its 8-digit MSC #. It opens the MSC product page in a hidden Edge (WebView2)
/// browser, because MSC turns away plain downloads, reads the product picture off the page the same way
/// Add to Foreman does, and downloads it.
/// </summary>
public sealed class MscPictureFetcher
{
    private readonly Control _owner;
    private readonly CoreWebView2Environment _env;
    private CoreWebView2Controller? _controller;
    private readonly SemaphoreSlim _busy = new(1, 1);

    public MscPictureFetcher(Control owner, CoreWebView2Environment env)
    {
        _owner = owner;
        _env = env;
    }

    /// <summary>The 8-digit MSC # in a part number like "05543210" or "0554321-0", or null when it isn't one.</summary>
    public static string? MscNumber(string? partNumber)
    {
        var num = Regex.Replace(partNumber ?? "", @"[\s-]", "");
        return Regex.IsMatch(num, @"^\d{8}$") ? num : null;
    }

    /// <summary>True when an item is ordered from MSC: its website is MSC, or its link is an MSC page.</summary>
    public static bool IsMsc(string? website, string? url) =>
        (website ?? "").Contains("MSC", StringComparison.OrdinalIgnoreCase) ||
        (url ?? "").Contains("mscdirect.com", StringComparison.OrdinalIgnoreCase);

    public async Task<(byte[] Bytes, string Ext)?> FetchAsync(string mscNumber)
    {
        await _busy.WaitAsync();
        try
        {
            var web = await EnsureAsync();
            var page = $"https://www.mscdirect.com/product/details/{mscNumber}";
            await NavigateAsync(web, page, TimeSpan.FromSeconds(40));

            // The picture can load in after the page does, so look a few times.
            string image = "";
            for (var i = 0; i < 6 && image == ""; i++)
            {
                if (i > 0) await Task.Delay(1000);
                var json = JsonSerializer.Deserialize<string>(await web.ExecuteScriptAsync(WebSearchPanel.ProductScript));
                if (json is not null && JsonDocument.Parse(json).RootElement.TryGetProperty("image", out var im)) image = im.GetString() ?? "";
            }
            if (!Uri.TryCreate(image, UriKind.Absolute, out var iu) || iu.Scheme is not ("http" or "https"))
            {
                Log.Info($"MSC picture: no picture on the page for {mscNumber}");
                return null;
            }

            var got = await WebSearchPanel.DownloadPictureAsync(image, web.Source);
            return got ?? await DownloadInBrowserAsync(web, image);
        }
        catch (Exception ex)
        {
            Log.Warn($"MSC picture: couldn't get {mscNumber}: {ex.Message}");
            return null;
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>Opens the picture itself in the hidden browser and keeps what MSC sends, for when a plain download is turned away.</summary>
    private static async Task<(byte[] Bytes, string Ext)?> DownloadInBrowserAsync(CoreWebView2 web, string url)
    {
        var got = new TaskCompletionSource<(int Status, string Type, byte[] Bytes)>(TaskCreationOptions.RunContinuationsAsynchronously);
        async void OnResponse(object? s, CoreWebView2WebResourceResponseReceivedEventArgs e)
        {
            if (!string.Equals(e.Request.Uri, url, StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                var type = e.Response.Headers.Contains("Content-Type") ? e.Response.Headers.GetHeader("Content-Type") : "";
                using var stream = await e.Response.GetContentAsync();
                var ms = new MemoryStream();
                if (stream is not null) await stream.CopyToAsync(ms);
                got.TrySetResult((e.Response.StatusCode, type, ms.ToArray()));
            }
            catch (Exception ex) { got.TrySetException(ex); }
        }
        web.WebResourceResponseReceived += OnResponse;
        try
        {
            web.Navigate(url);
            if (await Task.WhenAny(got.Task, Task.Delay(TimeSpan.FromSeconds(30))) != got.Task) return null;
            var (status, type, bytes) = await got.Task;
            if (status != 200 || bytes.Length is < 200 or > 15_000_000 || !type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
            var ext = type.Contains("png") ? ".png" : type.Contains("webp") ? ".webp" : type.Contains("gif") ? ".gif" : ".jpg";
            return (bytes, ext);
        }
        finally
        {
            web.WebResourceResponseReceived -= OnResponse;
        }
    }

    private async Task<CoreWebView2> EnsureAsync()
    {
        if (_controller is null)
        {
            _controller = await _env.CreateCoreWebView2ControllerAsync(_owner.Handle);
            _controller.IsVisible = false;
            _controller.Bounds = new Rectangle(0, 0, 1, 1);
        }
        return _controller.CoreWebView2;
    }

    private static async Task NavigateAsync(CoreWebView2 web, string url, TimeSpan timeout)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? s, CoreWebView2NavigationCompletedEventArgs e) => done.TrySetResult(e.IsSuccess);
        web.NavigationCompleted += Handler;
        try
        {
            web.Navigate(url);
            if (await Task.WhenAny(done.Task, Task.Delay(timeout)) != done.Task) throw new TimeoutException("MSC's site took too long to open.");
            if (!await done.Task) throw new HttpRequestException("Couldn't open MSC's product page.");
        }
        finally
        {
            web.NavigationCompleted -= Handler;
        }
    }
}
