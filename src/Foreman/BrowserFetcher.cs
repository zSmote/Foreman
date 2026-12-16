using System.Text.RegularExpressions;
using Foreman.Core;
using Microsoft.Web.WebView2.Core;

namespace Foreman;

/// <summary>
/// Downloads Davenport part pictures through a hidden Edge (WebView2) browser. Used when the plain
/// download fails, because the portal's server doesn't always get along with .NET's own HTTPS client.
/// The browser keeps the portal's session cookie just like Edge would.
/// </summary>
public sealed class BrowserFetcher
{
    private const string Portal = "https://portal.brinkmanig.com";
    private readonly Control _owner;
    private readonly CoreWebView2Environment _env;
    private CoreWebView2Controller? _controller;
    private string? _dataSource;
    private readonly SemaphoreSlim _busy = new(1, 1);

    public BrowserFetcher(Control owner, CoreWebView2Environment env)
    {
        _owner = owner;
        _env = env;
    }

    public async Task<(byte[] Bytes, string Ext)?> FetchAsync(string partNumber)
    {
        await _busy.WaitAsync();
        try
        {
            var web = await EnsureAsync();
            if (_dataSource is null)
            {
                Log.Info("Browser: opening Davenport's portal home page");
                await NavigateAsync(web, $"{Portal}/IPFSitePages/Main.aspx", TimeSpan.FromSeconds(40));
                var html = await web.ExecuteScriptAsync("document.documentElement.outerHTML");
                var m = Regex.Match(html, @"Class=SLItem(?:&amp;|&|\\u0026amp;|\\u0026)[^""\s<>]{0,200}?DS=([A-Za-z0-9%]+)");
                _dataSource = m.Success ? m.Groups[1].Value : "LlOqk%2BhkIluX0PeOboDuUUSD0qI%3D";
                Log.Info($"Browser: portal session ready (picture key {(m.Success ? "read from page" : "default")})");
            }

            var url = $"{Portal}/ipf/StaticImageFetcher?Class=SLItem&Width=800&Height=800&CropToAspectRatio=False" +
                      $"&Item={Uri.EscapeDataString(partNumber)}&DS={_dataSource}";

            var got = new TaskCompletionSource<(int Status, string Type, byte[] Bytes)>(TaskCreationOptions.RunContinuationsAsynchronously);
            async void OnResponse(object? s, CoreWebView2WebResourceResponseReceivedEventArgs e)
            {
                if (!e.Request.Uri.Contains("StaticImageFetcher", StringComparison.OrdinalIgnoreCase)) return;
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
                var done = await Task.WhenAny(got.Task, Task.Delay(TimeSpan.FromSeconds(40)));
                if (done != got.Task) throw new TimeoutException("Davenport's site took too long to send the picture.");
                var (status, contentType, bytes) = await got.Task;
                Log.Info($"Browser: {partNumber} answered {status} {contentType} {bytes.Length:N0} bytes");
                if (status == 500) _dataSource = null; // session expired; start fresh next time
                if (status != 200) throw new HttpRequestException($"Davenport's site answered {status}.");
                return DavenportPictures.Interpret(contentType, bytes);
            }
            finally
            {
                web.WebResourceResponseReceived -= OnResponse;
            }
        }
        finally
        {
            _busy.Release();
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
            var finished = await Task.WhenAny(done.Task, Task.Delay(timeout));
            if (finished != done.Task) throw new TimeoutException("Davenport's site took too long to open.");
            if (!await done.Task) throw new HttpRequestException("Couldn't open Davenport's site.");
        }
        finally
        {
            web.NavigationCompleted -= Handler;
        }
    }
}
