using Foreman.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Foreman;

/// <summary>
/// A browser that sits inside the Davenport Parts page, for web searches when you don't know a part's name.
/// The page draws the toolbar and tells us where the browser goes; links that would open a new window
/// open here instead, so nothing pops up outside Foreman.
/// </summary>
public sealed class WebSearchPanel
{
    private readonly Control _owner;
    private readonly CoreWebView2Environment _env;
    private readonly Action<object> _post;
    private WebView2? _web;

    public WebSearchPanel(Control owner, CoreWebView2Environment env, Action<object> post)
    {
        _owner = owner;
        _env = env;
        _post = post;
    }

    public static string SearchUrl(string query) =>
        "https://www.google.com/search?q=" + Uri.EscapeDataString(query);

    public async Task ShowAsync(string? url, Rectangle bounds)
    {
        var web = await EnsureAsync();
        web.Bounds = bounds;
        web.Visible = true;
        web.BringToFront();
        if (!string.IsNullOrEmpty(url))
        {
            Log.Info($"Web search: {url}");
            web.CoreWebView2.Navigate(url);
        }
        else if (web.Source is null || web.Source.ToString() == "about:blank")
        {
            web.CoreWebView2.Navigate("https://www.google.com/");
        }
    }

    public void SetBounds(Rectangle bounds)
    {
        if (_web is not null) _web.Bounds = bounds;
    }

    public void Hide()
    {
        if (_web is not null) _web.Visible = false;
    }

    public void Back() { if (_web?.CoreWebView2?.CanGoBack == true) _web.CoreWebView2.GoBack(); }
    public void Forward() { if (_web?.CoreWebView2?.CanGoForward == true) _web.CoreWebView2.GoForward(); }
    public void Reload() => _web?.CoreWebView2?.Reload();

    private async Task<WebView2> EnsureAsync()
    {
        if (_web is not null) return _web;
        var web = new WebView2 { Visible = false };
        _owner.Controls.Add(web);
        await web.EnsureCoreWebView2Async(_env);
        var core = web.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDevToolsEnabled = false;

        // Keep everything inside Foreman: a link that wants a new window or tab opens right here.
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (!string.IsNullOrEmpty(e.Uri)) core.Navigate(e.Uri);
        };
        core.HistoryChanged += (_, _) => Report();
        core.DocumentTitleChanged += (_, _) => Report();
        core.SourceChanged += (_, _) => Report();
        core.NavigationStarting += (_, _) => _post(new { type = "webLoading", loading = true });
        core.NavigationCompleted += (_, e) =>
        {
            if (!e.IsSuccess) Log.Warn($"Web search: page didn't load ({e.WebErrorStatus}) {core.Source}");
            _post(new { type = "webLoading", loading = false });
            Report();
        };
        // Downloads (a PDF catalog, say) still go to the Downloads folder, but without Edge's pop-up.
        core.DownloadStarting += (_, e) =>
        {
            e.Handled = true;
            Log.Info($"Web search: downloading {e.ResultFilePath}");
            _post(new { type = "toast", text = "Downloading " + Path.GetFileName(e.ResultFilePath) + " to your Downloads folder" });
        };
        _web = web;
        return web;
    }

    private void Report()
    {
        var core = _web?.CoreWebView2;
        if (core is null) return;
        _post(new { type = "webNav", url = core.Source, title = core.DocumentTitle, canBack = core.CanGoBack, canForward = core.CanGoForward });
    }
}
